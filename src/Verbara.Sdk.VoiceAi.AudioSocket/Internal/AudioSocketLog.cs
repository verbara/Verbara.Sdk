using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Internal;

/// <summary>Source-generated high-performance log messages for AudioSocket.</summary>
internal static partial class AudioSocketLog
{
    // ── Server ──

    [LoggerMessage(Level = LogLevel.Information, Message = "[AudioSocket] Server listening on {Host}:{Port}")]
    public static partial void ServerListening(ILogger logger, string host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "[AudioSocket] Server stopped")]
    public static partial void ServerStopped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AudioSocket] Error accepting connection")]
    public static partial void AcceptError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] Connection did not send UUID frame within timeout, closing")]
    public static partial void NoUuidFrame(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] Session limit reached ({Limit}), rejecting connection")]
    public static partial void SessionLimitReached(ILogger logger, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] Channel {ChannelId} still has a live session after {WaitedMs} ms, refusing the connection that presented it again")]
    public static partial void ChannelIdInUse(ILogger logger, Guid channelId, long waitedMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[AudioSocket] Session started: channel_id={ChannelId}")]
    public static partial void SessionStarted(ILogger logger, Guid channelId);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AudioSocket] Error handling connection")]
    public static partial void HandleConnectionError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] An OnSessionStarted subscriber failed for channel {ChannelId}")]
    public static partial void SessionStartedSubscriberFailed(ILogger logger, Exception exception, Guid channelId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] Session for channel {ChannelId} was not served within UnservedSessionTimeout ({Timeout}); hanging up")]
    public static partial void SessionUnserved(ILogger logger, Guid channelId, TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] No OnSessionStarted subscriber for channel {ChannelId}; hanging up")]
    public static partial void NoSessionStartedSubscriber(ILogger logger, Guid channelId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] The stop returned with {Running} session hangup(s) still running")]
    public static partial void StopLeftHangupsRunning(ILogger logger, int running);

    // ── Session ──

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] Read loop ended for channel {ChannelId}")]
    public static partial void ReadLoopEnded(ILogger logger, Exception exception, Guid channelId);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AudioSocket] Out of memory in the read loop for channel {ChannelId}: the session ends")]
    public static partial void ReadLoopOutOfMemory(ILogger logger, Exception exception, Guid channelId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] Write failed on the transport for channel {ChannelId}, ending the session")]
    public static partial void WriteTransportFailed(ILogger logger, Exception exception, Guid channelId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] A hangup handler failed for channel {ChannelId}")]
    public static partial void HangupHandlerFailed(ILogger logger, Exception exception, Guid channelId);
}
