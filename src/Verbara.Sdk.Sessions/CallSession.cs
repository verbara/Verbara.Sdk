using System.Collections.Concurrent;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions.Exceptions;

namespace Verbara.Sdk.Sessions;

public sealed class CallSession
{
    private readonly List<SessionParticipant> _participants = [];
    private readonly List<CallSessionEvent> _events = new(2);
    private ConcurrentDictionary<string, string>? _metadata;
    internal DateTimeOffset? _holdStartedAt;
    internal TimeSpan _accumulatedHoldTime;

    public CallSession(string sessionId, string linkedId, string serverId, CallDirection direction)
    {
        SessionId = sessionId;
        LinkedId = linkedId;
        ServerId = serverId;
        Direction = direction;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    // Identity
    public string SessionId { get; }
    public string LinkedId { get; }
    public string ServerId { get; }

    // State
    public CallSessionState State { get; internal set; } = CallSessionState.Created;
    public CallDirection Direction { get; }

    // Participants
    public IReadOnlyList<SessionParticipant> Participants => _participants;
    internal List<SessionParticipant> ParticipantStorage => _participants;

    // Convenience — originating party info
    /// <summary>Caller ID number of the originating party.</summary>
    public string? CallerIdNum => Participants.Count > 0 ? Participants[0].CallerIdNum : null;

    /// <summary>Caller ID name of the originating party.</summary>
    public string? CallerIdName => Participants.Count > 0 ? Participants[0].CallerIdName : null;

    // Dialplan context
    /// <summary>Dialplan context where the call arrived.</summary>
    public string? Context { get; internal set; }

    /// <summary>Dialplan extension dialed.</summary>
    public string? Extension { get; internal set; }

    // Call context
    public string? QueueName { get; set; }

    /// <summary>
    /// The agent the SDK knows by name that took the call, as its connect names it. Set only by the connect of
    /// an agent the server knows by name; app_queue's own connect report names no agent, so a call taken by a
    /// queue member that is not such an agent leaves it <c>null</c>.
    /// </summary>
    public string? AgentId { get; set; }

    /// <summary>
    /// The interface of the queue member that took the call, exactly as app_queue reports it in its connect
    /// report (<c>AgentConnect</c>'s <c>Interface</c>): <c>PJSIP/agent1</c> for an endpoint member. For a member
    /// that is a <c>Local</c> channel it is the <c>Local</c> interface (<c>Local/agent1@from-queue/n</c>), not
    /// the device it dials. It is set on the first connection and kept when a later queue visit of the call is
    /// taken by another member; the connect of an agent known by name writes that agent's interface on each
    /// visit it takes. It is <c>null</c> when no member took the call, or when the AMI user lacks the
    /// <c>agent</c> read class, without which Asterisk sends none of app_queue's events.
    /// </summary>
    public string? AgentInterface { get; set; }
    public string? BridgeId { get; set; }

    /// <summary>Tenant identifier. The SDK does not assign it; the host sets it.</summary>
    public string? TenantId { get; set; }
    public HangupCause? HangupCause { get; set; }

    // Timestamps
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DialingAt { get; set; }
    /// <summary>
    /// When the SDK first observed the call ringing. It is set when the call enters
    /// <see cref="CallSessionState.Ringing"/>, or when a leg rings while the call is still
    /// <see cref="CallSessionState.Created"/> (an originated call rings before any dial names it); in
    /// that case the ring is recorded and the state does not change. Only the first ring is kept, and
    /// it is never back-dated, so it can be earlier than <see cref="DialingAt"/>. It is <c>null</c> when
    /// no ring was observed, including for a call opened from a reload whose ring the SDK never observed.
    /// </summary>
    public DateTimeOffset? RingingAt { get; set; }
    public DateTimeOffset? QueuedAt { get; set; }

    /// <summary>
    /// When the SDK observed the call connected. For a call answered while still in its initial state
    /// (an IVR, an originate answered with no dial onward) and ended there, it is applied at the ending,
    /// from the observed answer. It is <c>null</c> while such a call is live, and <c>null</c> for a call
    /// opened from a reload whose answer the SDK never observed.
    /// </summary>
    public DateTimeOffset? ConnectedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    // Computed
    public TimeSpan Duration => (CompletedAt ?? DateTimeOffset.UtcNow) - CreatedAt;
    public TimeSpan? WaitTime => ConnectedAt.HasValue ? ConnectedAt.Value - CreatedAt : null;
    public TimeSpan? TalkTime => CompletedAt.HasValue && ConnectedAt.HasValue
        ? (CompletedAt.Value - ConnectedAt.Value) - HoldTime
        : null;
    public TimeSpan HoldTime => _accumulatedHoldTime +
        (_holdStartedAt.HasValue ? DateTimeOffset.UtcNow - _holdStartedAt.Value : TimeSpan.Zero);

    // Metadata
    private ConcurrentDictionary<string, string> MetadataStorage =>
        LazyInitializer.EnsureInitialized(ref _metadata, static () => new ConcurrentDictionary<string, string>());

    public IReadOnlyDictionary<string, string> Metadata => MetadataStorage;

    // Audit trail
    public IReadOnlyList<CallSessionEvent> Events => _events;

    // Thread safety
    internal readonly Lock SyncRoot = new();
    private const byte UnverifiedFlag = 1;
    private const byte FirstDepartureRecordedFlag = 2;
    private const byte HasLastDepartureFlag = 4;
    private const byte ReloadDepartureFlag = 8;
    private const byte HasDepartureCauseFlag = 16;
    private const byte DepartureProvenanceFlags = HasLastDepartureFlag | ReloadDepartureFlag | HasDepartureCauseFlag;
    private byte _endingFlags;
    /// <summary>The delivering or joined attachment's generation; internal and never persisted.</summary>
    internal long AttachmentGeneration { get; set; }
    private int _lastDepartureCause;
    private long _firstParticipantMark;
    private EndingOverflow? _endingOverflow;

    // All state is per call and read/written under SyncRoot. The first key is already stored in
    // the append-only participant list; additional keys or historical first-key marks use lazy overflow.
    private sealed class EndingOverflow
    {
        internal Dictionary<string, long>? ParticipantMarks;
        internal HashSet<(string Id, long Mark)>? RecordedDepartures;
    }

    internal bool Unverified
    {
        get => (_endingFlags & UnverifiedFlag) != 0;
        set => _endingFlags = value ? (byte)(_endingFlags | UnverifiedFlag) : (byte)(_endingFlags & ~UnverifiedFlag);
    }

    private bool IsFirstParticipant(string id) => _participants.Count != 0
        && string.Equals(_participants[0].UniqueId, id, StringComparison.Ordinal);

    private HashSet<(string Id, long Mark)> OverflowDepartures =>
        (_endingOverflow ??= new()).RecordedDepartures ??= [];

    private void PreserveRecordedFirstMark(long replacement)
    {
        if ((_endingFlags & FirstDepartureRecordedFlag) == 0 || replacement == _firstParticipantMark) return;
        // Re-admission of a first participant must not erase its earlier recorded incarnation.
        OverflowDepartures.Add((_participants[0].UniqueId, _firstParticipantMark));
        _endingFlags &= unchecked((byte)~FirstDepartureRecordedFlag);
    }

    internal void SetParticipantMark(string id, long mark)
    {
        if (_participants.Count == 0 || IsFirstParticipant(id))
        {
            PreserveRecordedFirstMark(mark);
            _firstParticipantMark = mark;
        }
        else
            ((_endingOverflow ??= new()).ParticipantMarks ??= new(StringComparer.Ordinal))[id] = mark;
    }

    internal long GetParticipantMark(string id) => IsFirstParticipant(id)
        ? _firstParticipantMark : _endingOverflow?.ParticipantMarks?.GetValueOrDefault(id) ?? 0;

    internal void ClearParticipantMarks()
    {
        PreserveRecordedFirstMark(0);
        _firstParticipantMark = 0;
        if (_endingOverflow is not null) _endingOverflow.ParticipantMarks = null;
    }

    internal bool RecordDeparture(string id, long mark)
    {
        if (IsFirstParticipant(id) && mark == _firstParticipantMark)
        {
            if ((_endingFlags & FirstDepartureRecordedFlag) != 0
                || _endingOverflow?.RecordedDepartures?.Contains((id, mark)) == true) return false;
            _endingFlags |= FirstDepartureRecordedFlag;
            return true;
        }
        return OverflowDepartures.Add((id, mark));
    }

    internal bool HasRecordedDeparture(string id, long mark) =>
        (IsFirstParticipant(id) && mark == _firstParticipantMark && (_endingFlags & FirstDepartureRecordedFlag) != 0)
        || _endingOverflow?.RecordedDepartures?.Contains((id, mark)) == true;

    internal void ClearRecordedDepartures()
    {
        _endingFlags &= unchecked((byte)~FirstDepartureRecordedFlag);
        if (_endingOverflow is not null) _endingOverflow.RecordedDepartures = null;
    }

    internal (bool Reload, HangupCause? Cause)? LastDeparture
    {
        get => (_endingFlags & HasLastDepartureFlag) == 0 ? null
            : ((_endingFlags & ReloadDepartureFlag) != 0,
                (_endingFlags & HasDepartureCauseFlag) != 0 ? (HangupCause?)_lastDepartureCause : null);
        set
        {
            _endingFlags &= unchecked((byte)~DepartureProvenanceFlags);
            _lastDepartureCause = 0;
            if (value is not { } departure) return;
            _endingFlags |= HasLastDepartureFlag;
            if (departure.Reload) _endingFlags |= ReloadDepartureFlag;
            if (departure.Cause is { } cause)
            {
                _endingFlags |= HasDepartureCauseFlag;
                _lastDepartureCause = (int)cause;
            }
        }
    }



    /// <summary>
    /// Whether this call's ending has been delivered: its <c>CallEndedEvent</c>, its completion
    /// measurements and span, and its release-queue entry. The manager sets it the first time every
    /// participant is found to have left, under <see cref="SyncRoot"/>, and nothing clears it.
    /// <para>
    /// It records delivery, not state, and both halves of that are load-bearing. It is kept on the
    /// session rather than in a manager-side set, so it outlives the session's release: a leg that
    /// joined the call after it ended still points at this object, and its later departure must not
    /// deliver the ending again. And it is never derived from <see cref="State"/>: the state says how
    /// the call stands, not whether its ending reached anyone. A call's ending is delivered at most once,
    /// because a second delivery is what once left an unusable entry at the head of the release queue.
    /// </para>
    /// </summary>
    internal bool EndingDelivered { get; private set; }

    /// <summary>
    /// Marks the ending delivered. Returns <c>true</c> only the first time, which is the one call that
    /// delivers it; every later call returns <c>false</c> and changes nothing. Called under
    /// <see cref="SyncRoot"/>.
    /// </summary>
    internal bool TryMarkEndingDelivered()
    {
        if (EndingDelivered)
            return false;

        EndingDelivered = true;
        return true;
    }

    /// <summary>
    /// Whether the current queue visit has been announced: its <c>CallConnectedEvent</c> published. The
    /// manager consults it only for a session whose <see cref="QueueName"/> is set, sets it when it
    /// announces the visit, and clears it at each visit it opens, so a queued call is announced once per
    /// visit whichever of app_queue's connect or a known agent's connect reaches it first. Written only
    /// under <see cref="SyncRoot"/>; not persisted.
    /// </summary>
    internal bool QueueVisitAnnounced { get; set; }

    /// <summary>
    /// When the current queue visit started, by Asterisk's account, on the manager's clock: the instant
    /// the manager handled the call's live join; or, for a visit opened from a queue snapshot (the load at
    /// start or a reconnect reload), that instant minus the wait the snapshot reports for the caller, in
    /// whole seconds, and the instant itself when it reports none. Reset at each visit the manager opens,
    /// and carried by that visit's <c>CallQueuedEvent</c>. The queue wait-time histogram records the
    /// visit's wait from it. It can be earlier than <see cref="CreatedAt"/> and <see cref="QueuedAt"/>,
    /// which say when this SDK learned of the call. <c>null</c> when the manager never saw the visit open,
    /// as for a session restored from a snapshot. Written only under <see cref="SyncRoot"/>; not persisted.
    /// </summary>
    internal DateTimeOffset? QueueVisitStartedAt { get; set; }

    /// <summary>
    /// Whether Asterisk has reported the caller leaving the current visit's queue (a
    /// <c>QueueCallerLeave</c> for <see cref="QueueName"/>) since the manager opened the visit. app_queue
    /// closes every visit with that leave, so a later report of the caller waiting in the same queue is a
    /// re-join, never the visit the manager holds. The manager reads it only to tell those apart when a
    /// reload's queue snapshot reports the caller, sets it at the leave, and clears it at each visit it
    /// opens. Written only under <see cref="SyncRoot"/>; not persisted.
    /// </summary>
    internal bool QueueVisitLeft { get; set; }

    /// <summary>
    /// Whether app_queue reported the current visit abandoned (a <c>QueueCallerAbandon</c> for <see cref="QueueName"/>)
    /// since the manager opened it. app_queue sends that report, just before the leave, for every visit it counts
    /// abandoned, and none for a caller that leaves by key. Set at the report, cleared at each visit the manager opens.
    /// Written only under <see cref="SyncRoot"/>; not persisted.
    /// </summary>
    internal bool QueueVisitAbandonReported { get; set; }

    /// <summary>
    /// The server's event-loss epoch when the current visit opened (of its join, or of the snapshot that opened it). A
    /// leave whose epoch differs may have lost the abandon report between the two, so it is not taken for a key exit.
    /// Set at each visit the manager opens; <c>null</c> until then. Written only under <see cref="SyncRoot"/>; not
    /// persisted.
    /// </summary>
    internal EventLossEpoch? QueueVisitLossEpoch { get; set; }

    /// <summary>
    /// The order, among the queue manager's joins, of the join that opened the current visit: a queue snapshot asked
    /// for before it cannot list it. Set at each visit the manager opens. Written only under <see cref="SyncRoot"/>;
    /// not persisted.
    /// </summary>
    internal long QueueVisitJoinOrdinal { get; set; }

    /// <summary>
    /// The Uniqueid of the caller channel whose join opened the current visit, and that channel's name, which is how a
    /// queue snapshot lists the caller. Set at each visit the manager opens. Written only under
    /// <see cref="SyncRoot"/>; not persisted.
    /// </summary>
    internal string? QueueVisitCallerUniqueId { get; set; }

    /// <inheritdoc cref="QueueVisitCallerUniqueId"/>
    internal string? QueueVisitCallerChannel { get; set; }

    /// <summary>
    /// The legs of this call that an agent or a queue member took and that the manager still counts as connected
    /// for that agent's or member's wrap-up, or <see langword="null"/> when there are none. A leg leaves the list
    /// when its end is handled: the member's <c>AgentComplete</c>, or the call's ending. Read and written only under
    /// <see cref="SyncRoot"/>; not persisted.
    /// </summary>
    internal List<Manager.WrapUpLeg>? ConnectedAgentLegs { get; set; }

    // State transitions (internal — only CallSessionManager drives transitions)
    internal bool TryTransition(CallSessionState newState)
    {
        if (!CallSessionStateTransitions.IsValid(State, newState))
            return false;

        State = newState;
        UpdateTimestamp(newState);
        return true;
    }

    internal void Transition(CallSessionState newState)
    {
        if (!TryTransition(newState))
            throw new InvalidSessionStateTransitionException(State, newState);
    }

    /// <summary>
    /// Open a brand-new session in the state Asterisk reported the channel it was opened from to be
    /// in, instead of in <see cref="CallSessionState.Created"/>.
    /// <para>
    /// This is not a transition and deliberately does not go through <see cref="TryTransition"/>.
    /// <see cref="CallSessionStateTransitions"/> lets <see cref="CallSessionState.Created"/> reach
    /// only <c>Dialing</c>, <c>Queued</c> and <c>Failed</c>, so a transition to <c>Connected</c> or
    /// <c>Ringing</c> returns <c>false</c> and silently does nothing — the state has to be chosen
    /// when the session is constructed, which is the only moment this method is legal at. A call a
    /// state reload reports as live must not be described as newly created.
    /// </para>
    /// <para>
    /// It also deliberately does not run <see cref="UpdateTimestamp"/>, and that is the point rather
    /// than an omission. <see cref="ConnectedAt"/> and <see cref="RingingAt"/> are records of
    /// something the SDK <em>observed</em>; a reload reports only that the channel is up <em>now</em>
    /// and never says when it answered. Stamping them here would invent a history, the same way
    /// reading <c>HangupCause.NotDefined</c> off a reload-driven removal would invent a cause. They
    /// stay <c>null</c>, so <see cref="WaitTime"/> and <see cref="TalkTime"/> stay <c>null</c> too
    /// and a consumer reads "unknown" rather than a time that was never seen. <see cref="Duration"/>
    /// still runs from <see cref="CreatedAt"/>, which for such a session is when the SDK learned of
    /// the call and not when the call began; the session's <c>origin</c> metadata is what says so.
    /// </para>
    /// </summary>
    internal void OpenInReportedState(CallSessionState state)
    {
        if (State != CallSessionState.Created)
            return;

        State = state;
    }

    /// <summary>
    /// Records a ring observed while the session is still in its initial state
    /// (<see cref="CallSessionState.Created"/>), where the transition table does not let a ring move it.
    /// It records and never transitions: it stamps <see cref="RingingAt"/> and returns <c>true</c> only for
    /// a session that is <see cref="CallSessionState.Created"/> with no ring recorded yet; otherwise it
    /// changes nothing and returns <c>false</c>. Called under <see cref="SyncRoot"/>.
    /// </summary>
    internal bool TryRecordRingInInitialState(DateTimeOffset ringingAt)
    {
        if (State != CallSessionState.Created || RingingAt is not null)
            return false;

        RingingAt = ringingAt;
        return true;
    }

    /// <summary>
    /// When a leg of this call was observed answering while the session was still in its initial state
    /// (<see cref="CallSessionState.Created"/>): the dialplan answered it, and no dial or queue had reached
    /// it yet. Only the first such answer is kept. It is a record, not a state: nothing is published,
    /// counted or saved when it is taken, and it is not persisted. It is read only at the call's ending
    /// (<see cref="TryCompleteAnsweredInInitialState"/>). Written only under <see cref="SyncRoot"/>.
    /// </summary>
    internal DateTimeOffset? AnsweredInInitialStateAt { get; private set; }

    /// <summary>
    /// Records that a leg answered while the session was in its initial state. Keeps the first answer and
    /// does nothing for a session in any other state. Called under <see cref="SyncRoot"/>.
    /// </summary>
    internal void RecordAnswerInInitialState(DateTimeOffset answeredAt)
    {
        if (State != CallSessionState.Created)
            return;

        AnsweredInInitialStateAt ??= answeredAt;
    }

    /// <summary>
    /// Ends, as <see cref="CallSessionState.Completed"/>, a call that was answered while still in its
    /// initial state and is over without anything having moved it out of that state. Returns <c>true</c>
    /// if it did; otherwise it changes nothing and returns <c>false</c>.
    /// <para>
    /// This is not a transition and deliberately does not go through <see cref="TryTransition"/>.
    /// <see cref="CallSessionStateTransitions"/> lets <see cref="CallSessionState.Created"/> end only as
    /// <c>Failed</c>, because a call that never left its initial state is, by the table, a call that never
    /// connected. A call whose answer the SDK observed did take place: the dialplan answered it and it was
    /// over before any dial or queue reached it. Adding <c>Created → Completed</c> or
    /// <c>Created → Connected</c> to the table would move every other call that starts by being answered
    /// and is queued or dialed afterwards, so the outcome is decided here, at the ending, instead.
    /// </para>
    /// <para>
    /// It guards its own state rather than trusting its caller: it acts only on a session that is still
    /// <see cref="CallSessionState.Created"/> and holds an observed answer. A session that is already
    /// terminal — ended by another route before the last leg left — keeps its ending. When it acts,
    /// <see cref="ConnectedAt"/> takes the observed answer unless it already holds a time, and
    /// <see cref="CompletedAt"/> takes the current time unless it already holds one. Called under
    /// <see cref="SyncRoot"/>.
    /// </para>
    /// </summary>
    internal bool TryCompleteAnsweredInInitialState()
    {
        if (State != CallSessionState.Created || AnsweredInInitialStateAt is not { } answeredAt)
            return false;

        ConnectedAt ??= answeredAt;
        State = CallSessionState.Completed;
        CompletedAt ??= DateTimeOffset.UtcNow;
        return true;
    }

    /// <summary>
    /// Ends a session read back from a store whose holder stopped keeping it alive, from what the record itself says,
    /// with the rule a completed state reload applies: a call that was <see cref="CallSessionState.Connected"/>,
    /// <see cref="CallSessionState.OnHold"/> or <see cref="CallSessionState.Conference"/> ends
    /// <see cref="CallSessionState.Completed"/>; any other live state, or one the table does not let complete, ends
    /// <see cref="CallSessionState.Failed"/>. <see cref="HangupCause"/> is left as it is: no ending was observed. The
    /// metadata <c>cause</c> becomes <c>expired</c>. Returns <see langword="false"/> and changes nothing for a session
    /// that has already ended.
    /// </summary>
    internal bool TryEndUntracked()
    {
        if (State is CallSessionState.Completed or CallSessionState.Failed or CallSessionState.TimedOut)
            return false;

        var target = State is CallSessionState.Connected or CallSessionState.OnHold or CallSessionState.Conference
            ? CallSessionState.Completed
            : CallSessionState.Failed;
        if (!TryTransition(target))
            TryTransition(CallSessionState.Failed);

        SetMetadata(Manager.CallSessionManager.EndingProvenanceKey, Manager.CallSessionManager.EndingProvenanceExpired);
        return true;
    }

    // Hold time tracking
    internal void StartHold() => _holdStartedAt = DateTimeOffset.UtcNow;

    internal void EndHold()
    {
        if (_holdStartedAt.HasValue)
        {
            _accumulatedHoldTime += DateTimeOffset.UtcNow - _holdStartedAt.Value;
            _holdStartedAt = null;
        }
    }

    // Mutators
    internal void AddParticipant(SessionParticipant participant) => _participants.Add(participant);
    internal void AddEvent(CallSessionEvent evt) => _events.Add(evt);
    public void SetMetadata(string key, string value) => MetadataStorage[key] = value;

    private void UpdateTimestamp(CallSessionState state)
    {
        var now = DateTimeOffset.UtcNow;
        switch (state)
        {
            case CallSessionState.Dialing: DialingAt ??= now; break;
            case CallSessionState.Ringing: RingingAt ??= now; break;
            case CallSessionState.Queued: QueuedAt ??= now; break;
            case CallSessionState.Connected: ConnectedAt ??= now; break;
            case CallSessionState.Completed:
            case CallSessionState.Failed:
            case CallSessionState.TimedOut:
                CompletedAt ??= now; break;
        }
    }
}
