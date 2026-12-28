using Microsoft.Extensions.Logging;
using Verbara.Sdk.Live.Bridges;
using Verbara.Sdk.Live.Channels;
using Verbara.Sdk.Live.Server;

namespace Verbara.Sdk.Sessions.Manager;

public sealed partial class CallSessionManager
{
    /// <summary>
    /// Moves <paramref name="session"/> into <see cref="CallSessionState.LeftAlone"/> through the transition table and,
    /// when the table allowed it, records the instant and announces it with one <see cref="CallLeftAloneEvent"/>. A hold
    /// running at the entry keeps running. Returns whether the call entered the state. Called under the session's lock.
    /// <para>
    /// Every entry goes through here, and none is made once the hang-up of <paramref name="callerChannel"/>, the caller's
    /// own channel the entry was judged on, has begun (<c>ChannelManager.HasHangupBegun</c>): a caller that is hanging up
    /// does not carry on alone. That covers the leave of a queue visit that ended unanswered because its caller hung up
    /// while waiting, which app_queue reports after the caller's <c>HangupRequest</c>. One table read, no allocation.
    /// </para>
    /// </summary>
    private bool EnterLeftAlone(CallSession session, ServerSubscriptions attachment, string callerChannel)
    {
        if (attachment.Server.Channels.HasHangupBegun(callerChannel)
            || !session.TryTransition(CallSessionState.LeftAlone))
            return false;

        var at = _timeProvider.GetUtcNow();
        session.AwaitsStepAfterEmptyLeave = false;
        session.QueueVisitEndedUnanswered = false;
        session.AwaitingAnswerAfterUnansweredVisit = false;
        session.TransferringAfterUnansweredVisit = false;
        session.LeftAloneAt = at;
        Publish(new CallLeftAloneEvent(session.SessionId, session.ServerId, at), attachment);
        _ = PersistAsync(session);
        return true;
    }

    /// <summary>
    /// A channel left a bridge (<c>BridgeLeave</c>), after the bridge manager removed it: when it is the caller's own
    /// channel of a connected or held call and the bridge it left is now empty, the call is marked to wait for that
    /// channel's next own report. Its next dialplan step leaves the call alone (<see cref="OnDialplanStep"/>); a hang-up,
    /// the start of its hang-up (<see cref="OnHangupBegun"/>), a dial, a bridge entry or a queue join clears the mark.
    /// The mark is read at the next report, never from a step seen before the leave: in a blind transfer the caller's
    /// step at the target comes before its leave. A marked call asks Live for that channel's next step, the only one of
    /// its steps the engine is handed; Live refuses a channel whose hang-up has already begun, and the call is then not
    /// marked, whichever of the leave and that report reached the engine first.
    /// </summary>
    private void OnBridgeChannelLeft(AsteriskBridge bridge, string uniqueId, ServerIndex index, ServerSubscriptions attachment)
    {
        if (!index.ByChannelId.TryGetValue(uniqueId, out var session)) return;

        lock (session.SyncRoot)
        {
            if (!IsHeld(session) || HasEnded(session) || session.EndingDelivered)
                return;

            if (session.State is CallSessionState.Connected or CallSessionState.OnHold
                && session.IsCaller(uniqueId)
                && bridge.NumChannels == 0)
            {
                // Marked before it is armed: the notice handlers read the mark before they wait for this lock, and a
                // notice can be raised on another thread the moment the arm is set.
                session.AwaitsStepAfterEmptyLeave = true;
                var armed = attachment.Server.Channels.ArmDialplanStepNotice(uniqueId);
                Step(HandlerStep.EmptyLeaveArmed, session.ServerId, uniqueId);
                if (!armed)
                    session.AwaitsStepAfterEmptyLeave = false;
            }
            else
            {
                ClearStepMark(session, attachment);
            }
        }
    }

