using System.Diagnostics.Metrics;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Diagnostics;

/// <summary>
/// AudioSocket server metrics exposed via System.Diagnostics.Metrics.
/// Compatible with OpenTelemetry, Prometheus, dotnet-counters, and any .NET metrics consumer.
/// <para>
/// Usage: <c>dotnet-counters monitor --process-id &lt;pid&gt; Verbara.Sdk.VoiceAi.AudioSocket</c>
/// </para>
/// </summary>
public static class AudioSocketMetrics
{
    public static readonly Meter Meter = new("Verbara.Sdk.VoiceAi.AudioSocket", "1.0.0");

    // --- Counters ---

    /// <summary>Total AudioSocket connections accepted.</summary>
    public static readonly Counter<long> ConnectionsAccepted =
        Meter.CreateCounter<long>("audiosocket.connections.accepted", "connections",
            "Total AudioSocket connections accepted");

    /// <summary>Total AudioSocket connections closed.</summary>
    public static readonly Counter<long> ConnectionsClosed =
        Meter.CreateCounter<long>("audiosocket.connections.closed", "connections",
            "Total AudioSocket connections closed");

    /// <summary>Total AudioSocket frames received from Asterisk.</summary>
    public static readonly Counter<long> FramesReceived =
        Meter.CreateCounter<long>("audiosocket.frames.received", "frames",
            "Total AudioSocket frames received from Asterisk");

    /// <summary>Total AudioSocket frames sent to Asterisk.</summary>
    public static readonly Counter<long> FramesSent =
        Meter.CreateCounter<long>("audiosocket.frames.sent", "frames",
            "Total AudioSocket frames sent to Asterisk");

    /// <summary>Total bytes received from Asterisk via AudioSocket.</summary>
    public static readonly Counter<long> BytesReceived =
        Meter.CreateCounter<long>("audiosocket.bytes.received", "bytes",
            "Total bytes received from Asterisk via AudioSocket");

    /// <summary>Total bytes sent to Asterisk via AudioSocket.</summary>
    public static readonly Counter<long> BytesSent =
        Meter.CreateCounter<long>("audiosocket.bytes.sent", "bytes",
            "Total bytes sent to Asterisk via AudioSocket");

    /// <summary>
    /// <c>OnSessionStarted</c> subscriber failures: a subscriber that threw or whose task faulted, one per failure. Each
    /// is also logged at Warning; the other subscribers still run, and the connection is closed only when every
    /// subscriber failed.
    /// </summary>
    internal static readonly Counter<long> SessionStartedSubscriberFaults =
        Meter.CreateCounter<long>("audiosocket.subscriber_faults", "faults",
            "OnSessionStarted subscriber failures (a subscriber threw or its task faulted); the others still run");

    /// <summary>
    /// Sessions the server hung up because nobody read, wrote or hung them up within
    /// <see cref="AudioSocketOptions.UnservedSessionTimeout"/> of the moment every <c>OnSessionStarted</c> subscriber
    /// returned, one per session. Each is also logged once at Warning.
    /// </summary>
    internal static readonly Counter<long> SessionsUnserved =
        Meter.CreateCounter<long>("audiosocket.sessions.unserved", "sessions",
            "Sessions hung up because nobody read, wrote or hung them up within UnservedSessionTimeout");

    // --- Histograms ---

    /// <summary>Duration of AudioSocket sessions in milliseconds.</summary>
    public static readonly Histogram<double> SessionDurationMs =
        Meter.CreateHistogram<double>("audiosocket.session.duration_ms", "ms",
            "Duration of AudioSocket sessions");
}
