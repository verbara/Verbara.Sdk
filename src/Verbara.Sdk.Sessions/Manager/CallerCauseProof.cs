using Verbara.Sdk.Live.Server;

namespace Verbara.Sdk.Sessions.Manager;

/// <summary>
/// What the session engine read when a call opened from its creating channel's live arrival, compared again at the
/// ending: only when every reading is unchanged did the engine receive and apply every event of the call that Asterisk
/// delivered to the SDK's AMI session, and only then may the caller's own cause decide how the connected call ends.
/// </summary>
/// <remarks>
/// Every reading is taken over the SDK's own <c>AmiConnection</c>; over any other connection the readings do not exist and
/// no proof is built. Kept in memory only, inline in the call's episode state: a value, so the proof costs no object of
/// its own.
/// </remarks>
/// <param name="AttachmentStamp">The opening attachment's stamp, distinct for every real attach in the process.</param>
/// <param name="Server">The server instance the attachment is subscribed to.</param>
/// <param name="Connection">The identity of the server's connection instance.</param>
/// <param name="Reconnects">How many reconnects the server had reloaded after.</param>
/// <param name="Mark">The connection's loss mark at the creating channel's arrival: its AMI session and dropped count.</param>
/// <param name="HandlerFaults">How many of the attachment's handlers had thrown.</param>
/// <param name="UnattributedMarkers">How many originate or transfer reports the attachment could place on no call.</param>
/// <param name="ObserverFaults">How many times an observer of the connection had thrown.</param>
internal readonly record struct CallerCauseProof(
    long AttachmentStamp,
    VerbaraServer Server,
    Guid Connection,
    long Reconnects,
    SessionLossMark Mark,
    long HandlerFaults,
    long UnattributedMarkers,
    long ObserverFaults);