    /// <summary>
    /// Clears the mark of <see cref="OnBridgeChannelLeft"/>, when it is set, and withdraws the ask it made of Live for the
    /// caller's next step (<c>ChannelManager.DisarmDialplanStepNotice</c>), so that step queues no notice once nothing
    /// waits for it. Every clearing by another report of the call goes through here: a dial, a bridge entry, a queue join
    /// and a later leave. A call that is not marked costs one read. Called under the session's lock.
    /// </summary>
    private static void ClearStepMark(CallSession session, ServerSubscriptions attachment)
    {
        if (!session.AwaitsStepAfterEmptyLeave)
            return;
        session.AwaitsStepAfterEmptyLeave = false;
        // The arm was made for the channel IsCaller named at the leave; nothing that names another caller runs between
        // the leave and this clearing (a queue join clears before it opens its visit).
        if ((session.QueueVisitCallerUniqueId ?? session.FirstParticipantUniqueId) is { } caller)
            attachment.Server.Channels.DisarmDialplanStepNotice(caller);
    }

    /// <summary>
    /// The hang-up of a channel the engine armed began before its next dialplan step
    /// (<c>ChannelManager.HangupBegunNoticed</c>): a requested hang-up or its hang-up handler running. A step that belongs
    /// to the channel's hang-up is not its dialplan going on, so the call's mark is cleared and the call stays as it is.
    /// Live raises this only for a channel still armed, which <see cref="OnBridgeChannelLeft"/> arms only for a marked
    /// call's caller: a call already left alone has spent the arm, and stays left alone.
    /// </summary>
    private static void OnHangupBegun(AsteriskChannel channel, ServerIndex index)
    {
        if (!index.ByChannelId.TryGetValue(channel.UniqueId, out var session) || !session.AwaitsStepAfterEmptyLeave)
            return;

        lock (session.SyncRoot)
            session.AwaitsStepAfterEmptyLeave = false;
    }

    /// <summary>
    /// A dialplan step of a channel Live holds (<c>Newexten</c>) that the engine asked for
    /// (<c>ChannelManager.DialplanStepNoticed</c>): the first one after an arm, and a marked caller's next one. It first
    /// counts as evidence that the server's AMI session receives dialplan steps. Then, when the channel is the caller's own of a call marked by an empty bridge leave
    /// (<see cref="OnBridgeChannelLeft"/>), the call still connected or on hold, the call is left alone; a step into the
    /// hang-up extension <c>h</c> is the hang-up's, not the dialplan carrying on, and only clears the mark. A step after
    /// the start of the channel's hang-up never reaches here marked: <see cref="OnHangupBegun"/> cleared the mark first.
    /// </summary>
    private void OnDialplanStep(AsteriskChannel channel, string serverId, ServerIndex index, ServerSubscriptions attachment)
    {
        NoteDialplanStep(serverId, index, attachment);

        if (!index.ByChannelId.TryGetValue(channel.UniqueId, out var session) || !session.AwaitsStepAfterEmptyLeave)
            return;

        lock (session.SyncRoot)
        {
            if (!session.AwaitsStepAfterEmptyLeave)
                return;
            session.AwaitsStepAfterEmptyLeave = false;
            if (!IsHeld(session) || HasEnded(session) || session.EndingDelivered
                || session.State is not (CallSessionState.Connected or CallSessionState.OnHold)
                || !session.IsCaller(channel.UniqueId)
                || string.Equals(channel.Extension, "h", StringComparison.Ordinal))
                return;

            EnterLeftAlone(session, attachment, channel.UniqueId);
        }
    }

    // --- The visible limit: does this server's AMI session deliver dialplan steps? ---

    /// <summary>
    /// The per-server reading of whether dialplan steps arrive, kept on the server's index so it outlives an attachment.
    /// Every write is under <see cref="Gate"/>; <see cref="ReceivingConnection"/> and <see cref="ReceivingSession"/> are
    /// also read without it by the step handler's fast path, which takes the gate whenever they do not match.
    /// </summary>
    private sealed class DialplanStepState
    {
        public readonly Lock Gate = new();
        public bool Keyed;
        public Guid Connection;
        public long Session;
        public DialplanStepReception Value;
        public DateTimeOffset ChangedAt;
        public DialplanStepReception? Previous;
        /// <summary>The last verified value logged: a warning for not receiving, an information line for receiving.</summary>
        public DialplanStepReception? Announced;
        public Guid ReceivingConnection;
        public long ReceivingSession = -1;
    }

