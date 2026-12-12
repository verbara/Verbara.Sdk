using System.IO.Pipelines;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Verbara.Sdk.Audio;
using Verbara.Sdk.VoiceAi.AudioSocket.Diagnostics;
using Verbara.Sdk.VoiceAi.AudioSocket.Internal;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.VoiceAi.AudioSocket;

/// <summary>
/// A single AudioSocket connection — bidirectional audio stream for one Asterisk channel.
/// </summary>
public sealed class AudioSocketSession : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly PipeWriter _writer;
    private readonly PipeReader _reader;
    private readonly Channel<ReadOnlyMemory<byte>> _audioChannel;
    private readonly CancellationTokenSource _cts;

    /// <summary>
    /// <c>_cts</c>'s token, read once while the source is alive. The read loop starts from it, so a
    /// session torn down before its loop starts (a stop that reached it right after its registration)
    /// still runs the loop's ending, and with it <see cref="Released"/>, instead of failing on the
    /// released source.
    /// </summary>
    private readonly CancellationToken _lifetime;
    private readonly ILogger _logger;

    /// <summary>
    /// Serialises every frame written to <c>_writer</c>, which is not safe for concurrent writes: a hangup
    /// issued while an audio write is in flight waits for that write, so the far end never reads two
    /// frames interleaved. It is never disposed, because a writer may still be waiting on it when the
    /// session tears down; it holds no handle unless one is asked for, and none is.
    /// </summary>
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _disposed; // 0 = live, 1 = torn down — by any cause
    private int _consumerDisposed; // 1 once the owner called DisposeAsync(), not when the session ended on its own
    private int _hangupFired; // 0 = not fired, 1 = fired
    private int _readLoopStarted; // 1 once StartReadLoop claimed the read loop

    /// <summary>
    /// 1 once an ending has claimed the right to write the hangup frame. Taken under <c>_writeLock</c>, so of
    /// two endings that run at once exactly one writes the frame; the other writes nothing and goes on to the
    /// shared teardown. Never reset: a frame whose flush was cancelled may still be buffered, and a second
    /// frame behind it would be a second hangup on the wire.
    /// </summary>
    private int _ending;

    /// <summary>
    /// 1 once a failed transport has been logged, by the write side or by the read loop. A far-end reset is
    /// often seen by both; whichever reports it first is the only one.
    /// </summary>
    private int _transportFailureReported;

    // The unserved-session claim: one int that says whether the session has been served, changed only by a
    // compare-and-swap, so a first touch, the deadline's expiry and any other ending decide between them once.
    private const int ServeWaiting = 0;   // the clock has not started (a subscriber may still be running)
    private const int ServeArmed = 1;     // the clock runs
    private const int ServeTouched = 2;   // read, written or hung up: served for good
    private const int ServeExpired = 3;   // the deadline won: the server ends the session
    private const int ServeEnded = 4;     // ended some other way before any touch: the clock is retired

    private int _serveState = ServeWaiting;
    private ITimer? _unservedTimer;
    private Action<AudioSocketSession>? _onUnserved;

    /// <summary>
    /// Test seam at the unserved-session claim point: runs just before a claim reads the state. Settable by tests
    /// (via InternalsVisibleTo) to widen the window between a touch and the deadline's expiry; null otherwise.
    /// </summary>
    internal static Action? AtUnservedClaim { get; set; }

    /// <summary>
    /// Test seam: runs after a claim moved the session's unserved state, with the state it moved to (1 armed,
    /// 2 touched, 3 expired, 4 ended). Settable by tests (via InternalsVisibleTo) to see which of two racing claims won.
    /// </summary>
    internal static Action<AudioSocketSession, int>? UnservedClaimed { get; set; }

    /// <summary>UUID received from Asterisk (from the first UUID frame).</summary>
    public Guid ChannelId { get; }

    /// <summary>Remote endpoint address.</summary>
    public string RemoteEndpoint { get; }

    /// <summary>Audio format of incoming audio.</summary>
    public AudioFormat InputFormat { get; }

    /// <summary>Whether the session is still connected.</summary>
    public bool IsConnected => _disposed == 0 && !_cts.IsCancellationRequested;

    /// <summary>Raised when the channel hangs up (from either side).</summary>
    /// <remarks>
    /// While the handlers run, the session still holds its channel id on the server that accepted it
    /// and still counts as active there: a connection that presents the same id waits until every
    /// handler has returned before it is served. An exception a handler throws is logged at Warning and goes
    /// no further: the handlers after it still run, and the ending that raised the event is not affected.
    /// </remarks>
    public event Action? OnHangup;

    private readonly TaskCompletionSource _hungUp = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once <see cref="OnHangup"/> has been raised, every handler has returned and
    /// <see cref="Released"/> has run. A connection that presents the same channel id waits on this, so
    /// it is served only after every hangup handler of this session, the consumer's included.
    /// </summary>
    internal Task HungUp => _hungUp.Task;

    /// <summary>
    /// Run once, after every <see cref="OnHangup"/> handler and before <see cref="HungUp"/> completes. The
    /// registering server releases the session's registry entry here.
    /// </summary>
    internal Action? Released { get; set; }

    /// <summary>The session whose hangup the current thread is raising, if any; set only inside the hangup.</summary>
    [ThreadStatic]
    private static AudioSocketSession? _hangupOnThisThread;

    /// <summary>
    /// The session whose <see cref="OnHangup"/> handlers (or <see cref="Released"/>) the calling thread is running, or
    /// <see langword="null"/>. A server stop called on a hangup handler's own thread cannot wait for that session's
    /// <see cref="HungUp"/>: it completes only once the handler that called the stop has returned. The mark is per
    /// thread, so a stop started on another thread (in a <c>Task.Run</c>, for example) sees none and
    /// waits for this hangup up to its bound, even while the handler blocks on that stop.
    /// </summary>
    internal static AudioSocketSession? HangupRunningOnThisThread => _hangupOnThisThread;

    /// <summary>Sets the calling thread's mark to <paramref name="session"/> and returns the mark it replaces.</summary>
    private static AudioSocketSession? MarkHangupOnThisThread(AudioSocketSession? session)
    {
        var outer = _hangupOnThisThread;
        _hangupOnThisThread = session;
        return outer;
    }

    internal AudioSocketSession(
        Guid channelId,
        TcpClient client,
        PipeReader reader,
        AudioFormat inputFormat,
        ILogger logger)
    {
        ChannelId = channelId;
        RemoteEndpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        InputFormat = inputFormat;
        _client = client;
        _logger = logger;
        _cts = new CancellationTokenSource();
        _lifetime = _cts.Token;
        _audioChannel = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(256)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = true,
                SingleReader = true
            });

        _reader = reader;
        _writer = PipeWriter.Create(client.GetStream());
    }

    /// <summary>
    /// Starts the background read loop, once: the first call claims it and later calls do nothing. The server starts
    /// it once the session is admitted, and again from its failure path, once that path has ended a session whose
    /// serving failed before the loop started: on a session already torn down the loop reads nothing and raises the
    /// hangup at once (the loop is its one raiser).
    /// </summary>
    internal void StartReadLoop()
    {
        if (Interlocked.CompareExchange(ref _readLoopStarted, 1, 0) == 0)
            _ = Task.Run(() => ReadLoopAsync(_lifetime));
    }

    /// <summary>Read incoming audio frames from Asterisk.</summary>
    /// <remarks>
    /// The sequence <em>ends</em> — it does not fault — whenever the session ends: a hangup or error
    /// frame from the far end, a socket EOF, <see cref="HangupAsync"/>, or a disposal that lands
    /// while enumeration is under way. That holds whatever the ordering, and frames already received
    /// are still delivered. Two things do fault, separated by who ended the session: a cancelled
    /// <paramref name="ct"/> raises <see cref="OperationCanceledException"/> at the next iteration
    /// boundary, and calling this after the owner disposed the session raises
    /// <see cref="ObjectDisposedException"/> from the call itself.
    /// </remarks>
    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAudioAsync(CancellationToken ct = default)
    {
        // An iterator body would defer this to the first MoveNextAsync, which is the whole defect.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _consumerDisposed) == 1, this);
        Touch();
        return ReadAudioCoreAsync(ct);
    }

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAudioCoreAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        // No session state is read here: `_cts` may already be disposed by the time this body runs,
        // and the channel's completion is what says the session ended.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_audioChannel.Reader.TryRead(out var chunk))
            {
                yield return chunk; // drain what arrived before the ending
                continue;
            }

            if (!await _audioChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                yield break; // the channel completed: the session ended
        }
    }

    /// <summary>Write PCM audio back to Asterisk (e.g., TTS output).</summary>
    public ValueTask WriteAudioAsync(ReadOnlyMemory<byte> pcmData, CancellationToken ct = default) =>
        WriteAudioAsync(pcmData, AudioSocketFrameType.Audio, ct);

    /// <summary>
    /// Write PCM audio back to Asterisk using the specified audio frame type.
    /// Use <see cref="AudioSocketFrameType.Audio"/> (8 kHz) for standard Asterisk configurations,
    /// or a high-rate type (e.g., <see cref="AudioSocketFrameType.AudioSlin16"/>) for Asterisk 23+.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Frames are written one at a time: a write waits for any other write or hangup in flight on the
    /// same session, so every frame reaches the far end whole.
    /// </para>
    /// <para>
    /// A write that fails on its transport (an <see cref="IOException"/>, for example because the far end
    /// reset the connection) ends the session before the exception reaches the caller: by the time it is
    /// thrown, <see cref="IsConnected"/> is <see langword="false"/> and <see cref="OnHangup"/> has been
    /// raised. The exception is rethrown unchanged. The failure is logged at Warning only when the session
    /// was still live; a write cut short by the session's own ending is not logged.
    /// </para>
    /// </remarks>
    public async ValueTask WriteAudioAsync(ReadOnlyMemory<byte> pcmData, AudioSocketFrameType frameType, CancellationToken ct = default)
    {
        Touch();
        try
        {
            await WriteFrameAsync(pcmData, frameType, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            // The lock is already released here, so a hangup handler that calls HangupAsync waits on nothing
            // this thread holds.
            await EndOnTransportFailureAsync(ex).ConfigureAwait(false);
            throw;
        }

        AudioSocketMetrics.FramesSent.Add(1);
        AudioSocketMetrics.BytesSent.Add(pcmData.Length);
    }

    private async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> pcmData, AudioSocketFrameType frameType, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-read under the lock: a hangup that held it may have ended the session meanwhile, and the unserved
            // deadline may have claimed it before this write's touch, in which case its hangup frame is next on the
            // wire and this frame must not precede it.
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _serveState) == ServeExpired, this);
            AudioSocketFrameCodec.WriteFrame(_writer, frameType, pcmData.Span);
            await _writer.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Ends the session after a write failed on its transport. Only the side that tears the session down
    /// (the session was live) logs the failure and raises the hangup; when the session had already ended, the
    /// failure is the session's own teardown closing the transport under the flush, and the side that ended it
    /// owns the hangup.
    /// </summary>
    private async ValueTask EndOnTransportFailureAsync(IOException failure)
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
            return;

        if (Interlocked.Exchange(ref _transportFailureReported, 1) == 0)
            AudioSocketLog.WriteTransportFailed(_logger, failure, ChannelId);

        await ReleaseTransportAsync().ConfigureAwait(false);
        FireHangup();
    }

    /// <summary>
    /// Signal hangup to Asterisk: writes one hangup frame, then ends the session. On Asterisk 20 and
    /// later, app_audiosocket reads the hangup frame as the end of the AudioSocket turn and the call
    /// continues in the dialplan, where a bare close with the caller's audio still unread resets the
    /// connection and fails the call. On Asterisk 18 any end from the server fails the application,
    /// frame or not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Idempotent. On a session that has already ended — the far end hung up or closed, the session was
    /// hung up before, or its owner disposed it — the call completes and writes nothing. When the
    /// transport fails under the frame (the far end is already gone, or a teardown raced this call) the
    /// frame is skipped and the session still ends. Two endings that run at once write one hangup frame
    /// between them: the frame is claimed under the write lock, and the ending that loses the claim writes
    /// nothing and goes on to the same teardown.
    /// </para>
    /// <para>
    /// A hangup issued while an audio write is in flight waits for that write to finish, so the far end
    /// reads the whole audio frame and then the whole hangup frame, never parts of both. Cancelling
    /// <paramref name="ct"/> while it waits, or while the frame is flushed, abandons the hangup with an
    /// <see cref="OperationCanceledException"/>.
    /// </para>
    /// </remarks>
    public ValueTask HangupAsync(CancellationToken ct = default)
    {
        Touch();
        return EndCoreAsync(ct);
    }

    /// <summary>
    /// Ends the connection from the server's side, exactly as <see cref="HangupAsync"/> does: a hangup
    /// frame if the session is still live, then the teardown every ending runs. Cancelling
    /// <paramref name="ct"/> abandons the frame as it does for a hangup; the caller then closes the session.
    /// </summary>
    internal ValueTask EndFromServerAsync(CancellationToken ct) => EndCoreAsync(ct);

    private async ValueTask EndCoreAsync(CancellationToken ct)
    {
        // Every ending retires the unserved clock first, so a deadline that runs out while this ending writes its
        // frame finds the session already claimed and neither logs nor counts it. The deadline's own ending finds the
        // session expired and changes nothing.
        RetireUnservedClock();

        if (Volatile.Read(ref _disposed) != 0)
            return; // already ended, by whichever side: nothing to tell the far end, nothing to release

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-read under the lock: the session may have ended while this call waited for a write. The
            // claim is taken here, under the lock, so a second ending that waited behind this one finds it
            // taken and writes nothing, even though the teardown below has not marked the session ended yet.
            if (Volatile.Read(ref _disposed) == 0 && Interlocked.CompareExchange(ref _ending, 1, 0) == 0)
            {
                try
                {
                    AudioSocketFrameCodec.WriteFrame(_writer, AudioSocketFrameType.Hangup, []);
                    await _writer.FlushAsync(ct).ConfigureAwait(false);
                }
                catch (IOException) { /* the far end is already gone: nothing to tell it */ }
                catch (ObjectDisposedException) { /* a teardown raced this one: the transport is closed */ }
            }
        }
        finally
        {
            _writeLock.Release();
        }

        await TerminateAsync().ConfigureAwait(false);
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await _reader.ReadAsync(ct).ConfigureAwait(false);
                var buffer = result.Buffer;

                while (AudioSocketFrameCodec.TryReadFrame(ref buffer, out var frame))
                {
                    switch (frame.Type)
                    {
                        case AudioSocketFrameType.Audio:
                        case AudioSocketFrameType.AudioSlin12:
                        case AudioSocketFrameType.AudioSlin16:
                        case AudioSocketFrameType.AudioSlin24:
                        case AudioSocketFrameType.AudioSlin32:
                        case AudioSocketFrameType.AudioSlin44:
                        case AudioSocketFrameType.AudioSlin48:
                        case AudioSocketFrameType.AudioSlin96:
                        case AudioSocketFrameType.AudioSlin192:
                            AudioSocketMetrics.FramesReceived.Add(1);
                            AudioSocketMetrics.BytesReceived.Add(frame.Payload.Length);
                            var copy = frame.Payload.ToArray();
                            // DropOldest, so this never blocks; TryWrite also tolerates a channel
                            // the teardown has already completed, where WriteAsync would throw.
                            _audioChannel.Writer.TryWrite(copy);
                            break;

                        case AudioSocketFrameType.Hangup:
                        case AudioSocketFrameType.Error:
                            return; // the finally tears the transport down and fires the hangup

                        case AudioSocketFrameType.Uuid:
                        case AudioSocketFrameType.Dtmf:
                        default:
                            // Recognised and skipped by its own declared length, which
                            // TryReadFrame has already done. Nothing here resynchronises the
                            // stream on a frame this session has no behaviour for.
                            break;
                    }
                }

                _reader.AdvanceTo(buffer.Start, buffer.End);

                if (result.IsCompleted)
                    break;
            }
        }
        catch (OperationCanceledException) { /* normal shutdown */ }
        catch (Exception ex) when (ex is not OutOfMemoryException && ct.IsCancellationRequested)
        {
            // The session's own teardown: `ct` is the session's lifetime, which every ending cancels before it closes
            // the transport, so a read the teardown closed under the loop is the ending, whatever it threw (a disposed
            // stream, an aborted socket). Nothing broke, so nothing is reported.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A write may have met the same failure and reported it already.
            if (Interlocked.Exchange(ref _transportFailureReported, 1) == 0)
                AudioSocketLog.ReadLoopEnded(_logger, ex, ChannelId);
        }
        catch (OutOfMemoryException ex)
        {
            // Caught here, unlike in the catches that have a caller above them: nothing awaits this task, so an
            // exception that leaves it is seen by nobody. It is not the transport's failure and does not take that
            // report's place; the finally ends the session as it does for every ending.
            AudioSocketLog.ReadLoopOutOfMemory(_logger, ex, ChannelId);
        }
        finally
        {
            // Every ending lands here — hangup frame, error frame, EOF, transport error, or the
            // cancellation a disposal raises. Terminate first so OnHangup subscribers observe a
            // session that has genuinely released its transport.
            await TerminateAsync().ConfigureAwait(false);
            FireHangup();
        }
    }

    private void FireHangup()
    {
        if (Interlocked.CompareExchange(ref _hangupFired, 1, 0) == 0)
        {
            // Marks this thread as running this session's hangup until HungUp completes, so a server stop called on
            // this thread by a handler does not wait for the very hangup that is running it.
            var outer = MarkHangupOnThisThread(this);
            try
            {
                _audioChannel.Writer.TryComplete();
                RaiseHangup();
            }
            finally
            {
                // The release follows every OnHangup handler, the consumer's included, and precedes
                // HungUp: a connection presenting this channel id waits on HungUp, so it must find the
                // entry already gone when it wakes, and must not be announced while a consumer keyed by
                // channel id is still handling this session's hangup. A throwing handler still releases.
                try
                {
                    Released?.Invoke();
                }
                finally
                {
                    _hungUp.TrySetResult();
                    MarkHangupOnThisThread(outer);
                }
            }
        }
    }

    /// <summary>
    /// Calls each <see cref="OnHangup"/> handler in turn. A handler's failure is its own: it is logged at
    /// Warning and the handlers after it still run, so it neither replaces a write's transport failure nor
    /// escapes the read loop's task unseen.
    /// </summary>
    private void RaiseHangup()
    {
        var handlers = OnHangup;
        if (handlers is null)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ReportHangupHandlerFailure(ex);
            }
        }
    }

    private void ReportHangupHandlerFailure(Exception failure)
    {
        try
        {
            AudioSocketLog.HangupHandlerFailed(_logger, failure, ChannelId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The host's logger failed on the report: the line is lost, and the handlers after this one still run.
        }
    }

    /// <inheritdoc/>
    /// <remarks>Disposal is the owner's statement that it is finished with the session; afterwards
    /// <see cref="ReadAudioAsync"/> throws like every other member. A session that ends on its own
    /// runs the same teardown without setting that flag.</remarks>
    public ValueTask DisposeAsync()
    {
        Volatile.Write(ref _consumerDisposed, 1);
        return TerminateAsync();
    }

    /// <summary>
    /// Release the transport. Idempotent, and shared by the owner's disposal and by every
    /// session-initiated ending.
    /// </summary>
    private ValueTask TerminateAsync()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
            return ValueTask.CompletedTask;

        RetireUnservedClock();
        return ReleaseTransportAsync();
    }

    // ── the unserved-session deadline ──

    /// <summary>
    /// Starts the unserved-session clock, once, if nobody has touched the session and it has not ended. Called by
    /// the server after every session-start subscriber returned and the connection is kept. When it runs out before
    /// a touch, <paramref name="onUnserved"/> runs once, on the timer's thread, for the session whose expiry won the
    /// claim; it ends the session. <see cref="Timeout.InfiniteTimeSpan"/> arms nothing.
    /// </summary>
    internal void ArmUnservedClock(TimeSpan timeout, TimeProvider timeProvider, Action<AudioSocketSession> onUnserved)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
            return;

        _onUnserved = onUnserved;
        if (!TryClaimUnserved(ServeWaiting, ServeWaiting, ServeArmed))
            return; // touched before every subscriber returned, or already ended: no clock

        var timer = timeProvider.CreateTimer(
            static state => ((AudioSocketSession)state!).OnUnservedDeadline(), this, timeout, Timeout.InfiniteTimeSpan);
        Volatile.Write(ref _unservedTimer, timer);

        // A touch or an ending that claimed the session between the arm and the store found no timer to release.
        if (Volatile.Read(ref _serveState) != ServeArmed)
            ReleaseUnservedTimer();
    }

    /// <summary>The first read, write or hangup: served for good. After it, one volatile read and nothing else.</summary>
    private void Touch()
    {
        if (Volatile.Read(ref _serveState) == ServeTouched)
            return;

        if (TryClaimUnserved(ServeWaiting, ServeArmed, ServeTouched))
            ReleaseUnservedTimer();
    }

    /// <summary>An ending that is not the deadline's: the clock will never run out on this session.</summary>
    private void RetireUnservedClock()
    {
        if (TryClaimUnserved(ServeWaiting, ServeArmed, ServeEnded))
            ReleaseUnservedTimer();
    }

    private void OnUnservedDeadline()
    {
        if (!TryClaimUnserved(ServeArmed, ServeArmed, ServeExpired))
            return; // a touch or another ending won

        ReleaseUnservedTimer();
        _onUnserved?.Invoke(this);
    }

    /// <summary>
    /// Moves the claim from <paramref name="from"/> or <paramref name="orFrom"/> to <paramref name="to"/> in one
    /// atomic step. True only for the caller whose step made the move.
    /// </summary>
    private bool TryClaimUnserved(int from, int orFrom, int to)
    {
        AtUnservedClaim?.Invoke();
        while (true)
        {
            var current = Volatile.Read(ref _serveState);
            if (current != from && current != orFrom)
                return false;
            if (Interlocked.CompareExchange(ref _serveState, to, current) == current)
            {
                UnservedClaimed?.Invoke(this, to);
                return true;
            }
        }
    }

    private void ReleaseUnservedTimer() => Interlocked.Exchange(ref _unservedTimer, null)?.Dispose();

    /// <summary>The teardown itself, run once by whichever ending set <c>_disposed</c>.</summary>
    private async ValueTask ReleaseTransportAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _cts.Dispose();
        _audioChannel.Writer.TryComplete(); // a parked consumer ends here, not on a token
        _client.Dispose();                  // must stay last: the FIN it emits is a test ordering edge
    }
}
