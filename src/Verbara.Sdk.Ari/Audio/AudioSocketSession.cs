using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Ari.Diagnostics;

namespace Verbara.Sdk.Ari.Audio;

internal static partial class AudioSocketSessionLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] Transport failed under a live session, which ends as Disconnected: channel_id={ChannelId}")]
    public static partial void TransportFailed(ILogger logger, Exception exception, string channelId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] A second identification frame was ignored: channel_id={ChannelId} ignored_id={IgnoredId}")]
    public static partial void SecondIdentificationIgnored(ILogger logger, string channelId, string ignoredId);
}

/// <summary>
/// A single AudioSocket connection. Read pump parses frames via AudioSocketProtocol,
/// audio frames are queued for consumer via Channel&lt;T&gt;.
/// </summary>
/// <remarks>
/// Records the <c>Verbara.Sdk.Ari.Audio</c> instruments, each measurement tagged
/// <c>audio.transport=audiosocket</c>: the stream opened at its first identification and closed at its one
/// ending, the audio frames and payload bytes received and sent (empty audio counts as neither), each frame its
/// full receive buffer discards, the hangup and error frames, and the time from receipt to the consumer's read.
/// </remarks>
internal sealed class AudioSocketSession : IAudioStream
{
    private readonly Stream _stream;
    private readonly Pipe _inputPipe;
    private readonly AudioStreamStateChannel _state;
    private readonly TaskCompletionSource<bool> _identified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<ReceivedAudioFrame> _audioInChannel;
    private readonly CancellationTokenSource _cts = new();
    private readonly ILogger _logger;
    private Exception? _transportFailure;
    private Task? _readPumpTask;
    private Task? _pipeFillTask;
    private int _disposed;
    private bool _secondIdentificationReported;

    // The unserved-stream claim: one int that says whether the stream has been served, changed only by a
    // compare-and-swap, so a first read or write, the deadline's expiry and any other ending decide between them once.
    private const int ServeWaiting = 0;   // not announced yet: the clock has not started
    private const int ServeArmed = 1;     // the clock runs
    private const int ServeTouched = 2;   // read or written: served for good
    private const int ServeExpired = 3;   // the deadline won: the server hangs the stream up
    private const int ServeEnded = 4;     // ended some other way before any touch: the clock is retired

    private int _serveState = ServeWaiting;
    private ITimer? _unservedTimer;
    private Action<AudioSocketSession>? _onUnserved;

    /// <summary>
    /// Test seam at the unserved-stream claim point: runs just before a claim reads the state. Settable by tests
    /// (via InternalsVisibleTo) to widen the window between a first read or write and the deadline's expiry.
    /// </summary>
    internal static Action? AtUnservedClaim { get; set; }

    /// <summary>
    /// Test seam: runs after a claim moved the stream's unserved state, with the state it moved to (1 armed,
    /// 2 touched, 3 expired, 4 ended). Settable by tests (via InternalsVisibleTo) to see which of two racing claims won.
    /// </summary>
    internal static Action<AudioSocketSession, int>? UnservedClaimed { get; set; }

    /// <summary>The id of the connection's first identification frame; empty until it arrives, and never changed after.</summary>
    public string ChannelId { get; private set; } = string.Empty;
    public string Format { get; }
    public int SampleRate { get; }
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _state.Value == AudioStreamState.Connected;
    public IObservable<AudioStreamState> StateChanges => _state;

    /// <summary>
    /// Completes when the session's ending is published, before any observer is notified of it: the
    /// signal its server waits on instead of the consumers' observable.
    /// </summary>
    internal Task Ended => _state.Ended;

    /// <summary>
    /// Completes <see langword="true"/> at the first identification frame that names a non-empty id,
    /// and <see langword="false"/> when the read ends before one: the signal the server's
    /// identification wait ends on.
    /// </summary>
    internal Task<bool> Identified => _identified.Task;

    /// <summary>The read pump's task; null until <see cref="Start"/>. Read by tests (via InternalsVisibleTo).</summary>
    internal Task? ReadPump => _readPumpTask;