    /// <summary>
    /// The visible limit of the left-alone rule for <paramref name="serverId"/>: whether dialplan steps reach the engine on
    /// the server's current AMI session (<see cref="DialplanStepReception"/>), when that value last changed, and the
    /// last value an earlier AMI session verified. <see langword="null"/> for a server this manager was never attached to.
    /// </summary>
    /// <remarks>
    /// Judged from passive evidence only: a login sets not yet observed, the session's first dialplan step sets
    /// receiving, and a caller that arrived ringing on the session (not originated, not a <c>Local</c> channel) entering a
    /// bridge before any step sets not receiving, which logs one warning naming the server; an AMI session shaped by an
    /// <c>Events</c> or <c>Filter</c> action is judged the same way. A later verdict that confirms it, after a reconnect,
    /// logs nothing more; a return to receiving logs one information line. Known limits: a server that carries only
    /// originated calls never shows the evidence and stays not yet observed, and so does every server whose connection
    /// names no AMI session (a connection other than the SDK's <c>AmiConnection</c>, a wrapper of it included): its
    /// sessions cannot be told apart, so neither a step nor a bridge entry is taken as evidence.
    /// </remarks>
    public DialplanStepReceptionInfo? GetDialplanStepReception(string serverId)
    {
        if (!_serverIndexes.TryGetValue(serverId, out var index) || index.Reception is not { } state)
            return null;

        // With no server attached the last reading stands: no session has replaced the one it is for.
        var attached = _serverSubs.TryGetValue(serverId, out var attachment);
        var mark = attachment?.Server.ReadSessionLossMark();
        lock (state.Gate)
        {
            if (attached && RollLocked(state, mark) && mark is not null)
                attachment!.Server.Channels.ArmDialplanStepNotice();
            return new DialplanStepReceptionInfo
            {
                ServerId = serverId,
                Reception = state.Value,
                ChangedAt = state.ChangedAt,
                PreviousSessionReception = state.Previous,
            };
        }
    }

    /// <summary>Starts the server's reading at its first attach, as not yet observed.</summary>
    private void StartDialplanStepReading(ServerIndex index)
    {
        if (index.Reception is not null)
            return;
        var state = new DialplanStepState { ChangedAt = _timeProvider.GetUtcNow() };
        Interlocked.CompareExchange(ref index.Reception, state, null);
    }

    /// <summary>
    /// Moves the reading of a server id to the server attached under it, as the attachment is installed: another
    /// connection's value is the previous one from here, also when the new one names no AMI session. The attach itself
    /// asked Live for the next step. Called under the attach lock.
    /// </summary>
    private void RollDialplanStepReadingAtAttach(ServerIndex index, VerbaraServer server)
    {
        if (index.Reception is not { } state)
            return;
        var mark = server.ReadSessionLossMark();
        lock (state.Gate)
            RollLocked(state, mark);
    }

    /// <summary>
    /// Moves the reading to the AMI session <paramref name="mark"/> names when it is not the one the reading is for: that
    /// session's value becomes not yet observed, and a value the earlier one verified is kept as the previous one. A
    /// connection that names no AMI session (<see langword="null"/>) is one session of its own, which never verifies a
    /// value. Returns whether the reading moved; a caller that moved it to a named session asks Live for the next step
    /// (<c>ChannelManager.ArmDialplanStepNotice()</c>), that session's evidence. Called under the state's gate.
    /// </summary>
    private bool RollLocked(DialplanStepState state, SessionLossMark? mark)
    {
        var connection = mark?.ConnectionId ?? Guid.Empty;
        var amiSession = mark?.Session ?? 0;
        if (state.Keyed && state.Connection == connection && state.Session == amiSession)
            return false;

        var first = !state.Keyed;
        state.Keyed = true;
        state.Connection = connection;
        state.Session = amiSession;
        // The step handler's fast path is for the session the reading is on: one the reading comes back to starts over.
        Volatile.Write(ref state.ReceivingSession, -1);
        if (state.Value != DialplanStepReception.NotYetObserved)
            state.Previous = state.Value;
        if (!first || state.Value != DialplanStepReception.NotYetObserved)
        {
            state.Value = DialplanStepReception.NotYetObserved;
            state.ChangedAt = _timeProvider.GetUtcNow();
        }

        return true;
    }

    /// <summary>
    /// A login's reload completed (or the first attach's): the reading moves to the AMI session it happened on, so a host
    /// reads not yet observed from there until the session's evidence arrives.
    /// </summary>
    private void RollDialplanStepReading(ServerIndex index, ServerSubscriptions attachment)
    {
        if (index.Reception is not { } state || attachment.Server.ReadSessionLossMark() is not { } mark)
            return;
        lock (state.Gate)
        {
            // Until a step of this session is read, the next one is asked for, whether or not the reading moved here.
            RollLocked(state, mark);
            if (state.Value != DialplanStepReception.Receiving)
                attachment.Server.Channels.ArmDialplanStepNotice();
        }
    }

