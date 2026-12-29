// Architectural note: this session implements IChanWebSocketSession (sub-interface of IAudioStream)
// instead of folding chan_websocket-specific methods into IAudioStream, because the AudioSocket
// TCP protocol doesn't share the text-frame control channel. Consumers cast the IAudioStream
// returned by IAudioServer.GetStream when they know they're talking to chan_websocket.
using System.Buffers;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Reactive.Subjects;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Verbara.Sdk;
using Verbara.Sdk.Ari.Diagnostics;

namespace Verbara.Sdk.Ari.Audio;

internal static partial class WebSocketAudioSessionLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "[WebSocketAudio] Transport failed under a live session, which ends as Error then Disconnected: channel_id={ChannelId}")]
    public static partial void TransportFailed(ILogger logger, Exception exception, string channelId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[WebSocketAudio] A second MEDIA_START on one connection is ignored: path_segment={PathSegment} first_channel_id={FirstChannelId} ignored_channel_id={IgnoredChannelId}")]
    public static partial void SecondMediaStartIgnored(ILogger logger, string pathSegment, string firstChannelId, string ignoredChannelId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[WebSocketAudio] A ControlMessages subscriber threw; the stream and the other subscribers went on: message_type={MessageType} channel_id={ChannelId}")]
    public static partial void ControlMessageSubscriberFailed(ILogger logger, Exception exception, string messageType, string channelId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[WebSocketAudio] A ControlMessages subscriber threw on the completion; the disposal went on: channel_id={ChannelId}")]
    public static partial void ControlMessageSubscriberFailedOnCompletion(ILogger logger, Exception exception, string channelId);
}

/// <summary>How a WebSocket audio connection's wait for its first frame ended.</summary>
internal enum WebSocketFirstFrameKind
{
    /// <summary>A text frame that parses as <c>MEDIA_START</c> and names a call.</summary>
    MediaStart,

    /// <summary>A binary frame: the stream's first audio frame.</summary>
    Binary,

    /// <summary>A text frame that is not a <c>MEDIA_START</c> naming a call.</summary>
    Text,

    /// <summary>The connection ended before any frame: a close frame, a reset, or the session's disposal.</summary>
    Ended,
}

/// <summary>The first frame of a WebSocket audio connection, as far as its key is concerned.</summary>
/// <param name="Kind">What the first frame was.</param>
/// <param name="Value">For <see cref="WebSocketFirstFrameKind.MediaStart"/> the <c>channel_id</c>; for <see cref="WebSocketFirstFrameKind.Text"/> the event the frame names, if any.</param>
internal readonly record struct WebSocketFirstFrame(WebSocketFirstFrameKind Kind, string? Value = null);

/// <summary>
/// A single WebSocket audio connection. Receives binary frames via ManagedWebSocket
/// (audio payload) and text frames read in the format Asterisk sends them: <c>MEDIA_START</c> as the stream's
/// state (<see cref="MediaStart"/>), every other frame as a <see cref="ChanWebSocketControlMessage"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>The ending.</b> A close frame from the peer, whatever its status, ends the session as the peer's close: it
/// answers with one close frame, then publishes <see cref="AudioStreamState.Disconnected"/>. A connection that fails
/// while the session is live, reset or ended with no close frame, is a failed transport: the session writes a Warning,
/// counts it on <c>audio.transport.failures</c>, then publishes <see cref="AudioStreamState.Error"/> and
/// <see cref="AudioStreamState.Disconnected"/>. A disposal, which a server stop also ends in, sends one close frame,
/// keeps reading until the peer answers or <see cref="CloseBound"/> runs out, and only then stops the read; it publishes
/// <see cref="AudioStreamState.Disconnected"/> alone, even when the connection fails while it is in progress.
/// </para>
/// <para>
/// <b>A write and the ending.</b> A write that finds the stream ended throws <see cref="ObjectDisposedException"/>. A write
/// whose send fails takes the type of the ending the session declares: <see cref="ObjectDisposedException"/>, with the
/// transport's failure inside, when the peer closed the stream or the disposal cut the write short; the transport's own
/// failure when the ending is a failed transport.
/// </para>
/// <para>
/// <b>The instruments.</b> Records the <c>Verbara.Sdk.Ari.Audio</c> instruments, each measurement tagged
/// <c>audio.transport=websocket</c>: the stream opened at its start and closed at its one ending, the
/// non-empty binary messages and their payload bytes received and sent, the time from receipt to the
/// consumer's read, each received frame the full buffer drops, and a transport failure under a live session. A
/// failure of a <see cref="ControlMessages"/> subscriber is counted untagged. It records no hangup or error frames:
/// those instruments count AudioSocket frames. On chan_websocket a hangup is the peer's close frame, which ends the
/// session, and its <c>ERROR</c> is a control message.
/// </para>
/// </remarks>
internal sealed class WebSocketAudioSession : IChanWebSocketSession
{
    /// <summary>
    /// The closing handshake's one bound: the answer to a peer's close, and a disposal's close plus its wait for the
    /// peer's answer, together. A server stop disposes its sessions concurrently, so it spends one bound too.
    /// </summary>
    internal static readonly TimeSpan CloseBound = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long the writes whose sends failed, with the send lock held, wait for the read pump to say how the stream ends:
    /// once per stream, counted from its first failed send, so a write that fails after it waits only for what is left.
    /// Measured against Asterisk, the peer's close is read at most 8.6 ms before such a send fails; this is a twentieth of
    /// <see cref="CloseBound"/>, so the answer to that close, which waits for the lock, keeps its bound.
    /// </summary>
    internal static readonly TimeSpan VerdictBound = TimeSpan.FromMilliseconds(50);

    private readonly WebSocket _webSocket;
    private readonly AudioStreamStateChannel _state;
    private readonly Subject<ChanWebSocketControlMessage> _controlSubject = new();
    private readonly GuardedControlMessages _controlMessages;
    private readonly Channel<ReceivedAudioFrame> _audioInChannel;
    private readonly CancellationTokenSource _cts = new();
    private readonly ILogger _logger;
    private readonly string _pathSegment;
    // Never disposed: a write waiting for it when the stream is disposed must still get it, find the stream ended and
    // throw, and a disposed semaphore wakes no waiter. No wait handle is ever taken from it, so it holds nothing to free.
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private Task? _readPumpTask;
    private int _disposed;

    // Set by the read pump, before it publishes the ending, when the transport failed under a live stream; read by a
    // write whose send failed, to tell a failure of the transport from a disposal that cut the write short.
    private int _transportFailed;

    // Completed once, by the read pump, as soon as it knows how the stream ends: true for an orderly ending (the peer's
    // close, or an ending on this side), false for a failed transport, as the ending it publishes. Always completed
    // before the pump asks for the send lock, so a write that waits for it with the lock held never waits on itself.
    private readonly TaskCompletionSource<bool> _pumpVerdict = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The Stopwatch timestamp at which the wait for that verdict runs out, or 0 before any send has failed: set once, by
    // the first failed send, so every write that fails after it shares the one VerdictBound.
    private long _verdictDeadline;
    private string _channelId;

    // The channel_id of the connection's first MEDIA_START, written and read by the read pump only.
    private string? _firstMediaStartChannelId;
    private volatile bool _isNamed;
    private bool _firstFrameRead;
    private int _mediaStarts;

    // Set once, by the read pump, from the connection's first MEDIA_START. Format and SampleRate read it over the
    // constructor's default, so one reference write publishes all three: no reader sees the new format before it.
    private readonly string _defaultFormat;
    private readonly int _defaultSampleRate;
    private ChanWebSocketMediaStart? _mediaStart;

    // Completed once, by the read pump: with the first frame of any type, or with Ended when the pump ends first.
    private readonly TaskCompletionSource<WebSocketFirstFrame> _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Completed once, by the first disposal, when its close and its wait for the peer's answer are over, whichever way.
    private readonly TaskCompletionSource _closeHandshake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The key this stream is registered under: the <c>channel_id</c> its first frame named when that frame was
    /// <c>MEDIA_START</c>, otherwise the upgrade path's last segment. It changes at most once, before the server
    /// registers or announces the session, so no consumer sees two values.
    /// </summary>
    public string ChannelId => Volatile.Read(ref _channelId);

    /// <summary>
    /// True once the session is keyed by the call its <c>MEDIA_START</c> named; false while it is keyed by its path
    /// segment. A named session outranks an unnamed one that presents the same value.
    /// </summary>
    internal bool IsNamed => _isNamed;

    /// <summary>Completes with the connection's first frame, or with <see cref="WebSocketFirstFrameKind.Ended"/>.</summary>
    internal Task<WebSocketFirstFrame> FirstFrame => _firstFrame.Task;

    /// <summary>
    /// Completes when the first disposal has sent its close and stopped waiting for the peer's answer: on the answer,
    /// on the bound, or at once when there was nothing to wait for. A second disposal returns immediately, so a caller
    /// that must not release the connection under a handshake in progress awaits this after its own disposal. It is
    /// bounded by <see cref="CloseBound"/> and completes before the disposal publishes anything to a subscriber.
    /// </summary>
    internal Task CloseHandshake => _closeHandshake.Task;
    /// <summary>The server's configured format until the connection's first <c>MEDIA_START</c>, then the one it names.</summary>
    public string Format => MediaStart?.Format ?? _defaultFormat;

    /// <summary>The rate of <see cref="Format"/>, derived as <see cref="ChanWebSocketMediaStart.Rate"/> is.</summary>
    public int SampleRate => MediaStart?.Rate ?? _defaultSampleRate;

    /// <inheritdoc />
    public ChanWebSocketMediaStart? MediaStart => Volatile.Read(ref _mediaStart);
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _webSocket.State == WebSocketState.Open;
    public IObservable<AudioStreamState> StateChanges => _state;
    public IObservable<ChanWebSocketControlMessage> ControlMessages => _controlMessages;

    /// <summary>
    /// Completes when the session's ending is published, before any observer is notified of it: the
    /// signal its server waits on instead of the consumers' observable.
    /// </summary>
    internal Task Ended => _state.Ended;

    /// <param name="webSocket">The upgraded connection.</param>
    /// <param name="channelId">The upgrade path's last segment: the key until <see cref="Rekey"/>.</param>
    /// <param name="format">The audio format the connection carries.</param>
    /// <param name="logger">
    /// Where a consumer's <see cref="StateChanges"/> observer that throws, and a transport failure under a
    /// live session, are reported. Required, so a call site cannot compile without it and silently lose
    /// those lines; the server passes its own.
    /// </param>
    internal WebSocketAudioSession(WebSocket webSocket, string channelId, string format, ILogger logger)
    {
        _webSocket = webSocket;
        _logger = logger;
        _channelId = channelId;
        _pathSegment = channelId;
        _state = new AudioStreamStateChannel(AudioStreamState.Connected, logger, () => ChannelId);
        _controlMessages = new GuardedControlMessages(this);
        _defaultFormat = format;
        _defaultSampleRate = AudioFormats.SampleRateOf(format);

        // DropOldest never refuses a write for a full buffer: the channel discards its oldest frame instead, and
        // reports it only through this callback, so TryWrite in the pump cannot see a drop. The read never waits for a
        // slow consumer.
        _audioInChannel = Channel.CreateBounded<ReceivedAudioFrame>(
            new BoundedChannelOptions(1000)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            },
            static _ => AudioStreamMetrics.FramesDropped.Add(1, AudioStreamMetrics.WebSocketTransport));
    }

    /// <summary>
    /// Keys the session by the call its <c>MEDIA_START</c> named. The server calls it once, before it registers or
    /// announces the session.
    /// </summary>
    internal void Rekey(string channelId)
    {
        Volatile.Write(ref _channelId, channelId);
        _isNamed = true;
    }

    internal void Start()
    {
        // The stream is open from here: the server starts the session right after the upgrade. Its one
        // ending, whoever publishes it, counts it closed with the same tag.
        _state.RecordOpened(AudioStreamMetrics.WebSocketTransport);
        _readPumpTask = Task.Run(() => ReadPumpAsync(_cts.Token), CancellationToken.None);
    }

    private async Task ReadPumpAsync(CancellationToken ct)
    {
        var bufferWriter = new ArrayBufferWriter<byte>(8192);
        var transportFailed = false;

        try
        {
            // CloseSent too: a disposal sends its close frame first and this loop then reads until the peer's answer,
            // so the answer is read instead of aborted. Frames read meanwhile are handled as usual; the audio channel is
            // complete by then, so an audio frame goes nowhere.
            while (!ct.IsCancellationRequested
                   && _webSocket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                bufferWriter.Clear();
                ValueWebSocketReceiveResult result;

                do
                {
                    var memory = bufferWriter.GetMemory(4096);
                    result = await _webSocket.ReceiveAsync(memory, ct).ConfigureAwait(false);
                    bufferWriter.Advance(result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    // A close before the first frame ends the server's wait to be named first, so a connection whose
                    // answer is still in flight is never announced. Then the answer, before the `finally` publishes
                    // the ending: the peer has its reply before any consumer reacts to Disconnected. When this is the
                    // answer to this side's own close, the socket is Closed and nothing is sent.
                    _firstFrame.TrySetResult(new WebSocketFirstFrame(WebSocketFirstFrameKind.Ended));

                    // The verdict before the lock: a write under way when the peer then cuts the connection fails holding
                    // the lock this answer waits for, and reads the verdict to end as the peer's close.
                    _pumpVerdict.TrySetResult(true);
                    using var answerBound = new CancellationTokenSource(CloseBound);
                    await CloseOnceAsync(_webSocket.CloseStatus ?? WebSocketCloseStatus.NormalClosure, answerBound.Token).ConfigureAwait(false);
                    break;
                }

                // A text frame is read once: whether it is MEDIA_START, the call it names and the record it maps to all
                // come from this one read, so they cannot disagree.
                var text = result.MessageType == WebSocketMessageType.Text
                    ? ChanWebSocketMediaStartParser.Read(bufferWriter.WrittenSpan)
                    : null;
                var head = text?.Head ?? default;
                var isMediaStart = text is not null
                    && string.Equals(head.Event, ChanWebSocketTextFrameHead.MediaStartEvent, StringComparison.Ordinal);

                // Stream state, never a control message, and read before the first-frame decision below: a naming
                // MEDIA_START has filled MediaStart, Format and SampleRate before the server can announce the stream.
                if (isMediaStart)
                    OnMediaStart(text!, head.ChannelId);

                // The first frame decides the key, once, whatever it is; the server reads the decision before it
                // registers the session. The frame itself is handled below like any other: a binary first frame is
                // the stream's first audio frame.
                if (!_firstFrameRead)
                {
                    _firstFrameRead = true;
                    _firstFrame.TrySetResult(result.MessageType != WebSocketMessageType.Text
                        ? new WebSocketFirstFrame(WebSocketFirstFrameKind.Binary)
                        : head.IsMediaStart
                            ? new WebSocketFirstFrame(WebSocketFirstFrameKind.MediaStart, head.ChannelId)
                            : new WebSocketFirstFrame(WebSocketFirstFrameKind.Text, head.Event));
                }

                if (bufferWriter.WrittenCount == 0)
                    continue;

                switch (result.MessageType)
                {
                    case WebSocketMessageType.Binary:
                        // Non-empty by the check above, so an empty message counts as no frame received,
                        // as an empty AudioSocket audio frame does.
                        AudioStreamMetrics.FramesReceived.Add(1, AudioStreamMetrics.WebSocketTransport);
                        AudioStreamMetrics.BytesReceived.Add(bufferWriter.WrittenCount, AudioStreamMetrics.WebSocketTransport);
                        _audioInChannel.Writer.TryWrite(new ReceivedAudioFrame(bufferWriter.WrittenMemory.ToArray(), Stopwatch.GetTimestamp()));
                        break;

                    case WebSocketMessageType.Text when isMediaStart:
                        // Handled above, as state.
                        break;

                    case WebSocketMessageType.Text:
                        TryDispatchControlMessage(text!);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Pump cancelled — normal shutdown path.
        }
        catch (WebSocketException ex)
        {
            // The peer's orderly ending is its close frame, which the loop above leaves on without an
            // exception, whatever status the frame carries: the close code says the peer ended the stream, not
            // who failed. Measured through the server: a connection reset raises ConnectionClosedPrematurely
            // over the socket's reset, and a connection that ends without a close frame raises
            // ConnectionClosedPrematurely with no inner exception; both are failed transports, so the ending
            // is Error then Disconnected. The session is still Connected here: only this pump's `finally` and
            // a disposal that has awaited this pump publish its ending. Reported before the `finally`
            // publishes it, so whoever reacts to Error already finds the line and the count.
            // The `_disposed` filter keeps an ending on this side an ending without an error: the disposal,
            // which a server stop also ends in, sets it before it cancels or closes anything, so a connection
            // that fails while that ending is in progress is neither reported nor classified as a failure.
            if (Volatile.Read(ref _disposed) == 0)
            {
                WebSocketAudioSessionLog.TransportFailed(_logger, ex, ChannelId);
                try
                {
                    AudioStreamMetrics.TransportFailures.Add(1, AudioStreamMetrics.WebSocketTransport);
                }
                catch (Exception listenerFailure) when (listenerFailure is not OutOfMemoryException)
                {
                    // A host's metric listener failed: the measurement is lost, and the ending still reads as a failure.
                }

                transportFailed = true;
                Volatile.Write(ref _transportFailed, 1);
                _pumpVerdict.TrySetResult(false);
            }
        }
        finally
        {
            // A connection that ends before its first frame ends its server's wait as Ended, distinct from
            // unnamed: the server then neither registers nor announces it.
            _firstFrame.TrySetResult(new WebSocketFirstFrame(WebSocketFirstFrameKind.Ended));
            _pumpVerdict.TrySetResult(!transportFailed);
            _audioInChannel.Writer.TryComplete();
            _state.TryEnd(error: transportFailed);
        }
    }

    // The first MEDIA_START on the connection, whenever it arrives, fills MediaStart and the stream's format, once, and
    // is traced once. Only the first frame names the stream (the server decides that from FirstFrame); a later one
    // re-keys nothing, and a second one on the connection changes nothing and is recorded at Debug.
    private void OnMediaStart(ChanWebSocketTextFrame frame, string? channelId)
    {
        if (Interlocked.Increment(ref _mediaStarts) != 1)
        {
            LogSecondMediaStart(channelId);
            return;
        }

        _firstMediaStartChannelId = channelId;
        var mediaStart = ChanWebSocketInboundReader.ReadMediaStart(frame, _defaultFormat);
        Volatile.Write(ref _mediaStart, mediaStart);
        EmitMediaStarted(mediaStart);
    }

    // The MEDIA_START that fills MediaStart, mirrored once onto Activity.Current, tagged with the call the frame names
    // (not the key, which a late frame never changes). No media.channels tag: it is 1 on every frame.
    private static void EmitMediaStarted(ChanWebSocketMediaStart mediaStart)
    {
        var activity = Activity.Current;
        if (activity is null) return;

        activity.AddEvent(new ActivityEvent(
            VerbaraSemanticConventions.Events.MediaStarted,
            tags: new ActivityTagsCollection
            {
                [VerbaraSemanticConventions.Channel.Id] = mediaStart.ChannelId,
                [VerbaraSemanticConventions.Media.Codec] = mediaStart.Format,
                [VerbaraSemanticConventions.Media.SampleRate] = mediaStart.Rate,
            }));
    }

    // Names the path segment and the connection's first MEDIA_START, never the session's key: the server re-keys
    // the session on its own continuation, so the pump can read a second MEDIA_START before the key has changed.
    // When that MEDIA_START was the first frame and ended the server's wait to be named, its channel_id is the key.
    private void LogSecondMediaStart(string? ignoredChannelId)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            var segment = ChanWebSocketMediaStartParser.ForLog(_pathSegment);
            var first = ChanWebSocketMediaStartParser.ForLog(_firstMediaStartChannelId);
            var ignored = ChanWebSocketMediaStartParser.ForLog(ignoredChannelId);
            WebSocketAudioSessionLog.SecondMediaStartIgnored(_logger, segment, first, ignored);
        }
    }

    // Every text frame that is not MEDIA_START is published: as the typed record its event maps to, or as the generic
    // record with its event name and exact text. None is dropped. The reader maps MEDIA_START to no record, so it can
    // never be published here even if a caller routed one this way.
    private void TryDispatchControlMessage(ChanWebSocketTextFrame frame)
    {
        var message = ChanWebSocketInboundReader.ReadMessage(frame);
        if (message is null)
            return;

        EmitActivityEvent(message);
        _controlSubject.OnNext(message);
    }

    // Mirrors event-shaped control messages onto Activity.Current as span events
    // (not span tags) so consumer traces capture DTMF arrivals and mark acknowledgements without
    // overwriting span attributes. No-op if no span is active on the current
    // execution context, matching OTel event semantics. DTMF_END carries no duration, so no duration tag.
    private void EmitActivityEvent(ChanWebSocketControlMessage message)
    {
        var activity = Activity.Current;
        if (activity is null) return;

        switch (message)
        {
            case ChanWebSocketDtmf dtmf:
                activity.AddEvent(new ActivityEvent(
                    VerbaraSemanticConventions.Events.DtmfReceived,
                    tags: new ActivityTagsCollection
                    {
                        [VerbaraSemanticConventions.Channel.Id] = ChannelId,
                        ["asterisk.dtmf.digit"] = dtmf.Digit,
                    }));
                break;
            case ChanWebSocketMediaMarkProcessed markProcessed:
                activity.AddEvent(new ActivityEvent(
                    VerbaraSemanticConventions.Events.MediaMarkProcessed,
                    tags: new ActivityTagsCollection
                    {
                        [VerbaraSemanticConventions.Channel.Id] = ChannelId,
                        ["asterisk.media.mark"] = markProcessed.Mark,
                    }));
                break;
        }
    }

    public async ValueTask<ReadOnlyMemory<byte>> ReadFrameAsync(CancellationToken cancellationToken = default)
    {
        if (await _audioInChannel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
            && _audioInChannel.Reader.TryRead(out var frame))
        {
            // Only non-empty messages are queued, so every read records one value.
            AudioStreamMetrics.FrameLatency.Record(
                Stopwatch.GetElapsedTime(frame.ReceivedTimestamp).TotalMilliseconds,
                AudioStreamMetrics.WebSocketTransport);
            return frame.Payload;
        }
        return ReadOnlyMemory<byte>.Empty;
    }

    // Not async: the one state machine on the path is SendUnderLockAsync's, which also counts the frame once it is sent.
    public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> audioData, CancellationToken cancellationToken = default)
        => SendUnderLockAsync(audioData, WebSocketMessageType.Binary, cancellationToken);

    // The refusals a session can predict from its own state are thrown before anything is written, and synchronously:
    // each Send…Async below is the non-async front half (argument, then state, then encoding in the connection's format,
    // then length) and returns the ValueTask of the async back half, which takes the send lock, refuses a stream that has
    // ended under it (an ending is a race with the write, so it is decided there and not here), and writes.

    private const string FormatNotYetKnownMessage =
        "No MEDIA_START has been read yet, so the connection's control format is not yet known: keep " +
        "AudioServerOptions.MediaStartTimeout at its default so the stream is announced once Asterisk's MEDIA_START has " +
        "been read, or call once MediaStart is set.";

    private const string SetMediaDirectionNeedsJsonMessage =
        "The connection's control format is plain text; Asterisk accepts SET_MEDIA_DIRECTION in JSON only — pass " +
        "f(json) as the TransportData of a channel you create through ARI externalMedia, add f(json) to a dial string " +
        "you write, or set control_message_format = json in chan_websocket.conf.";

    public ValueTask SendMarkAsync(string mark, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mark);
        var format = NegotiatedFormat();
        var command = ChanWebSocketControlMessageSerializer.SerializeToUtf8Bytes(new ChanWebSocketMarkMedia(mark), format);
        if (command.Length > ChanWebSocketControlMessageSerializer.MaxCommandBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(mark),
                command.Length,
                $"The MARK_MEDIA command for this mark is {command.Length} bytes in {format}, over the " +
                $"{ChanWebSocketControlMessageSerializer.MaxCommandBytes}-byte text frame chan_websocket reads (a longer one is " +
                "dropped unread, with no reply); nothing was written. A mark may carry at most 117 bytes in PlainText, 84 in " +
                "Json before escaping.");
        }

        return SendCommandAsync(command, cancellationToken);
    }

    public ValueTask SendSetMediaDirectionAsync(
        ChanWebSocketMediaDirection direction,
        CancellationToken cancellationToken = default)
    {
        var format = NegotiatedFormat();
        if (format != ChanWebSocketControlMessageFormat.Json)
            throw new InvalidOperationException(SetMediaDirectionNeedsJsonMessage);

        var command = ChanWebSocketControlMessageSerializer.SerializeToUtf8Bytes(new ChanWebSocketSetMediaDirection(direction), format);
        return SendCommandAsync(command, cancellationToken);
    }

    public ValueTask SendFlushMediaAsync(CancellationToken cancellationToken = default)
        => SendFixedCommandAsync(new ChanWebSocketFlushMedia(), cancellationToken);

    public ValueTask SendPauseMediaAsync(CancellationToken cancellationToken = default)
        => SendFixedCommandAsync(new ChanWebSocketPauseMedia(), cancellationToken);

    public ValueTask SendContinueMediaAsync(CancellationToken cancellationToken = default)
        => SendFixedCommandAsync(new ChanWebSocketContinueMedia(), cancellationToken);

    public ValueTask SendGetStatusAsync(CancellationToken cancellationToken = default)
        => SendFixedCommandAsync(new ChanWebSocketGetStatus(), cancellationToken);

    public ValueTask SendStartMediaBufferingAsync(CancellationToken cancellationToken = default)
        => SendFixedCommandAsync(new ChanWebSocketStartMediaBuffering(), cancellationToken);

    public ValueTask SendReportQueueDrainedAsync(CancellationToken cancellationToken = default)
        => SendFixedCommandAsync(new ChanWebSocketReportQueueDrained(), cancellationToken);

    public ValueTask SendStopMediaBufferingAsync(string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(correlationId);
        var format = NegotiatedFormat();
        var command = ChanWebSocketControlMessageSerializer.SerializeToUtf8Bytes(new ChanWebSocketStopMediaBuffering(correlationId), format);
        if (command.Length > ChanWebSocketControlMessageSerializer.MaxCommandBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(correlationId),
                command.Length,
                $"The STOP_MEDIA_BUFFERING command for this id is {command.Length} bytes in {format}, over the " +
                $"{ChanWebSocketControlMessageSerializer.MaxCommandBytes}-byte text frame chan_websocket reads (a longer one is " +
                "dropped unread, with no reply); nothing was written. An id may carry at most 107 bytes in PlainText, 74 in " +
                "Json before escaping.");
        }

        return SendCommandAsync(command, cancellationToken);
    }

    // A command whose length the caller cannot set: it always fits the frame (the longest, START_MEDIA_BUFFERING in
    // JSON, is 35 bytes), so the only refusal is a format not yet known.
    private ValueTask SendFixedCommandAsync(ChanWebSocketControlMessage record, CancellationToken cancellationToken)
        => SendCommandAsync(ChanWebSocketControlMessageSerializer.SerializeToUtf8Bytes(record, NegotiatedFormat()), cancellationToken);

    // The connection's control format: the first MEDIA_START's, read once from the one write that publishes it. Before
    // one has been read there is none, and no command is written.
    private ChanWebSocketControlMessageFormat NegotiatedFormat() =>
        MediaStart?.ControlMessageFormat ?? throw new InvalidOperationException(FormatNotYetKnownMessage);

    private ValueTask SendCommandAsync(ReadOnlyMemory<byte> command, CancellationToken cancellationToken)
        => SendUnderLockAsync(command, WebSocketMessageType.Text, cancellationToken);

    private const string StreamEndedMessage =
        "The stream has ended: its peer closed it, its transport failed, or it was disposed. Nothing was written.";

    private const string DisposedUnderWriteMessage =
        "The stream has ended: it was disposed while this write was under way, so the write may have been cut short.";

    private const string PeerClosedUnderWriteMessage =
        "The stream has ended: its peer closed it while this write was under way, so the write may have been cut short.";

    // The one send of an audio frame or a command. Whether the stream has ended is read under the send lock, which the
    // answer to a peer's close and a disposal's close take too: a write either goes out before that close, or finds the
    // stream ended and throws ObjectDisposedException, whichever step of the ending it meets (the peer's close received,
    // the answer sent, the transport failed, the disposal done). So the type a consumer catches never depends on a race
    // inside the ending. A disposed stream refuses before the wait, so a disposal still wins over a cancelled token, as
    // it did when the lock was disposed with the stream; an ended one reads the token first, as every wait does.
    //
    // One step of the ending does not take the lock: a failed read aborts the socket from inside the transport. Landing
    // between the check and the send, it makes the send refuse with InvalidState before writing anything, which is the
    // same as finding the stream ended and is reported as such. A failure under a write that passed the check takes the
    // type of the ending the session declares. The disposal aborts a write it could not wait for, and that write ends as
    // the disposal's ObjectDisposedException. A peer can close and then cut the connection with this write's data unread
    // (Asterisk hangs up under a burst this way): the session ends on that close, as an orderly ending, so the write ends
    // as ObjectDisposedException too, with the transport's failure inside. Otherwise the failure is the transport's own
    // and keeps its type. The read pump says which ending it is; a write that fails before it has said waits for it, with
    // the lock still held, until VerdictBound after the stream's first failed send, then keeps the transport's type if it
    // heard nothing. A caller that cancels that wait gets its OperationCanceledException, with the send's failure inside.
    //
    // An audio frame is counted once its message was sent, and a write that carried no audio counts no frame.
    private async ValueTask SendUnderLockAsync(ReadOnlyMemory<byte> payload, WebSocketMessageType messageType, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(WebSocketAudioSession), StreamEndedMessage);

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsConnected)
                throw new ObjectDisposedException(nameof(WebSocketAudioSession), StreamEndedMessage);

            try
            {
                await _webSocket.SendAsync(payload, messageType, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            }
            catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.InvalidState)
            {
                throw new ObjectDisposedException(StreamEndedMessage, ex);
            }
            catch (Exception ex) when (DisposalCutShort(ex, cancellationToken))
            {
                throw new ObjectDisposedException(DisposedUnderWriteMessage, ex);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException)
            {
                var ending = await EndingOfFailedSendAsync(ex, cancellationToken).ConfigureAwait(false);
                if (ending is not null)
                    throw ending;
                throw;
            }
        }
        finally
        {
            _sendLock.Release();
        }

        if (messageType == WebSocketMessageType.Binary && !payload.IsEmpty)
        {
            AudioStreamMetrics.FramesSent.Add(1, AudioStreamMetrics.WebSocketTransport);
            AudioStreamMetrics.BytesSent.Add(payload.Length, AudioStreamMetrics.WebSocketTransport);
        }
    }

    private const string CancelledUnderFailedWriteMessage =
        "The write was cancelled while it waited for the stream's ending, after its send failed; the send's failure is inside.";

    // The exception a send that failed under a live stream ends on, or null to keep the transport's: the ending the read
    // pump declares, read at once when it has one, else awaited until the stream's one verdict deadline, which the first
    // failed send sets VerdictBound ahead. The caller's cancellation still wins, and carries the send's failure. A
    // disposal begun during the wait cuts the write short as the disposal. Kept out of SendUnderLockAsync, so its
    // successful path carries no more state than one awaiter.
    private async Task<ObjectDisposedException?> EndingOfFailedSendAsync(Exception failure, CancellationToken cancellationToken)
    {
        var now = Stopwatch.GetTimestamp();
        var deadline = now + (long)(VerdictBound.TotalSeconds * Stopwatch.Frequency);
        var set = Interlocked.CompareExchange(ref _verdictDeadline, deadline, 0);
        if (set != 0)
            deadline = set;
        var left = Stopwatch.GetElapsedTime(now, deadline);

        bool orderly;
        try
        {
            orderly = await _pumpVerdict.Task.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            orderly = false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(CancelledUnderFailedWriteMessage, failure, cancellationToken);
        }

        if (DisposalCutShort(failure, cancellationToken))
            return new ObjectDisposedException(DisposedUnderWriteMessage, failure);
        return orderly && Volatile.Read(ref _transportFailed) == 0
            ? new ObjectDisposedException(PeerClosedUnderWriteMessage, failure)
            : null;
    }

    // A send that failed because this side's disposal aborted it: the disposal has begun, the transport had not failed
    // first (the pump records that before it publishes the ending a disposal can follow), and the caller did not cancel.
    private bool DisposalCutShort(Exception ex, CancellationToken cancellationToken) =>
        Volatile.Read(ref _disposed) != 0
        && Volatile.Read(ref _transportFailed) == 0
        && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested);

    // The one place a close frame is sent: the pump's answer to a peer's close and a disposal's own close both come
    // here. WebSocket allows one send at a time, so it takes the send lock; it sends only from Open or CloseReceived,
    // read under that lock, so the answer and a racing disposal send one close between them. `bound` is the caller's
    // own CloseBound source, never a token that asked for the ending. A close that cannot be sent is not a second
    // ending: every failure the send can raise ends here.
    private async Task CloseOnceAsync(WebSocketCloseStatus status, CancellationToken bound)
    {
        try
        {
            await _sendLock.WaitAsync(bound).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A write holds the lock past the bound, on a peer that stopped reading: the ending goes on without the
            // close frame rather than wait on that write.
            return;
        }

        try
        {
            if (_webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _webSocket.CloseOutputAsync(status, statusDescription: null, bound).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // The connection already failed or closed under the send: the peer cannot hear a close any more.
        }
        catch (IOException)
        {
            // The transport refused the write (a reset or a closed socket): the same as above, one layer down.
        }
        catch (ObjectDisposedException)
        {
            // The socket was released under the send; nothing remains to close.
        }
        catch (OperationCanceledException)
        {
            // The bound ran out mid-send, on a peer that is not reading: the ending does not wait longer.
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Atomic: the connection handler that owns this session disposes it on its way out, and a
        // consumer holding it as an IAudioStream can dispose it at the same moment.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _audioInChannel.Writer.TryComplete();

        // The close goes out before anything stops the read, whether or not a read is pending: a cancelled receive
        // aborts the socket, and an aborted socket sends nothing. Then the pump, still reading, takes the peer's
        // answer and leaves on it. One bound covers the send and that wait together, so a peer that never answers
        // costs the disposal one bound.
        try
        {
            using var closeBound = new CancellationTokenSource(CloseBound);
            await CloseOnceAsync(WebSocketCloseStatus.NormalClosure, closeBound.Token).ConfigureAwait(false);

            if (_readPumpTask is not null)
                await _readPumpTask.WaitAsync(closeBound.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            // The handshake is over, answered or not: a server handler that joined this disposal may release the
            // connection now.
            _closeHandshake.TrySetResult();
        }

        // Last: aborts a receive still pending once the bound is spent, on a peer that never answered.
        await _cts.CancelAsync().ConfigureAwait(false);

        if (_readPumpTask is not null)
            await _readPumpTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        // Publishes the ending only if the pump did not (a pump never started); then completes it.
        _firstFrame.TrySetResult(new WebSocketFirstFrame(WebSocketFirstFrameKind.Ended));
        _state.TryEnd(error: false);
        _state.Dispose();
        _controlSubject.OnCompleted();
        _controlSubject.Dispose();
        _webSocket.Dispose();
        _cts.Dispose();
    }

    // One failure of a ControlMessages subscriber: counted once, then written once at Warning, with the exception.
    // A null message is the completion. A metric listener that fails on the count loses only the count, and a logger that
    // fails on the line only the line.
    private void ReportControlSubscriberFailure(Exception exception, ChanWebSocketControlMessage? message)
    {
        try
        {
            AudioStreamMetrics.ControlMessageSubscriberFaults.Add(1);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A host's metric listener failed: the measurement is lost, the line below is still written, and the read
            // pump, a disposal and the other subscribers go on.
        }

        try
        {
            if (message is null)
                WebSocketAudioSessionLog.ControlMessageSubscriberFailedOnCompletion(_logger, exception, ChannelId);
            else
                WebSocketAudioSessionLog.ControlMessageSubscriberFailed(_logger, exception, message.GetType().Name, ChannelId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The host's logger failed on the report: the line is lost, and the read pump, a disposal and the other
            // subscribers go on.
        }
    }

    /// <summary>
    /// <see cref="ControlMessages"/>: each subscriber behind its own guard. An exception a subscriber throws on the
    /// delivering thread, on a message or on the completion, is reported and goes no further: the read pump, a
    /// disposal and the other subscribers go on, and the subscriber stays subscribed. A subscription composed through
    /// an operator is ended by that operator on its first failure; the guard sees the exception after that and
    /// reports it the same way. A plain observable, not an Rx producer, so subscribing adds no safeguard of Rx's own.
    /// </summary>
    private sealed class GuardedControlMessages(WebSocketAudioSession owner) : IObservable<ChanWebSocketControlMessage>
    {
        public IDisposable Subscribe(IObserver<ChanWebSocketControlMessage> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            return owner._controlSubject.Subscribe(new GuardedObserver(owner, observer));
        }
    }

    /// <summary>One <see cref="ControlMessages"/> subscriber, behind the guard. A <c>Subject</c> replays nothing, so every
    /// notification is a publication.</summary>
    private sealed class GuardedObserver(WebSocketAudioSession owner, IObserver<ChanWebSocketControlMessage> inner)
        : IObserver<ChanWebSocketControlMessage>
    {
        public void OnNext(ChanWebSocketControlMessage value)
        {
            try
            {
                inner.OnNext(value);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Consumer code failed on a message: the line and the count are the only trace of it.
                owner.ReportControlSubscriberFailure(ex, value);
            }
        }

        public void OnCompleted()
        {
            try
            {
                inner.OnCompleted();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Raised by the disposal, which goes on to release the connection.
                owner.ReportControlSubscriberFailure(ex, message: null);
            }
        }

        public void OnError(Exception error)
        {
            try
            {
                inner.OnError(error);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The session never fails the sequence; guarded the same way should that change.
                owner.ReportControlSubscriberFailure(ex, message: null);
            }
        }
    }
}
