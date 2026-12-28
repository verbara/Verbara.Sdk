namespace Verbara.Sdk.Sessions.Manager;

/// <summary>
/// The manager's internal transition seams: a handler found its call, a decision captured its oracle, or an
/// attachment reached a subscription or publication boundary. Each point names its lock context below. Tests put
/// an operation at that exact boundary rather than depending on a timing sleep.
/// </summary>
internal enum HandlerStep
{
    /// <summary>The OnChannelStateChanged handler found its call, before taking that call's lock.</summary>
    StateChangeFound,

    /// <summary>The OnChannelHeld handler found its call, before taking that call's lock.</summary>
    HoldFound,

    /// <summary>The OnChannelUnheld handler found its call, before taking that call's lock.</summary>
    UnholdFound,

    /// <summary>The OnBridgeChannelEntered handler found its call, before taking that call's lock.</summary>
    BridgeEntryFound,

    /// <summary>The OnTransfer handler found its call, before taking that call's lock.</summary>
    TransferFound,

    /// <summary>The OnQueueCallerLeft handler found its call, before taking that call's lock.</summary>
    QueueLeftFound,

    /// <summary>The OnQueueCallerAbandonReported handler found its call, before taking that call's lock.</summary>
    QueueAbandonFound,

    /// <summary>The OnCallerQueueStatus handler found its call, before taking that call's lock.</summary>
    QueueStatusFound,

    /// <summary>The OnQueueCallerConnected handler found its call, before taking that call's lock.</summary>
    QueueConnectFound,

    /// <summary>The OnChannelDialBegin handler found its call, before taking that call's lock.</summary>
    DialBeginFound,

    /// <summary>The OnChannelDialEnd handler found its call, before taking that call's lock.</summary>
    DialEndFound,

    /// <summary>A departing channel's call was found by the channel id, before the call's lock is taken.</summary>
    RemovalFound,

    /// <summary>An arriving leg's would-be session is built, before the loop that joins or publishes it.</summary>
    ArrivalBuilt,

    /// <summary>An arriving leg found a call by its <c>linkedid</c>, before the join takes that call's lock.</summary>
    JoinFound,

    /// <summary>A queue join wrote the call's visit, under the call's lock and before the queued raise.</summary>
    QueueVisitWritten,

    /// <summary>
    /// An arriving leg's new call is published by session id, channel id and <c>linkedid</c>, under that call's lock and
    /// in the same hold as its start raise, before the read that decides between announcing and withdrawing it.
    /// </summary>
    ArrivalPublished,

    /// <summary>A release has drained the server's handlers and is about to take the first call's lock.</summary>
    ReleaseWalkStarted,

    /// <summary>A publish attempt wrote the new session by id and has not yet written it by <c>linkedid</c>.</summary>
    ArrivalHeldById,

    /// <summary>A member's completion found its call, before the call's lock is taken.</summary>
    AgentCompleteFound,

    /// <summary>
    /// A release, under a released call's lock, removed the call's bridge entries and then its session-id entry, before
    /// its remaining removals; the id is the call's session id.
    /// </summary>
    ReleaseForgotById,

    /// <summary>
    /// A reconstructed session's registration, under the session's lock, wrote it by session id and has not yet
    /// written its other entries; the id is the session's id and the server id the session's own.
    /// </summary>
    RegistrationHeldById,

    /// <summary>
    /// An agent's connect found its call by the <c>linkedid</c> it carried, before the call's lock is taken; the id is
    /// that <c>linkedid</c>.
    /// </summary>
    AgentConnectFound,

    /// <summary>
    /// A queue join found its call by the caller's channel id, before the call's lock is taken; the id is that channel
    /// id.
    /// </summary>
    QueueJoinFound,

    /// <summary>A registration join checked channel ownership, immediately before its atomic claim.</summary>
    RegistrationJoinReady,

    /// <summary>Registration passed early leg checks, before publishing linkedid or claiming legs; id is session id.</summary>
    RegistrationClaimsReady,

    /// <summary>Registration successfully claimed a leg, under its call lock; id is channel id.</summary>
    RegistrationLegClaimed,

    /// <summary>A decision captured its oracle under the call lock, before applying its generation.</summary>
    DecisionOracleCaptured,