    /// <summary>
    /// A dialplan step arrived: the server's current AMI session receives them. The fast path is two reads; the first step
    /// of a session takes the gate, sets receiving and, after a verified not receiving, logs one information line. A
    /// connection that names no AMI session gives no evidence: a login there could not reset the value.
    /// </summary>
    private void NoteDialplanStep(string serverId, ServerIndex index, ServerSubscriptions attachment)
    {
        if (index.Reception is not { } state)
            return;
        if (attachment.Server.ReadSessionLossMark() is not { } mark)
            return;
        if (Volatile.Read(ref state.ReceivingSession) == mark.Session && state.ReceivingConnection == mark.ConnectionId)
            return;

        lock (state.Gate)
        {
            RollLocked(state, mark);
            state.ReceivingConnection = mark.ConnectionId;
            Volatile.Write(ref state.ReceivingSession, mark.Session);
            if (state.Value == DialplanStepReception.Receiving)
                return;
            state.Value = DialplanStepReception.Receiving;
            state.ChangedAt = _timeProvider.GetUtcNow();
            if (state.Announced == DialplanStepReception.NotReceiving)
                LogDialplanStepsArrive(serverId);
            state.Announced = DialplanStepReception.Receiving;
        }
    }

    /// <summary>
    /// The caller's own channel <paramref name="uniqueId"/> of <paramref name="session"/> entered a bridge: when it arrived
    /// ringing on the AMI session now delivering (as the open recorded it, <see cref="CallSession.ArrivalMark"/>), is not a
    /// <c>Local</c> channel and was not originated, and no dialplan step has arrived on that session, the session does
    /// not receive dialplan steps. The first such verdict after a value that was not one logs one warning. Called under
    /// the session's lock.
    /// </summary>
    private void NoteArrivedCallerBridged(CallSession session, string uniqueId, ServerIndex index,
        ServerSubscriptions attachment)
    {
        if (index.Reception is not { } state
            || session.ArrivalMark is not { } arrived
            || !string.Equals(uniqueId, session.LinkedId, StringComparison.Ordinal)
            || !string.Equals(session.FirstParticipantUniqueId, uniqueId, StringComparison.Ordinal)
            || attachment.Server.ReadSessionLossMark() is not { } mark
            || mark.ConnectionId != arrived.ConnectionId || mark.Session != arrived.Session
            || (Volatile.Read(ref state.ReceivingSession) == mark.Session && state.ReceivingConnection == mark.ConnectionId))
            return;
        if (attachment.Server.Channels.GetByUniqueId(uniqueId) is { } channel
            && channel.Name.StartsWith("Local/", StringComparison.OrdinalIgnoreCase))
            return;

        lock (state.Gate)
        {
            if (RollLocked(state, mark))
                attachment.Server.Channels.ArmDialplanStepNotice();
            if (state.Value != DialplanStepReception.NotYetObserved)
                return;
            state.Value = DialplanStepReception.NotReceiving;
            state.ChangedAt = _timeProvider.GetUtcNow();
            if (state.Announced != DialplanStepReception.NotReceiving)
                LogDialplanStepsMissing(session.ServerId);
            state.Announced = DialplanStepReception.NotReceiving;
        }
    }

    [LoggerMessage(EventId = 22, EventName = "DialplanStepsMissing", Level = LogLevel.Warning,
        Message = "No dialplan steps arrive from server {ServerId}: a caller entered a bridge with no Newexten before it. "
            + "Its AMI user may lack the 'dialplan' read class, or an event filter removes Newexten. Until steps arrive, a "
            + "connected call whose caller carries on alone in the dialplan stays Connected instead of LeftAlone")]
    private partial void LogDialplanStepsMissing(string serverId);

    [LoggerMessage(EventId = 23, EventName = "DialplanStepsArrive", Level = LogLevel.Information,
        Message = "Dialplan steps arrive from server {ServerId} again; a connected call whose caller carries on alone in "
            + "the dialplan is now LeftAlone")]
    private partial void LogDialplanStepsArrive(string serverId);
}
