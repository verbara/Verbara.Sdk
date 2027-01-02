using System.Collections.Concurrent;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Queues;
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
        : this(sessionId, linkedId, serverId, direction, DateTimeOffset.UtcNow)
    {
    }

    /// <summary>
    /// A session opened at <paramref name="createdAt"/>: the session engine passes its own clock's reading, so opening a
    /// call reads one clock once.
    /// </summary>
    internal CallSession(string sessionId, string linkedId, string serverId, CallDirection direction,
        DateTimeOffset createdAt)
    {
        SessionId = sessionId;
        LinkedId = linkedId;
        ServerId = serverId;
        Direction = direction;
        CreatedAt = createdAt;
    }

    // Identity
    public string SessionId { get; }
    public string LinkedId { get; }
    public string ServerId { get; }

    // State
    /// <summary>
    /// Where the call stands now. <see cref="CallSessionState.Connected"/> means the call is in conversation with someone
    /// now, and each entry into it from dialing, ringing, queued or transferring is announced by one
    /// <see cref="CallConnectedEvent"/>; a call that joins a queue, even after it was connected or transferring, waits in
    /// <see cref="CallSessionState.Queued"/>. A queue visit that ends unanswered (the queue reports it abandoned, then the
    /// caller leaving, as on a queue timeout) returns the call, at its caller's channel's next report, silently to the
    /// state it had before the visit. A call answered by the dialplan alone, with no dial or queue, stays
    /// <see cref="CallSessionState.Created"/> while it is live.
    /// </summary>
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
    /// The agent the SDK knows by name whose connect made the call's most recent connection, as that connect names
    /// it. Each connection replaces an earlier connection's, and one whose connect named no agent sets it to
    /// <c>null</c>: app_queue's report of a new connection (it names no agent, so a call taken by a queue member that
    /// is not such an agent reads <c>null</c>), a leg's answer, a dial outcome or a bridge entry, as for a return from
    /// a transfer. app_queue's report of the connection a known agent's connect has just made keeps it. Written
    /// together with <see cref="AgentInterface"/>, before the connection is announced.
    /// </summary>
    public string? AgentId { get; set; }

    /// <summary>
    /// The interface of the queue member that took the call, exactly as app_queue reports it in its connect
    /// report (<c>AgentConnect</c>'s <c>Interface</c>): <c>PJSIP/agent1</c> for an endpoint member. For a member
    /// that is a <c>Local</c> channel it is the <c>Local</c> interface (<c>Local/agent1@from-queue/n</c>), not
    /// the device it dials. It is the member of the call's most recent connection, recorded before that connection is
    /// announced: a later queue visit taken by another member replaces it, and the connect of an agent known by name
    /// records that agent's interface, which app_queue's report of the same connection keeps. A connection no member
    /// made (a leg's answer, a dial outcome or a bridge entry, as for a return from a transfer) sets it to <c>null</c>.
    /// It is <c>null</c> when no member took the call, or when the AMI user lacks the <c>agent</c> read class, without
    /// which Asterisk sends none of app_queue's events.
    /// </summary>
    public string? AgentInterface { get; set; }
    public string? BridgeId { get; set; }

    /// <summary>Tenant identifier. The SDK does not assign it; the host sets it.</summary>
    public string? TenantId { get; set; }

    /// <summary>
    /// The cause Asterisk reported for the call's ending, or <c>null</c> when a state reload proved its channels gone and
    /// no hang-up was observed. A call that was connected and ends while it waits in a later queue, or while it is back
    /// in transferring after that queue's visit ended unanswered and before anyone answered it, carries its caller's own
    /// channel's cause, whichever channel Asterisk reports hanging up last.
    /// <para>
    /// Any other connected inbound call carries its caller's own cause too, whichever leg leaves last: a caller that hangs
    /// up with normal clearing (16) ends the call <see cref="CallSessionState.Completed"/>, and one that hangs up with any
    /// other defined cause ends it <see cref="CallSessionState.Failed"/> with that cause (a call still
    /// <see cref="CallSessionState.Transferring"/> when it ends is failed whatever its cause, as before). That holds only for a call the
    /// session engine saw whole: its creating channel arrived ringing while the engine was attached, over the SDK's own
    /// AMI connection, and from then to the ending no event may have been lost (no reconnect, no dropped event, no
    /// detach, no restore, no fault of a handler or of a connection observer, no <c>Events</c> or <c>Filter</c> action on
    /// the AMI session), the caller stayed the creating channel, and no attended transfer other than an agent's transfer
    /// of the caller, and no conversation going on without the caller, left the caller's cause meaningless. A caller cause
    /// of 0 (not defined) decides nothing. Every other call, an originated call and a call whose caller an attended
    /// transfer replaced included, carries the cause of its last departing channel, as in earlier releases.
    /// </para>
    /// <para>
    /// A call answered while still in its initial state that no dial or queue reached (an IVR, an announcement, an
    /// originate whose far end answers) ends on the cause of its last departing channel:
    /// <see cref="CallSessionState.Completed"/> on normal clearing and on a cause of 0, which Asterisk sends on some
    /// ordinary endings, and <see cref="CallSessionState.Failed"/> on any other cause. The cause stays as Asterisk sent
    /// it: a completed call that carries <see cref="Enums.HangupCause.NotDefined"/> is one whose hang-up reported no
    /// cause; an application that failed can leave its channel that way too.
    /// </para>
    /// <para>
    /// An Asterisk-side setting that withholds call events from the SDK's AMI session (an <c>eventfilter</c> in
    /// <c>manager.conf</c>, a narrowed read class, or any other mechanism with the same effect) changes what the SDK
    /// reports, this cause included, and is outside what it can guarantee.
    /// </para>
    /// </summary>
    public HangupCause? HangupCause { get; set; }

    // Timestamps
    /// <summary>
    /// When the SDK opened the call's record: the arrival of its first channel the SDK observed, read on the session
    /// engine's clock, or, for a call a state reload or the admission of existing calls opened, when the SDK learned
    /// of it. <see cref="WaitTime"/> runs from it, and so does the wait the call's first
    /// <see cref="CallConnectedEvent"/> carries when that connection answers no queue visit.
    /// </summary>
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
    /// When the SDK first observed the call connected: the timestamp of the call's first
    /// <see cref="CallConnectedEvent"/>, set as that event is published and never changed after it. A return from hold,
    /// a reload, an admission, or a report that finds the call already connected does not set it, even while it is
    /// <c>null</c>. So it is <c>null</c> for a call a reload or an admission opened connected until a connection of its
    /// own is observed, and then it is that connection's announcement. For a call answered while still in its initial
    /// state (an IVR, an originate answered with no dial onward) and ended there, it is applied at the ending, from the
    /// observed answer; it is <c>null</c> while such a call is live.
    /// </summary>
    public DateTimeOffset? ConnectedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>
    /// When the PBX itself answered the call: the answer of the caller's own channel, observed while every dial that
    /// named that channel had ended unanswered and no queue visit of it was open (an <c>Answer()</c>, an IVR, an
    /// application that answers by itself, or the dialplan's answer after a dial or a queue visit nobody answered).
    /// Recorded once and never moved. It is not a connection: it changes no state, publishes nothing and is not
    /// <see cref="ConnectedAt"/>. A call only the PBX answered ends with no <see cref="ConnectedAt"/> and no
    /// <see cref="TalkTime"/>, unless an event may have been lost before its ending: it then takes the answer as its
    /// connected time, as before this property existed, and keeps this one. <see langword="null"/> when no such answer
    /// was observed, and for a call the session engine did not see whole up to its caller's answer: one a state reload
    /// or a restore found, one whose creating channel did not arrive ringing under an installed attachment, or one whose
    /// AMI session may have lost an event, was reconnected or shaped by an <c>Events</c> or <c>Filter</c> action.
    /// Kept in UTC, as the session engine's clock writes it: a value with another offset, such as one a restored record
    /// carries, reads back as the same instant with a zero offset.
    /// </summary>
    public DateTimeOffset? PbxAnsweredAt
    {
        get => _episode is { } episode ? FromStoredInstant(episode.PbxAnsweredTicks) : null;
        internal set
        {
            if (value is not null || _episode is not null)
                Episode.PbxAnsweredTicks = ToStoredInstant(value);
        }
    }

    /// <summary>
    /// When the call last entered <see cref="CallSessionState.LeftAlone"/>, on the manager's clock: the instant its
    /// latest <see cref="CallLeftAloneEvent"/> carries. The announcement of the connection that ends the stretch waits
    /// from it. <see langword="null"/> until the call is first left alone. Kept in UTC, as <see cref="PbxAnsweredAt"/>.
    /// Written only under <see cref="SyncRoot"/>.
    /// </summary>
    internal DateTimeOffset? LeftAloneAt
    {
        get => _episode is { } episode ? FromStoredInstant(episode.LeftAloneTicks) : null;
        set
        {
            if (value is not null || _episode is not null)
                Episode.LeftAloneTicks = ToStoredInstant(value);
        }
    }

    // An episode instant as the episode state keeps it: its UTC ticks plus one, so 0 is "none" and every instant,
    // DateTimeOffset.MinValue included, has a value of its own. 8 bytes where a nullable DateTimeOffset takes 24.
    private static long ToStoredInstant(DateTimeOffset? value) => value is { } instant ? instant.UtcTicks + 1 : 0;

    private static DateTimeOffset? FromStoredInstant(long stored) =>
        stored == 0 ? null : new DateTimeOffset(stored - 1, TimeSpan.Zero);

    // Computed
    public TimeSpan Duration => (CompletedAt ?? DateTimeOffset.UtcNow) - CreatedAt;
    public TimeSpan? WaitTime => ConnectedAt.HasValue ? ConnectedAt.Value - CreatedAt : null;
    public TimeSpan? TalkTime => CompletedAt.HasValue && ConnectedAt.HasValue
        ? (CompletedAt.Value - ConnectedAt.Value) - HoldTime
        : null;

    /// <summary>
    /// How long the call has been on hold: every hold that has ended, plus the one still running, if any, up to now. The
    /// call is on hold while at least one of its channels is held, so time during which two of its channels are held
    /// counts once: a hold runs from the first channel's hold until no channel is held any more, or to the call's ending,
    /// whichever comes first. A channel stops being held at its own end of hold, or at its hang-up while the call goes on:
    /// Asterisk sends no end of hold for a held channel that hangs up, so a transferer that held the call stops counting
    /// when it hangs up after the transfer. The ending stops every running hold at <see cref="CompletedAt"/>. A hang-up does
    /// not move the call's state. Once the call has ended it is a fixed value, and so is <see cref="TalkTime"/>; an end
    /// of hold reported after the ending adds nothing.
    /// </summary>
    public TimeSpan HoldTime => _accumulatedHoldTime +
        (_holdStartedAt is { } startedAt ? HoldRunUntil(startedAt, CompletedAt ?? DateTimeOffset.UtcNow) : TimeSpan.Zero);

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
    private const byte ConnectedFlag = 32;
    private const byte HasCallerCauseFlag = 64;
    private const byte StepPendingFlag = 128;
    private const byte DepartureProvenanceFlags = HasLastDepartureFlag | ReloadDepartureFlag | HasDepartureCauseFlag;
    private byte _endingFlags;
    /// <summary>The delivering or joined attachment's generation; internal and never persisted.</summary>
    internal long AttachmentGeneration { get; set; }
    private int _lastDepartureCause;
    private int _callerHangupCause;
    private long _firstParticipantMark;
    private EndingOverflow? _endingOverflow;

    // All state is per call and read/written under SyncRoot. The first key is already stored in
    // the append-only participant list; additional keys or historical first-key marks use lazy overflow.
    private sealed class EndingOverflow
    {
        internal Dictionary<string, long>? ParticipantMarks;
        internal HashSet<(string Id, long Mark)>? RecordedDepartures;
    }

    // The state only a queue visit, a transfer or a hold writes: allocated by the first write of a value other than
    // its default, so a call that never queues, transfers or holds carries one null reference for all of it and its
    // arrival allocates nothing more. A read of an unallocated one is the default (null or false). A call that opens
    // with the caller-cause proof allocates it at the open, as the derived ProvenEpisodeState that also keeps a reference
    // to the proof, an object of its own that the calls opened on the same readings share; a call opened without the proof
    // allocates neither. Read and written under SyncRoot.
    private EpisodeState? _episode;

    private class EpisodeState
    {
        internal DateTimeOffset? TransferringAt;
        internal CallSessionState? StateBeforeQueueVisit;
        internal QueueDialplanLocation? QueueVisitJoinLocation;
        internal HashSet<string>? HeldChannels;
        internal bool QueueVisitEndedUnanswered;
        internal bool AwaitingAnswerAfterUnansweredVisit;
        internal bool TransferringAfterUnansweredVisit;
        // PbxAnsweredAt and LeftAloneAt, as ToStoredInstant keeps them.
        internal long PbxAnsweredTicks;
        internal long LeftAloneTicks;
    }

    /// <summary>
    /// The episode state of a call opened with the caller-cause proof, which it may share with other calls, with the dials
    /// its creating channel placed: the destination of the one open dial, the others still open (a list: a call has few
    /// open at once), and whether any ended answered. An open destination is in one of the two places, once.
    /// </summary>
    private sealed class ProvenEpisodeState : EpisodeState
    {
        internal Manager.CallerCauseProof? Proof;
        internal string? OpenDial;
        internal List<string>? MoreOpenDials;
        internal bool DialAnswered;
    }

    /// <summary>
    /// The episode state of a call whose creating channel arrived ringing on an AMI session the engine can name but that
    /// was opened without the caller-cause proof (the session was shaped by an <c>Events</c> or <c>Filter</c> action): it
    /// keeps that session for the visible-limit evidence only.
    /// </summary>
    private sealed class ArrivedEpisodeState : EpisodeState
    {
        internal Verbara.Sdk.Live.Server.SessionLossMark? ArrivedOn;
        internal long AttachmentStamp;
    }

    /// <summary>The episode state to write a value other than the default into, allocated on first use.</summary>
    private EpisodeState Episode => _episode ??= new();

    /// <summary>
    /// Whether the caller's own channel left a bridge it left empty while the call was connected or on hold, and the
    /// engine waits for that channel's next own report: a dialplan step leaves the call alone, anything else of that
    /// channel clears the mark. A bit of the call's flags, so marking it allocates nothing. Not persisted: a call restored
    /// in the middle of that wait stays where it was. Read and written under <see cref="SyncRoot"/>.
    /// </summary>
    internal bool AwaitsStepAfterEmptyLeave
    {
        get => (_endingFlags & StepPendingFlag) != 0;
        set => _endingFlags = value ? (byte)(_endingFlags | StepPendingFlag) : (byte)(_endingFlags & ~StepPendingFlag);
    }

    /// <summary>
    /// The AMI session the call's creating channel arrived ringing on, as the open recorded it (in the caller-cause proof,
    /// or alone when the session was shaped by an <c>Events</c> or <c>Filter</c> action); <see langword="null"/> for a
    /// call whose connection names no session, or whose proof was taken (an originate's dial, a moved caller), which
    /// takes this too. The visible-limit evidence reads it: only a caller that arrived on the session being judged can
    /// show that no dialplan step reached it. Read under <see cref="SyncRoot"/>.
    /// </summary>
    internal Verbara.Sdk.Live.Server.SessionLossMark? ArrivalMark => _episode switch
    {
        ProvenEpisodeState proven => proven.Proof?.Mark,
        ArrivedEpisodeState arrived => arrived.ArrivedOn,
        _ => null,
    };

    /// <summary>
    /// The stamp of the attachment that saw the arrival <see cref="ArrivalMark"/> names; 0, which no attachment has, when
    /// there is none. A step of the caller while its server was detached is one the engine never saw, so only the
    /// attachment that saw the arrival can say that none came. Read under <see cref="SyncRoot"/>.
    /// </summary>
    internal long ArrivalAttachmentStamp => _episode switch
    {
        ProvenEpisodeState proven => proven.Proof?.AttachmentStamp ?? 0,
        ArrivedEpisodeState { ArrivedOn: not null } arrived => arrived.AttachmentStamp,
        _ => 0,
    };

    /// <summary>
    /// Records <paramref name="session"/> as the AMI session the creating channel arrived ringing on, seen by the attachment
    /// <paramref name="attachmentStamp"/> names, for a call opened without the caller-cause proof. Called once, at the open,
    /// before anything else writes the episode state.
    /// </summary>
    internal void RecordArrivalWithoutProof(Verbara.Sdk.Live.Server.SessionLossMark session, long attachmentStamp)
    {
        if (_episode is null)
            _episode = new ArrivedEpisodeState { ArrivedOn = session, AttachmentStamp = attachmentStamp };
    }

    internal bool Unverified
    {
        get => (_endingFlags & UnverifiedFlag) != 0;
        set => _endingFlags = value ? (byte)(_endingFlags | UnverifiedFlag) : (byte)(_endingFlags & ~UnverifiedFlag);
    }

    /// <summary>The <c>Uniqueid</c> of the call's first participant, or <see langword="null"/> before it has one.</summary>
    internal string? FirstParticipantUniqueId => _participants.Count != 0 ? _participants[0].UniqueId : null;

    private bool IsFirstParticipant(string id) => _participants.Count != 0
        && string.Equals(_participants[0].UniqueId, id, StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="id"/> is the caller's own channel: the one whose join opened the call's current queue
    /// visit (<see cref="QueueVisitCallerUniqueId"/>), and the call's first participant while it has had no visit.
    /// </summary>
    internal bool IsCaller(string id) => QueueVisitCallerUniqueId is { } visitCaller
        ? string.Equals(visitCaller, id, StringComparison.Ordinal)
        : IsFirstParticipant(id);

    private HashSet<(string Id, long Mark)> OverflowDepartures =>
        (_endingOverflow ??= new()).RecordedDepartures ??= [];

    private void PreserveRecordedFirstMark(long replacement)
    {
        if ((_endingFlags & FirstDepartureRecordedFlag) == 0 || replacement == _firstParticipantMark) return;
        // Re-admission of a first participant must not erase its earlier recorded incarnation.
        OverflowDepartures.Add((_participants[0].UniqueId, _firstParticipantMark));
        _endingFlags &= unchecked((byte)~FirstDepartureRecordedFlag);
    }

    /// <summary>
    /// Records <paramref name="mark"/> as the admission mark of <paramref name="id"/>, a channel the call holds alive.
    /// The caller's own channel held alive again no longer has the hang-up cause recorded for it, so that cause is
    /// forgotten.
    /// </summary>
    internal void SetParticipantMark(string id, long mark)
    {
        // IsCaller(id), with the first-participant comparison made once for both uses.
        var first = _participants.Count == 0 || IsFirstParticipant(id);
        if (_participants.Count == 0
            || (QueueVisitCallerUniqueId is { } visitCaller
                ? string.Equals(visitCaller, id, StringComparison.Ordinal)
                : first))
            ClearCallerHangup();
        if (first)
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

    /// <summary>
    /// Whether this call was ever connected: it entered <see cref="CallSessionState.Connected"/> by a transition, or a
    /// reload or an admission opened it there, or it was restored connected or with a connected time. An answer
    /// recorded while the call was in its initial state (<see cref="AnsweredInInitialStateAt"/>) is not a connection
    /// and does not set it. A call restored from its snapshot or registered reconstructed in a state only a connection
    /// reaches has it set too. Not persisted; nothing clears it. Read under <see cref="SyncRoot"/>.
    /// </summary>
    internal bool HasBeenConnected => (_endingFlags & ConnectedFlag) != 0 || ConnectedAt.HasValue;

    internal void MarkConnected() => _endingFlags |= ConnectedFlag;

    /// <summary>
    /// Marks the call as having been connected when its current state is one only a connection reaches (connected, on
    /// hold, transferring, in a conference or left alone): the rule for a call this manager did not watch connect, restored from its
    /// snapshot or registered reconstructed.
    /// </summary>
    internal void MarkConnectedWhenInAConnectedState()
    {
        if (State is CallSessionState.Connected or CallSessionState.OnHold or CallSessionState.Transferring
            or CallSessionState.Conference or CallSessionState.LeftAlone)
            MarkConnected();
    }

    /// <summary>
    /// The cause Asterisk reported on the hang-up of the caller's own channel, recorded when that channel's departure is
    /// observed: the channel whose join opened the call's current queue visit, which waits there, and the call's first
    /// participant while it has had no visit. <c>null</c> until then, for a caller a reload proved gone, once the
    /// caller's channel is held alive again (<see cref="SetParticipantMark"/>), and when a visit opens for another
    /// channel than the one it was recorded for (<see cref="OpenVisitCaller"/>). A new attachment's demotion keeps it.
    /// Called and read under <see cref="SyncRoot"/>.
    /// </summary>
    internal HangupCause? CallerHangupCause =>
        (_endingFlags & HasCallerCauseFlag) != 0 ? (HangupCause)_callerHangupCause : null;

    /// <summary>Records <paramref name="cause"/> when <paramref name="uniqueId"/> is the caller's own channel.</summary>
    internal void RecordCallerHangup(string uniqueId, HangupCause cause)
    {
        if (!IsCaller(uniqueId)) return;
        _endingFlags |= HasCallerCauseFlag;
        _callerHangupCause = (int)cause;
    }

    /// <summary>
    /// Restores the caller's recorded hang-up cause from a stored record, whoever the caller was: the record kept it for
    /// the caller it was recorded for. Called before the restored session is shared.
    /// </summary>
    internal void RestoreCallerHangup(HangupCause cause)
    {
        _endingFlags |= HasCallerCauseFlag;
        _callerHangupCause = (int)cause;
    }

    internal void ClearCallerHangup()
    {
        _endingFlags &= unchecked((byte)~HasCallerCauseFlag);
        _callerHangupCause = 0;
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
    /// as for a session restored from a record written before it was stored. Written only under <see cref="SyncRoot"/>;
    /// stored with the call's record.
    /// </summary>
    internal DateTimeOffset? QueueVisitStartedAt { get; set; }

    /// <summary>
    /// When the call last became <see cref="CallSessionState.Transferring"/>, on the manager's clock: the instant its
    /// latest <c>CallTransferredEvent</c> carries, replaced at each transfer. The announcement of a return from that
    /// transfer waits from it. <c>null</c> when the manager never saw the call become transferring, as for a session
    /// restored from a snapshot. Written only under <see cref="SyncRoot"/>; not persisted.
    /// </summary>
    internal DateTimeOffset? TransferringAt
    {
        get => _episode?.TransferringAt;
        set
        {
            if (value is not null || _episode is not null)
                Episode.TransferringAt = value;
        }
    }

    /// <summary>
    /// Whether Asterisk has reported the caller leaving the current visit's queue (a
    /// <c>QueueCallerLeave</c> for <see cref="QueueName"/>) since the manager opened the visit. app_queue
    /// closes every visit with that leave, so a later report of the caller waiting in the same queue is a
    /// re-join, never the visit the manager holds. The manager reads it only to tell those apart when a
    /// reload's queue snapshot reports the caller, sets it at the leave, and clears it at each visit it
    /// opens. Written only under <see cref="SyncRoot"/>; stored with the call's record.
    /// </summary>
    internal bool QueueVisitLeft { get; set; }

    /// <summary>
    /// Whether app_queue reported the current visit abandoned (a <c>QueueCallerAbandon</c> for <see cref="QueueName"/>)
    /// since the manager opened it. app_queue sends that report, just before the leave, for every visit it counts
    /// abandoned, and none for a caller that leaves by key. Set at the report, cleared at each visit the manager opens.
    /// Written only under <see cref="SyncRoot"/>; stored with the call's record.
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
    /// <see cref="SyncRoot"/>; stored with the call's record.
    /// </summary>
    internal string? QueueVisitCallerUniqueId { get; set; }

    /// <inheritdoc cref="QueueVisitCallerUniqueId"/>
    internal string? QueueVisitCallerChannel { get; set; }

    /// <summary>
    /// The proof that the session engine saw this call whole, from its creating channel's arrival on: set when the call
    /// opens from its creating channel's live arrival, ringing, under an installed attachment whose readings are all
    /// available, and cleared for good by anything that breaks it (an originate's dial, a transfer not known to keep the
    /// caller, a caller other than the creating channel, a leg joined from a snapshot, the conversation going on without
    /// the caller). Only while it holds, and is unchanged at the ending, does the caller's own cause decide how a
    /// connected call ends. Kept in memory only, never stored: a restored call never has one. Read and written under
    /// <see cref="SyncRoot"/>.
    /// </summary>
    /// <remarks>
    /// Set only at the open, before anything else allocates the episode state; a proof offered once the state exists is
    /// not kept, so such a call keeps the previous rule.
    /// </remarks>
    internal Manager.CallerCauseProof? CallerCauseProof
    {
        get => (_episode as ProvenEpisodeState)?.Proof;
        set
        {
            if (_episode is ProvenEpisodeState proven)
                proven.Proof = value;
            else if (value is null && _episode is ArrivedEpisodeState arrived)
                arrived.ArrivedOn = null;
            else if (value is not null && _episode is null)
                _episode = new ProvenEpisodeState { Proof = value };
        }
    }

    /// <summary>
    /// Records a dial the call's creating channel placed to <paramref name="destinationUniqueId"/>, open until the end of
    /// the same pair; a begin repeated while the pair is open adds nothing. Kept only for a call opened with the
    /// caller-cause proof, the only call whose answer can be read as the PBX's. Called under <see cref="SyncRoot"/>.
    /// </summary>
    internal void RecordCallerDialBegan(string destinationUniqueId)
    {
        if (_episode is not ProvenEpisodeState proven)
            return;
        // Before the field is looked at: once the dial it held has ended, a repeated begin would fill it with a
        // destination the list still holds, and one end would close only one of the two.
        if (proven.MoreOpenDials is { } more && more.Contains(destinationUniqueId))
            return;
        if (proven.OpenDial is null)
            proven.OpenDial = destinationUniqueId;
        else if (!string.Equals(proven.OpenDial, destinationUniqueId, StringComparison.Ordinal))
            (proven.MoreOpenDials ??= []).Add(destinationUniqueId);
    }

    /// <summary>
    /// Records the end of a dial the call's creating channel placed to <paramref name="destinationUniqueId"/>: it closes
    /// that pair's dial, and any later end of the same pair closes nothing more. An end <paramref name="answered"/> keeps
    /// every later answer from being the PBX's. Called under <see cref="SyncRoot"/>.
    /// </summary>
    internal void RecordCallerDialEnded(string destinationUniqueId, bool answered)
    {
        if (_episode is not ProvenEpisodeState proven)
            return;
        proven.DialAnswered |= answered;
        if (string.Equals(proven.OpenDial, destinationUniqueId, StringComparison.Ordinal))
            proven.OpenDial = null;
        else
            proven.MoreOpenDials?.Remove(destinationUniqueId);
    }

    /// <summary>
    /// Whether no dial the call's creating channel placed is still open or ended answered, among those
    /// <see cref="RecordCallerDialBegan"/> kept. Meaningful only for a call opened with the caller-cause proof: any
    /// other call keeps no dials, so it reads <see langword="true"/>. Read under <see cref="SyncRoot"/>.
    /// </summary>
    internal bool CallerDialsEndedUnanswered => _episode is not ProvenEpisodeState proven
        || (!proven.DialAnswered && proven.OpenDial is null && proven.MoreOpenDials is not { Count: > 0 });

    /// <summary>
    /// Records the channel whose join opens a new visit as the visit's caller. A caller's hang-up cause recorded for
    /// another channel (the call's first participant, or an earlier visit's caller) is not this caller's, so it is
    /// forgotten. Called under <see cref="SyncRoot"/>.
    /// </summary>
    internal void OpenVisitCaller(string uniqueId, string? channel)
    {
        if (!IsCaller(uniqueId))
            ClearCallerHangup();
        // The caller moves off the call's creating channel: the caller's own cause no longer decides the ending.
        if (!IsFirstParticipant(uniqueId))
            CallerCauseProof = null;
        QueueVisitCallerUniqueId = uniqueId;
        QueueVisitCallerChannel = channel;
    }

    /// <summary>
    /// The state the call had before the first queue visit of a chain: set when a join moves the call into
    /// <see cref="CallSessionState.Queued"/> from another state, and kept by a join that finds it still queued (a second
    /// queue the dialplan runs right after an unanswered one). <see langword="null"/> for a call the manager never saw
    /// join from another state. Written only under <see cref="SyncRoot"/>; stored with the call's record.
    /// </summary>
    internal CallSessionState? StateBeforeQueueVisit
    {
        get => _episode?.StateBeforeQueueVisit;
        set
        {
            if (value is not null || _episode is not null)
                Episode.StateBeforeQueueVisit = value;
        }
    }

    /// <summary>
    /// Where in the dialplan the caller stood when the join that opened the current visit was reported: its
    /// <c>Context</c>, <c>Exten</c> and <c>Priority</c>. <c>null</c> for a visit whose join the manager did not see (a
    /// queue snapshot opened it) or whose join lacked any of the three. Set at each visit the manager opens. Written
    /// only under <see cref="SyncRoot"/>; not persisted.
    /// </summary>
    internal QueueDialplanLocation? QueueVisitJoinLocation
    {
        get => _episode?.QueueVisitJoinLocation;
        set
        {
            if (value is not null || _episode is not null)
                Episode.QueueVisitJoinLocation = value;
        }
    }

    /// <summary>
    /// Whether the current visit ended unanswered and the call has not returned from it yet, while the call waited in
    /// <see cref="CallSessionState.Queued"/>: app_queue reported the visit abandoned (<c>QueueCallerAbandon</c>) and then
    /// the caller leaving (<c>QueueCallerLeave</c>), or reported the leave with no abandon and with a <c>Context</c>,
    /// <c>Exten</c> or <c>Priority</c> other than the join's (<see cref="QueueVisitJoinLocation"/>), which is how a caller
    /// leaves by the queue's exit key. Set at that leave, cleared at the return and at each visit the manager opens.
    /// Written only under <see cref="SyncRoot"/>; stored with the call's record.
    /// </summary>
    internal bool QueueVisitEndedUnanswered
    {
        get => _episode is { QueueVisitEndedUnanswered: true };
        set
        {
            if (value || _episode is not null)
                Episode.QueueVisitEndedUnanswered = value;
        }
    }

    /// <summary>
    /// Returns the call, waiting in <see cref="CallSessionState.Queued"/> after a visit that ended unanswered
    /// (<see cref="QueueVisitEndedUnanswered"/>), to <see cref="StateBeforeQueueVisit"/> when
    /// <paramref name="uniqueId"/> is the channel that waited in the queue (<see cref="QueueVisitCallerUniqueId"/>): its
    /// report is the call's next one, which the caller then handles in the state returned to. Returns <c>true</c> when it
    /// returned the call; otherwise it changes nothing. A visit whose prior state is unknown leaves the call queued.
    /// <para>
    /// This is not a transition and deliberately does not go through <see cref="TryTransition"/>: nothing new happened
    /// to the call, which is again what it was a moment before the visit, so no timestamp moves and nothing is
    /// announced. Called under <see cref="SyncRoot"/>.
    /// </para>
    /// </summary>
    internal bool TryReturnFromUnansweredVisit(string uniqueId)
    {
        if (!QueueVisitEndedUnanswered || State != CallSessionState.Queued
            || !string.Equals(QueueVisitCallerUniqueId, uniqueId, StringComparison.Ordinal))
            return false;

        QueueVisitEndedUnanswered = false;
        if (StateBeforeQueueVisit is not { } before || before == CallSessionState.Queued)
            return false;

        State = before;
        if (before == CallSessionState.Transferring)
            TransferringAfterUnansweredVisit = true;
        if (before is CallSessionState.Created or CallSessionState.Dialing or CallSessionState.Ringing && !HasBeenConnected)
            AwaitingAnswerAfterUnansweredVisit = true;
        return true;
    }

    /// <summary>
    /// Whether the call, never connected, is back in its initial state, <see cref="CallSessionState.Dialing"/> or
    /// <see cref="CallSessionState.Ringing"/> after a queue visit that ended unanswered (and has dialed on from there,
    /// if it was back in its initial state) and nobody has answered it since.
    /// Until then a report of the channel that waited in the queue does not connect it
    /// (<see cref="IsUnansweredWaitingCallersOwnReport"/>): only someone else answering, or the caller entering a bridge
    /// where someone already is, does. Set by
    /// <see cref="TryReturnFromUnansweredVisit"/>, cleared by the call's next connection and at each visit the manager
    /// opens. Written only under <see cref="SyncRoot"/>; stored with the call's record.
    /// </summary>
    internal bool AwaitingAnswerAfterUnansweredVisit
    {
        get => _episode is { AwaitingAnswerAfterUnansweredVisit: true };
        set
        {
            if (value || _episode is not null)
                Episode.AwaitingAnswerAfterUnansweredVisit = value;
        }
    }

    /// <summary>
    /// Whether a report of channel <paramref name="uniqueId"/> is the waiting channel's own while the call awaits an
    /// answer after an unanswered visit (<see cref="AwaitingAnswerAfterUnansweredVisit"/>): its answer (the dialplan's
    /// <c>Answer()</c>) or its entering a bridge. Nobody answered the call, so such a report does not connect it;
    /// a dial outcome of ANSWER, another channel of the call answering or entering a bridge, or the caller entering a
    /// bridge where someone already is, does: the bridge entry handler checks the bridge's count. Read under
    /// <see cref="SyncRoot"/>.
    /// </summary>
    internal bool IsUnansweredWaitingCallersOwnReport(string uniqueId) => AwaitingAnswerAfterUnansweredVisit
        && string.Equals(QueueVisitCallerUniqueId, uniqueId, StringComparison.Ordinal);

    /// <summary>
    /// Whether the call is back in <see cref="CallSessionState.Transferring"/> after a queue visit that ended unanswered
    /// and nobody has answered it since: transferred, alone, and not yet with anyone. Until then its ending follows the
    /// cause of the channel that waited in the queue, as a connected call's that hangs up waiting in a queue does
    /// (<see cref="TryCompleteConnectedWhileWaiting"/>). Set by <see cref="TryReturnFromUnansweredVisit"/>, cleared by
    /// the call's next connection. Written only under <see cref="SyncRoot"/>; stored with the call's record.
    /// </summary>
    internal bool TransferringAfterUnansweredVisit
    {
        get => _episode is { TransferringAfterUnansweredVisit: true };
        set
        {
            if (value || _episode is not null)
                Episode.TransferringAfterUnansweredVisit = value;
        }
    }

    /// <summary>
    /// Whether the call's ending is decided by its caller's own cause, the cause of the channel that waits: it was
    /// connected and waits in <see cref="CallSessionState.Queued"/>, it is <see cref="CallSessionState.LeftAlone"/>, or
    /// it is back in <see cref="CallSessionState.Transferring"/> after an unanswered visit and nobody has answered it
    /// since (<see cref="TransferringAfterUnansweredVisit"/>, which only a record saved by an earlier release can still
    /// carry). Read under <see cref="SyncRoot"/>.
    /// </summary>
    internal bool EndsOnWaitingCallersCause => HasBeenConnected
        && (State is CallSessionState.Queued or CallSessionState.LeftAlone
            || (State == CallSessionState.Transferring && TransferringAfterUnansweredVisit));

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
        if (state == CallSessionState.Connected)
            MarkConnected();
    }

    /// <summary>
    /// Whether this session was opened from a channel a <c>Status</c> snapshot reported (a first load, a
    /// post-reconnect reload or a first-attach admission) rather than from an arrival the manager watched. It sets
    /// how far <see cref="TryRaiseToReportedState"/> may raise the session. Set once, before the session is
    /// published; not persisted.
    /// </summary>
    internal bool OpenedFromSnapshot { get; set; }

    /// <summary>
    /// Raises the session to the state a <c>Status</c> snapshot reported for a leg that joins it from that snapshot
    /// as a new participant, when that state is further along (<see cref="CallSessionState.Created"/> &lt;
    /// <see cref="CallSessionState.Ringing"/> &lt; <see cref="CallSessionState.Connected"/>). A session
    /// <see cref="OpenedFromSnapshot"/> is raised to either; one the manager watched open is raised only to
    /// <see cref="CallSessionState.Connected"/>, because what it watched stands, and a ringing leg tells nothing a
    /// watched call has not shown. Returns <c>true</c> if it did; otherwise it changes nothing.
    /// <para>
    /// Whichever leg opened the call, the first one a snapshot listed (<see cref="OpenInReportedState"/>) or one the
    /// manager watched arrive before or while the snapshot was read, a leg the snapshot reports further along tells
    /// what already happened to the call. Without this, a queue member's new or ringing leg that opened the call
    /// would leave a call whose caller was answered before the snapshot described as never answered, and its ending
    /// would depend on which leg came first. The state a snapshot reports for a call is the furthest state of any of
    /// its legs.
    /// </para>
    /// <para>
    /// Like <see cref="OpenInReportedState"/> this is not a transition: it neither stamps <see cref="ConnectedAt"/>
    /// or <see cref="RingingAt"/> nor publishes anything, because nothing was observed. It acts only while the
    /// session is still <see cref="CallSessionState.Created"/> or <see cref="CallSessionState.Ringing"/>, so a call
    /// an observed event has already moved on (queued, on hold, connected and later) keeps its state. The caller
    /// raises only for a leg the call did not have, never for one it relists. Called under <see cref="SyncRoot"/>.
    /// </para>
    /// </summary>
    internal bool TryRaiseToReportedState(CallSessionState reported)
    {
        if (ReportedRank(reported) <= ReportedRank(State)
            || State is not (CallSessionState.Created or CallSessionState.Ringing)
            || (!OpenedFromSnapshot && reported != CallSessionState.Connected))
            return false;

        State = reported;
        if (reported == CallSessionState.Connected)
            MarkConnected();
        return true;
    }

    private static int ReportedRank(CallSessionState state) => state switch
    {
        CallSessionState.Created => 0,
        CallSessionState.Ringing => 1,
        CallSessionState.Connected => 2,
        _ => -1,
    };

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
    /// it yet, or it is back there after a queue visit that ended unanswered. Only the first such answer is kept. It is a
    /// record, not a state: nothing is published or counted when it is taken, and it is stored with the call's record. It is read
    /// only at the call's ending (<see cref="TryCompleteAnsweredInInitialState"/>), which ignores it for a call that
    /// entered a queue. Written only under <see cref="SyncRoot"/>.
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

    /// <summary>Restores the answer in the initial state from a stored record. Called before the restored session is shared.</summary>
    internal void RestoreAnswerInInitialState(DateTimeOffset answeredAt) => AnsweredInInitialStateAt = answeredAt;

    /// <summary>
    /// Ends, as <see cref="CallSessionState.Completed"/>, a call that was answered while still in its
    /// initial state and is over without anything having moved it out of that state. Returns <c>true</c>
    /// if it did; otherwise it changes nothing and returns <c>false</c>. The caller has already read the ending: a
    /// hang-up with normal clearing or with a cause of 0 (not defined), or a reload that proved the channels gone.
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
    /// It holds only for a call that never entered a queue (<see cref="QueuedAt"/> is unset). A call back in its
    /// initial state after a queue visit that ended unanswered was abandoned in that queue: whatever its channel reported
    /// after the visit (a hold, a bridge it entered alone, an answer), nobody answered it, and it ends
    /// <see cref="CallSessionState.Failed"/> with no <see cref="ConnectedAt"/>.
    /// </para>
    /// <para>
    /// It guards its own state rather than trusting its caller: it acts only on a session that is still
    /// <see cref="CallSessionState.Created"/>, never queued, and holds an observed answer. A session that is already
    /// terminal — ended by another route before the last leg left — keeps its ending. When it acts,
    /// <see cref="ConnectedAt"/> takes the observed answer unless it already holds a time, and
    /// <see cref="CompletedAt"/> takes the current time unless it already holds one. Called under
    /// <see cref="SyncRoot"/>.
    /// </para>
    /// <para>
    /// With <paramref name="onlyThePbxAnswered"/> (the caller's answer was the PBX's and the proof that the engine saw the
    /// call whole still holds at the ending), a call with a <see cref="PbxAnsweredAt"/> keeps no <see cref="ConnectedAt"/>.
    /// </para>
    /// </summary>
    internal bool TryCompleteAnsweredInInitialState(bool onlyThePbxAnswered = false)
    {
        if (State != CallSessionState.Created || QueuedAt is not null
            || AnsweredInInitialStateAt is not { } answeredAt)
            return false;

        // Only the PBX answered, and the engine saw the call whole up to this ending: no party took the call.
        if (!onlyThePbxAnswered || PbxAnsweredAt is null)
            ConnectedAt ??= answeredAt;
        State = CallSessionState.Completed;
        CompletedAt ??= DateTimeOffset.UtcNow;
        StopHoldAtTheEnding();
        return true;
    }

    /// <summary>
    /// Ends, as <see cref="CallSessionState.Completed"/>, a call that was connected and is over while it waits in a later
    /// queue (<see cref="CallSessionState.Queued"/>), or while it is back in <see cref="CallSessionState.Transferring"/>
    /// after that queue's visit ended unanswered and nobody has answered it since: the caller hung up normally, or a
    /// reload proved its channels gone, before anyone answered. Returns <c>true</c> if it did; otherwise it changes
    /// nothing and returns <c>false</c>.
    /// <para>
    /// This is not a transition and deliberately does not go through <see cref="TryTransition"/>.
    /// <see cref="CallSessionStateTransitions"/> lets <see cref="CallSessionState.Queued"/> and
    /// <see cref="CallSessionState.Transferring"/> end only as <c>Failed</c>, which is right for a call abandoned in the
    /// queue before it ever connected, a call the dialplan answered included; adding <c>Queued → Completed</c> or
    /// <c>Transferring → Completed</c> to the table would end those, and every transfer that goes nowhere, completed too.
    /// A call that was connected took place, so the outcome is decided here, at the ending. It acts only on a session for
    /// which <see cref="EndsOnWaitingCallersCause"/> holds; <see cref="ConnectedAt"/> is left as it is, and
    /// <see cref="CompletedAt"/> takes the current time unless it already holds one. Called under <see cref="SyncRoot"/>.
    /// </para>
    /// </summary>
    internal bool TryCompleteConnectedWhileWaiting()
    {
        if (!EndsOnWaitingCallersCause)
            return false;

        State = CallSessionState.Completed;
        CompletedAt ??= DateTimeOffset.UtcNow;
        StopHoldAtTheEnding();
        return true;
    }

    /// <summary>
    /// Ends a session read back from a store whose holder stopped keeping it alive, from what the record itself says,
    /// with the rule a completed state reload applies: a call that was <see cref="CallSessionState.Connected"/>,
    /// <see cref="CallSessionState.OnHold"/>, <see cref="CallSessionState.Conference"/> or
    /// <see cref="CallSessionState.LeftAlone"/> ends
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
                or CallSessionState.LeftAlone
            ? CallSessionState.Completed
            : CallSessionState.Failed;
        if (!TryTransition(target))
            TryTransition(CallSessionState.Failed);

        SetMetadata(Manager.CallSessionManager.EndingProvenanceKey, Manager.CallSessionManager.EndingProvenanceExpired);
        return true;
    }

    // Hold time tracking

    /// <summary>
    /// Starts the hold of channel <paramref name="channelUniqueId"/>. The call's hold clock starts only when no channel
    /// of the call is held: a second channel's hold joins the running one, which it neither restarts nor ends, so time
    /// during which several channels are held counts once. A hold of a channel not known (<see langword="null"/>) is
    /// ended by any channel's end of hold, as is a running hold restored from a record that names no held channel. Called under
    /// <see cref="SyncRoot"/>.
    /// </summary>
    internal void StartHold(string? channelUniqueId = null)
    {
        if (_holdStartedAt is null)
        {
            _holdStartedAt = DateTimeOffset.UtcNow;
            HoldEndedAtDeparture = false;
            HeldChannels = channelUniqueId is null ? null : [channelUniqueId];
        }
        else if (channelUniqueId is not null)
        {
            HeldChannels?.Add(channelUniqueId);
        }
    }

    /// <summary>
    /// Ends the running hold, if any, now, or at <see cref="CompletedAt"/> when the call has already ended: the ending
    /// stopped the hold there, so an end of hold reported after it adds nothing. Every held channel's hold ends with it.
    /// </summary>
    internal void EndHold() => EndHoldAt(CompletedAt ?? DateTimeOffset.UtcNow);

    /// <summary>
    /// Ends the hold of channel <paramref name="uniqueId"/>, and returns whether that stopped the call's hold clock: it did
    /// when no other channel of the call is still held, or when the held channels are not known (a hold restored from a
    /// record that names none). The end of hold of a channel that is not held ends nothing and returns
    /// <see langword="false"/>. Called under <see cref="SyncRoot"/>.
    /// </summary>
    internal bool EndHoldOf(string uniqueId)
    {
        if (!IsHeldChannel(uniqueId))
            return false;

        if (HeldChannels is { } held)
        {
            held.Remove(uniqueId);
            if (held.Count != 0)
                return false;
        }

        EndHold();
        return true;
    }

    /// <summary>
    /// Ends the hold of channel <paramref name="uniqueId"/> at <paramref name="departedAt"/>, the instant its departure
    /// was recorded, and returns whether that stopped the call's hold clock: Asterisk sends no end of hold for a held
    /// channel that hangs up, so its hold ends there while the call goes on. Only a channel the running hold names ends
    /// anything: a hold whose channels are not known (one restored from a record that names none, or started by a
    /// channel not known) is ended only by an end of hold or the ending. Called under <see cref="SyncRoot"/>, for a call
    /// that has not ended.
    /// </summary>
    internal bool EndHoldOfDeparted(string uniqueId, DateTimeOffset departedAt)
    {
        if (_holdStartedAt is null || HeldChannels is not { } held || !held.Remove(uniqueId))
            return false;

        if (held.Count != 0)
            return false;

        EndHoldAt(departedAt);
        HoldEndedAtDeparture = true;
        return true;
    }

    /// <summary>
    /// Ends the running hold, if any, at <see cref="CompletedAt"/>: called by every route that ends the call, right after
    /// it sets <see cref="CompletedAt"/>. A hold whose end was already reported is not counted again.
    /// </summary>
    private void StopHoldAtTheEnding()
    {
        if (CompletedAt is { } completedAt)
            EndHoldAt(completedAt);
    }

    private void EndHoldAt(DateTimeOffset end)
    {
        if (_holdStartedAt is { } startedAt)
        {
            _accumulatedHoldTime += HoldRunUntil(startedAt, end);
            _holdStartedAt = null;
        }
        HeldChannels = null;
    }

    /// <summary>The time from <paramref name="startedAt"/> to <paramref name="end"/>, never negative.</summary>
    private static TimeSpan HoldRunUntil(DateTimeOffset startedAt, DateTimeOffset end) =>
        end > startedAt ? end - startedAt : TimeSpan.Zero;

    /// <summary>
    /// The channels whose holds keep the call's hold clock running, or <see langword="null"/> when no hold is running or
    /// they are not known (a session restored from a record written before they were stored). Written only under
    /// <see cref="SyncRoot"/>; stored with the call's record.
    /// </summary>
    internal HashSet<string>? HeldChannels
    {
        get => _episode?.HeldChannels;
        private set
        {
            if (value is not null || _episode is not null)
                Episode.HeldChannels = value;
        }
    }

    /// <summary>
    /// Restores the channels of a running hold from a stored record, so that only their own ends of hold end it. Called
    /// before the restored session is shared, after its hold start.
    /// </summary>
    internal void RestoreHeldChannels(IEnumerable<string> channels) => HeldChannels = [.. channels];

    /// <summary>Whether the call's hold clock is running. Read under <see cref="SyncRoot"/>.</summary>
    internal bool IsHoldRunning => _holdStartedAt.HasValue;

    /// <summary>
    /// Whether the call's hold clock last stopped at a held channel's hang-up (<see cref="EndHoldOfDeparted"/>) rather
    /// than at an end of hold: the call may still be on hold, and then only a held channel's end of hold resumes it, never
    /// an end of hold from a channel that was not held. Cleared when a hold starts the clock again. Written only under
    /// <see cref="SyncRoot"/>; stored with the call's record.
    /// </summary>
    internal bool HoldEndedAtDeparture { get; set; }

    /// <summary>
    /// Whether channel <paramref name="uniqueId"/> holds the call's running hold clock: a hold is running and that channel
    /// is one of its held channels, or they are not known (a session restored from a record that names none). Read under
    /// <see cref="SyncRoot"/>.
    /// </summary>
    internal bool IsHeldChannel(string uniqueId) => _holdStartedAt.HasValue
        && (HeldChannels is not { } held || held.Contains(uniqueId));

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
            case CallSessionState.Connected: MarkConnected(); break;
            case CallSessionState.Completed:
            case CallSessionState.Failed:
            case CallSessionState.TimedOut:
                CompletedAt ??= now;
                StopHoldAtTheEnding();
                break;
        }
    }
}
