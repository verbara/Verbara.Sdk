namespace Verbara.Sdk.Sessions;

/// <summary>
/// Whether dialplan steps (Asterisk's <c>Newexten</c>) reach the session engine from one server, judged from what has
/// arrived on its current AMI session. The engine needs those steps to tell that a connected call's caller carries on
/// alone in the dialplan (<see cref="CallSessionState.LeftAlone"/>); without them such a call stays
/// <see cref="CallSessionState.Connected"/>.
/// </summary>
/// <remarks>
/// Asterisk sends <c>Newexten</c> only to a manager user that reads the <c>dialplan</c> class and whose event filter lets
/// it through, and it tells a client neither: the login reply names no read class. The value states what arrives, never
/// what the connection is configured to read, and the engine sends nothing to the PBX to find out.
/// </remarks>
public enum DialplanStepReception
{
    /// <summary>
    /// No evidence either way on the current AMI session: set at every login, a reconnect's included. A server that
    /// carries only originated calls, or none, stays here.
    /// </summary>
    NotYetObserved,

    /// <summary>At least one dialplan step has arrived on the current AMI session. Final for that session.</summary>
    Receiving,

    /// <summary>
    /// A caller that must have run a dialplan step produced none: a channel that arrived ringing on the current AMI
    /// session (not originated, not a <c>Local</c> channel) entered a bridge while no dialplan step had arrived on that
    /// session. A step that arrives later on the same session turns it into <see cref="Receiving"/>.
    /// </summary>
    NotReceiving,
}

/// <summary>
/// What the session engine knows, for one server, about the dialplan steps it receives
/// (<see cref="Manager.CallSessionManager.GetDialplanStepReception"/>).
/// </summary>
/// <param name="ServerId">The server the value is for, as it was attached.</param>
/// <param name="Reception">The value on the server's current AMI session.</param>
/// <param name="ChangedAt">When <paramref name="Reception"/> last changed, on the engine's clock.</param>
/// <param name="PreviousSessionReception">
/// The last value an earlier AMI session of the server verified (<see cref="DialplanStepReception.Receiving"/> or
/// <see cref="DialplanStepReception.NotReceiving"/>), so a reconnect does not blank what was known;
/// <see langword="null"/> when no earlier session verified one.
/// </param>
public sealed record DialplanStepReport(
    string ServerId,
    DialplanStepReception Reception,
    DateTimeOffset ChangedAt,
    DialplanStepReception? PreviousSessionReception);