    /// <param name="stream">The connection's stream, read until it ends.</param>
    /// <param name="format">The audio format the connection carries.</param>
    /// <param name="logger">
    /// Where a transport failure under a live session is reported. Required, not optional: a call
    /// site that forgot it would compile and silently lose the only line that tells a reset from a
    /// hangup. The server passes its own logger, so the line carries the server's category.
    /// </param>
    internal AudioSocketSession(Stream stream, string format, ILogger logger)
    {
        _stream = stream;
        _logger = logger;
        _state = new AudioStreamStateChannel(AudioStreamState.Connecting, logger, () => ChannelId);
        Format = format;
        SampleRate = AudioFormats.SampleRateOf(format);

        var pipeOptions = new PipeOptions(
            pool: MemoryPool<byte>.Shared,
            pauseWriterThreshold: 512 * 1024,
            resumeWriterThreshold: 256 * 1024,
            readerScheduler: PipeScheduler.Inline,
            writerScheduler: PipeScheduler.Inline,
            useSynchronizationContext: false);

        _inputPipe = new Pipe(pipeOptions);

        // DropOldest never refuses a write for a full buffer: the channel discards its oldest frame instead, and
        // reports it only through this callback, so the TryWrite in the read pump cannot see a drop. The read never
        // waits for a slow consumer. Counted as the WebSocket session counts its own drops.
        _audioInChannel = Channel.CreateBounded<ReceivedAudioFrame>(
            new BoundedChannelOptions(1000)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            },
            static _ => AudioStreamMetrics.FramesDropped.Add(1, AudioStreamMetrics.AudioSocketTransport));
    }

    internal void Start()
    {
        var ct = _cts.Token;
        _pipeFillTask = Task.Run(() => FillPipeAsync(ct), CancellationToken.None);
        _readPumpTask = Task.Run(() => ReadPumpAsync(ct), CancellationToken.None);
    }

    /// <summary>Reads from the network stream into the input pipe.</summary>
    private async Task FillPipeAsync(CancellationToken ct)
    {
        var writer = _inputPipe.Writer;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var memory = writer.GetMemory(4096);
                var bytesRead = await _stream.ReadAsync(memory, ct).ConfigureAwait(false);
                if (bytesRead == 0) break;

                writer.Advance(bytesRead);
                var result = await writer.FlushAsync(ct).ConfigureAwait(false);
                if (result.IsCompleted || result.IsCanceled) break;
            }
        }
        catch (OperationCanceledException)
        {
            // The session's own teardown. `ct` is `_cts.Token`, a source this type creates and that
            // only `DisposeAsync` cancels — directly, or through the server's `StopAsync` walking its
            // sessions — so a cancellation here is the session being disposed, never a read that
            // failed. The `finally` still completes the pipe writer, which is what lets the read pump
            // on the other end of the pipe finish instead of waiting for bytes that stopped coming.
            /* Best effort — the session is being disposed */
        }
        catch (IOException ex)
        {
            // The transport failed: the connection was reset, or the read otherwise broke. It is
            // recorded here and reported where the session ends, not here, because only the read
            // pump knows whether this ended a live session: a connection that never identified
            // itself is no session, and a hangup frame already read ahead of the failure has ended
            // the session as a hangup. The write happens before the writer is completed below, and
            // the read pump reads it only after the pipe reports that completion, so it sees it.
            Volatile.Write(ref _transportFailure, ex);
        }
        finally
        {
            // Completed without the exception on purpose: completing it with one would make the read
            // pump's next read throw instead of returning what is still buffered in the pipe. The
            // reader runs inline on each flush, so bytes are left buffered only when the failure
            // lands before the read pump's first read, and there the identification frame and the
            // audio behind it would be lost.
            await writer.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Reads frames from the input pipe and dispatches them.</summary>
    private async Task ReadPumpAsync(CancellationToken ct)
    {
        var reader = _inputPipe.Reader;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await reader.ReadAsync(ct).ConfigureAwait(false);
                var buffer = result.Buffer;

                var sequenceReader = new SequenceReader<byte>(buffer);
                while (AudioSocketProtocol.TryParseFrame(ref sequenceReader, out var frameType, out var payload))
                {
                    switch (frameType)
                    {
                        case AudioFrameType.Uuid:
                            Identify(ParseUuid(payload));
                            break;

                        case AudioFrameType.Audio:
                            // Counted whether or not the session has identified itself yet: it was received
                            // from Asterisk. An empty frame carries no audio, so it counts as neither, and
                            // is still queued as it always was.
                            if (!payload.IsEmpty)
                            {
                                AudioStreamMetrics.FramesReceived.Add(1, AudioStreamMetrics.AudioSocketTransport);
                                AudioStreamMetrics.BytesReceived.Add(payload.Length, AudioStreamMetrics.AudioSocketTransport);
                            }

                            _audioInChannel.Writer.TryWrite(new ReceivedAudioFrame(payload.ToArray(), Stopwatch.GetTimestamp()));
                            break;

                        case AudioFrameType.Hangup:
                            AudioStreamMetrics.HangupFrames.Add(1, AudioStreamMetrics.AudioSocketTransport);
                            RetireUnservedClock();
                            _state.TryEnd(error: false);
                            _audioInChannel.Writer.TryComplete();
                            return;

                        case AudioFrameType.Error:
                            // Error and then Disconnected, in this one step: the disposal publishes the
                            // ending only when no one has, so a Disconnected left to it would be lost.
                            try
                            {
                                AudioStreamMetrics.ErrorFrames.Add(1, AudioStreamMetrics.AudioSocketTransport);
                            }
                            catch (Exception ex) when (ex is not OutOfMemoryException)
                            {
                                // A host's metric listener failed: the measurement is lost, and the ending still reads as
                                // an error. Past this, the read's own end would publish a plain disconnect.
                            }

                            RetireUnservedClock();
                            _state.TryEnd(error: true);
                            _audioInChannel.Writer.TryComplete();
                            return;
                    }
                }

                reader.AdvanceTo(sequenceReader.Position, buffer.End);

                if (result.IsCompleted) break;
            }
        }
        catch (OperationCanceledException)
        {
            // The same teardown as `FillPipeAsync`'s: `ct` is `_cts.Token`, owned by this type and
            // cancelled only by `DisposeAsync`, so it is the session being disposed and not a frame
            // that failed to parse. The `finally` still completes the reader, closes the audio channel
            // and moves a still-connected session to Disconnected, which is the ending a consumer
            // waiting on `StateChanges` is watching for.
            /* Best effort — the session is being disposed */
        }
        // No IOException arm: the fill loop completes the pipe writer without an exception, so a
        // transport failure never reaches `reader.ReadAsync` as one. It arrives as the pipe's end,
        // with the failure recorded for the report below. A consumer's `StateChanges` observer cannot
        // throw into this loop either: the state channel's guard catches and logs what it throws.
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);

            // A session still Connected here is ending without a hangup or error frame. If the fill
            // loop recorded a transport failure, and the owner is not the one tearing the session
            // down, the transport broke under a live call: report it before either ending a consumer
            // can observe, the audio channel's completion and Disconnected, so whoever reacts to the
            // ending already finds the line and the count. The ending itself stays Disconnected.
            var endsLive = _state.Value == AudioStreamState.Connected;
            var failure = Volatile.Read(ref _transportFailure);
            if (endsLive && failure is not null && Volatile.Read(ref _disposed) == 0)
            {
                AudioSocketSessionLog.TransportFailed(_logger, failure, ChannelId);
                try
                {
                    AudioStreamMetrics.TransportFailures.Add(1, AudioStreamMetrics.AudioSocketTransport);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A host's metric listener failed: the measurement is lost, and the ending below still runs.
                }
            }

            _audioInChannel.Writer.TryComplete();
            if (endsLive)
            {
                RetireUnservedClock();
                _state.TryEnd(error: false);
            }

            // A read that ended before any identification frame: the server's wait ends now, and the
            // connection gives its place back instead of holding it until the idle deadline.
            _identified.TrySetResult(false);
        }
    }

    /// <summary>
    /// The identification frame's case. The first frame that names a non-empty id sets
    /// <see cref="ChannelId"/>, publishes Connected and ends the server's wait; the id a server registered
    /// the session under therefore never changes. A later frame is ignored, with one Warning per
    /// session naming both ids. A frame whose payload names nothing (a zero-length payload parses to
    /// an empty id) identifies nothing.
    /// </summary>
    private void Identify(string id)
    {
        if (ChannelId.Length == 0)
        {
            if (id.Length == 0)
                return;

            ChannelId = id;
            _state.RecordOpened(AudioStreamMetrics.AudioSocketTransport);
            _state.PublishConnected();
            _identified.TrySetResult(true);
            return;
        }

        if (_secondIdentificationReported)
            return;

        _secondIdentificationReported = true;
        AudioSocketSessionLog.SecondIdentificationIgnored(_logger, ChannelId, id);
    }

    public async ValueTask<ReadOnlyMemory<byte>> ReadFrameAsync(CancellationToken cancellationToken = default)
    {
        // The first read serves the stream; one the unserved deadline already hung up reads the end of the stream.
        if (!Touch())
            return ReadOnlyMemory<byte>.Empty;

        if (await _audioInChannel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
            && _audioInChannel.Reader.TryRead(out var frame))
        {
            // Per frame of audio read, so an empty frame, which counted as no frame received, records none.
            if (!frame.Payload.IsEmpty)
            {
                AudioStreamMetrics.FrameLatency.Record(
                    Stopwatch.GetElapsedTime(frame.ReceivedTimestamp).TotalMilliseconds,
                    AudioStreamMetrics.AudioSocketTransport);
            }

            return frame.Payload;
        }
        return ReadOnlyMemory<byte>.Empty;
    }

    public async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> audioData, CancellationToken cancellationToken = default)
    {
        // The first write serves the stream. One the unserved deadline already hung up fails before it touches the
        // connection: the deadline's hangup frame is the only frame written after it won, so no audio frame can
        // interleave with it.
        ObjectDisposedException.ThrowIf(!Touch(), this);

        var buffer = new byte[AudioSocketProtocol.HeaderSize + audioData.Length];
        var writer = new ArrayBufferWriter<byte>(buffer.Length);
        AudioSocketProtocol.WriteFrame(writer, AudioFrameType.Audio, audioData.Span);
        await _stream.WriteAsync(writer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        // Counted once the frame reached the wire: its audio bytes, the header excluded, and no frame for
        // a write that carried no audio.
        if (!audioData.IsEmpty)
        {
            AudioStreamMetrics.FramesSent.Add(1, AudioStreamMetrics.AudioSocketTransport);
            AudioStreamMetrics.BytesSent.Add(audioData.Length, AudioStreamMetrics.AudioSocketTransport);
        }
    }

    // ── the unserved-stream deadline ──

    /// <summary>
    /// Starts the unserved-stream clock, once, if nobody has read or written the stream and it has not ended. Called
    /// by the server just before it announces the stream, so a read or write from inside an observer is seen. When it
    /// runs out first, <paramref name="onUnserved"/> runs once, on the timer's thread; it hangs the stream up.
    /// </summary>
    internal void ArmUnservedClock(TimeSpan timeout, TimeProvider timeProvider, Action<AudioSocketSession> onUnserved)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
            return;

        _onUnserved = onUnserved;
        if (!TryClaimUnserved(ServeWaiting, ServeWaiting, ServeArmed))
            return;

        var timer = timeProvider.CreateTimer(
            static state => ((AudioSocketSession)state!).OnUnservedDeadline(), this, timeout, Timeout.InfiniteTimeSpan);
        Volatile.Write(ref _unservedTimer, timer);

        // A touch or an ending that claimed the stream between the arm and the store found no timer to release.
        if (Volatile.Read(ref _serveState) != ServeArmed)
            ReleaseUnservedTimer();
    }

    /// <summary>
    /// Writes one AudioSocket hangup frame, for the server's unserved-stream expiry, the only writer once the expiry
    /// won the claim. <paramref name="cancellationToken"/> bounds it; the caller disposes the session afterwards.
    /// </summary>
    internal async Task WriteHangupFrameAsync(CancellationToken cancellationToken)
    {
        var frame = new byte[AudioSocketProtocol.HeaderSize];
        var writer = new ArrayBufferWriter<byte>(frame.Length);
        AudioSocketProtocol.WriteFrame(writer, AudioFrameType.Hangup, ReadOnlySpan<byte>.Empty);
        await _stream.WriteAsync(writer.WrittenMemory, cancellationToken).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A read or write: served for good. False only when the unserved deadline already won the claim. After the first
    /// touch, one volatile read and nothing else.
    /// </summary>
    private bool Touch()
    {
        if (Volatile.Read(ref _serveState) == ServeTouched)
            return true;

        if (TryClaimUnserved(ServeWaiting, ServeArmed, ServeTouched))
        {
            ReleaseUnservedTimer();
            return true;
        }

        return Volatile.Read(ref _serveState) != ServeExpired;
    }

    /// <summary>An ending that is not the deadline's: the clock will never run out on this stream.</summary>
    private void RetireUnservedClock()
    {
        if (TryClaimUnserved(ServeWaiting, ServeArmed, ServeEnded))
            ReleaseUnservedTimer();
    }

    private void OnUnservedDeadline()
    {
        if (!TryClaimUnserved(ServeArmed, ServeArmed, ServeExpired))
            return; // a first read or write, or another ending, won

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

    private static string ParseUuid(ReadOnlySequence<byte> payload)
    {
        if (payload.Length >= 16)
        {
            Span<byte> bytes = stackalloc byte[16];
            payload.Slice(0, 16).CopyTo(bytes);
            // RFC 4122 order, most significant byte first — which is how Asterisk puts the
            // dialplan's UUID on the wire, and what the capture shows. Guid's own layout is
            // little-endian for the first three fields, so without bigEndian: true the first
            // eleven characters of every channel id come out reversed.
            return new Guid(bytes, bigEndian: true).ToString();
        }

        // Fallback: treat as UTF-8 string
        return Encoding.UTF8.GetString(payload);
    }


    public async ValueTask DisposeAsync()
    {
        // Atomic: three parties can dispose one session — the handler's `await using`, the server's
        // stop walking its sessions, and a consumer holding it as an IAudioStream.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        RetireUnservedClock();
        await _cts.CancelAsync().ConfigureAwait(false);
        _audioInChannel.Writer.TryComplete();

        if (_pipeFillTask is not null)
            await _pipeFillTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_readPumpTask is not null)
            await _readPumpTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        // Publishes the ending only if the pump did not; then completes the sequence.
        _state.TryEnd(error: false);
        _state.Dispose();
        _cts.Dispose();

        await _stream.DisposeAsync().ConfigureAwait(false);
    }
}