    /// <summary>Under the bookkeeping lock: arrivals are subscribed, immediately before departures are subscribed.</summary>
    AttachmentArrivalSubscribed,

    /// <summary>Under the bookkeeping lock: one publication store is complete and the other has not yet run.</summary>
    AttachmentPublicationStarted,

    /// <summary>Successful attachment publication is complete, outside the bookkeeping lock and before iii.</summary>
    AttachmentReadyToDecide,

    /// <summary>On the admission worker, before walking any channel; no channel or call lock is held.</summary>
    AdmissionWalkStarted,
    /// <summary>Under the visited channel lock, before the admission's attachment gate/currentness check.</summary>
    AdmissionVisit,
    /// <summary>Under the channel lock, after observing no channel owner and before correlation/claim.</summary>
    AdmissionNoOwner,
    /// <summary>Under channel then target-call lock, immediately before the atomic channel claim.</summary>
    AdmissionClaimReady,
    /// <summary>Under channel then candidate-call lock, held by id but before channel/linkedid publication.</summary>
    AdmissionCandidateHeld,
    /// <summary>On the admission worker with its attachment gate entered, immediately before trigger (iv).</summary>
    AdmissionClosing,

    /// <summary>
    /// An arrival withdrawing its published call, under that call's lock, found the ended call its <c>linkedid</c>
    /// publish replaced still held and has not yet written it back; the id is the arriving channel id.
    /// </summary>
    WithdrawalRollingBack,

    /// <summary>
    /// An arrival withdrawing its published call, under that call's lock, wrote the replaced call back by
    /// <c>linkedid</c> and has not yet checked again that it is held; the id is the arriving channel id.
    /// </summary>
    WithdrawalRolledBack,

    /// <summary>
    /// An arrival withdrew its published call and finished its <c>linkedid</c> rollback, still under that call's lock;
    /// the id is the arriving channel id.
    /// </summary>
    WithdrawalFinished,

    /// <summary>
    /// A departing channel's removal handler marked the instance handled, before it reads either index; the id is the
    /// departing channel id.
    /// </summary>
    RemovalMarked,

    /// <summary>
    /// An arriving leg's join was refused because its removal already reached this engine, outside the call's lock and
    /// before the arrival decides that call for it; the id is the arriving channel id.
    /// </summary>
    ArrivalJoinDeparted,

    /// <summary>
    /// A publish attempt lost its <c>linkedid</c> claim and withdrew its channel-id and session-id entries, outside the
    /// new session's lock (released on return) and before the arrival looks again for its channel's owner; the id is
    /// the arriving channel id.
    /// </summary>
    ArrivalClaimLost,

    /// <summary>
    /// The caller left its bridge empty and its channel's next-step notice was just asked for, granted or refused, under
    /// the call's lock; the id is the caller's channel id.
    /// </summary>
    EmptyLeaveArmed,

    /// <summary>
    /// A host's read of the dialplan-step reading (<see cref="CallSessionManager.GetDialplanStepReception"/>) is about to
    /// take the reading's gate; the id is empty.
    /// </summary>
    ReceptionReadStarted,

    /// <summary>
    /// A dialplan step's AMI session was read as evidence that its server delivers them, before the reading's gate is
    /// taken; the id is empty.
    /// </summary>
    DialplanStepSessionRead,
}

public sealed partial class CallSessionManager
{
    /// <summary>
    /// A test seam: when set, called with the step, the server id the handler was attached under (for a release, the
    /// id being released) and the leg's channel id (for <see cref="HandlerStep.AgentCompleteFound"/> the caller's
    /// channel id, else the <c>linkedid</c> the completion carried; for <see cref="HandlerStep.ReleaseWalkStarted"/>
    /// the empty string; for <see cref="HandlerStep.ReleaseForgotById"/> the released call's session id; for
    /// <see cref="HandlerStep.RegistrationHeldById"/> the registered session's id, under its own server id; for
    /// <see cref="HandlerStep.AgentConnectFound"/> the <c>linkedid</c> the connect carried), on the
    /// thread running that step. Null in production: one null check per point, nothing else. What it throws
    /// propagates out of the handler as any exception there would.
    /// </summary>
    internal Action<HandlerStep, string, string>? StepHook { get; set; }

    private void Step(HandlerStep step, string serverId, string id) => StepHook?.Invoke(step, serverId, id);
}
