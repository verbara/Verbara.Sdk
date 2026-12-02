using Verbara.Sdk.Audio;

namespace Verbara.Sdk.VoiceAi.AudioSocket;

/// <summary>Configuration for <see cref="AudioSocketServer"/>.</summary>
public sealed class AudioSocketOptions
{
    /// <summary>IP address to listen on. Default: <c>0.0.0.0</c> (all interfaces).</summary>
    public string ListenAddress { get; set; } = "0.0.0.0";

    /// <summary>TCP port to listen on. Default: <c>9092</c>.</summary>
    public int Port { get; set; } = 9092;

    /// <summary>Maximum number of concurrent AudioSocket sessions. Default: <c>1000</c>.</summary>
    public int MaxConcurrentSessions { get; set; } = 1000;

    /// <summary>Default audio format for sessions. Default: <see cref="AudioFormat.Slin16Mono8kHz"/>.</summary>
    public AudioFormat DefaultFormat { get; set; } = AudioFormat.Slin16Mono8kHz;

    /// <summary>Receive buffer size in bytes. Default: <c>4096</c>.</summary>
    public int ReceiveBufferSize { get; set; } = 4096;

    /// <summary>
    /// How long a connection may take to send its identification frame before the server closes it.
    /// Default: <c>30 seconds</c>.
    /// </summary>
    /// <remarks>
    /// More than zero and at most 4 294 967 294 milliseconds (49.71 days), or
    /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> for no deadline. The server checks the value
    /// when it is constructed and throws <see cref="ArgumentOutOfRangeException"/> for any other; a value
    /// set after construction is read per connection unchecked. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>
    /// removes the deadline: a connection that never identifies itself keeps its
    /// <see cref="MaxConcurrentSessions"/> place until the server stops.
    /// </remarks>
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a session the server keeps may go untouched before the server hangs it up and the call goes on in
    /// the dialplan. Default: <c>60 seconds</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A one-shot deadline for the first touch, not an inactivity timeout. The clock starts once every
    /// <see cref="AudioSocketServer.OnSessionStarted"/> subscriber has returned and at least one of them completed
    /// (while a subscriber is still running, the session is served and the clock does not run). A touch is the
    /// first call to <see cref="AudioSocketSession.ReadAudioAsync"/>, <see cref="AudioSocketSession.WriteAudioAsync(ReadOnlyMemory{byte}, CancellationToken)"/>
    /// (either overload) or <see cref="AudioSocketSession.HangupAsync"/> on the session, before or after the clock
    /// started; it cancels the clock for the rest of the session's life, however long the session is quiet after it.
    /// A session that ends any other way before the deadline (the far end hangs up, its owner disposes it, the
    /// server stops) is not touched by the clock either.
    /// </para>
    /// <para>
    /// When the clock runs out, the server writes one AudioSocket hangup frame and closes the connection, as
    /// <see cref="AudioSocketSession.HangupAsync"/> does, so on Asterisk 20 and later <c>AudioSocket()</c> returns and
    /// the dialplan continues. It logs one Warning naming the channel id and counts the session once on
    /// <c>audiosocket.sessions.unserved</c>. A session nobody reads, writes or hangs up would otherwise hold the caller
    /// in silence until the far end gave up.
    /// </para>
    /// <para>
    /// More than zero and at most 4 294 967 294 milliseconds (49.71 days), or
    /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> for no deadline. The server checks the value when it
    /// is constructed and throws <see cref="ArgumentOutOfRangeException"/> for any other; a value set after
    /// construction is read per connection unchecked. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> keeps an
    /// untouched session open until the far end leaves or the server stops, as before 2.12.0. It does not change what
    /// happens to a session when <see cref="AudioSocketServer.OnSessionStarted"/> has no subscriber at all: the server
    /// ends that session at once.
    /// </para>
    /// <para>
    /// The default is ten times the slowest time measured from a session's start to its first touch by the SDK's own
    /// consumers under load (a Voice AI bridge whose vendor connection took about 5.6 s), rounded up. Raise it, or set
    /// it to <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>, for an application that holds a session aside
    /// and touches it later than that.
    /// </para>
    /// </remarks>
    public TimeSpan UnservedSessionTimeout { get; set; } = TimeSpan.FromSeconds(60);
}
