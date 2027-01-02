using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reactive.Subjects;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Agents;
using Verbara.Sdk.Live.Bridges;
using Verbara.Sdk.Live.Channels;
using Verbara.Sdk.Live.Queues;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions.Diagnostics;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Sessions.Manager;

public sealed partial class CallSessionManager : ICallSessionManager, IQueueVisitSource
{
    private readonly ConcurrentDictionary<string, CallSession> _sessions = new();
    private readonly ConcurrentDictionary<string, ServerIndex> _serverIndexes = new(StringComparer.Ordinal);

    private sealed class ServerIndex
    {
        public ConcurrentDictionary<string, CallSession> ByLinkedId { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, CallSession> ByChannelId { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, string> BridgeToSession { get; } = new(StringComparer.Ordinal);
        // Written under _attachLock. Nothing but an attach changes the generation; a release that leaves no call of
        // the id held clears the latest attachment, and no other detach changes it.
        public long Generation;
        public ServerSubscriptions? LatestAttachment;
        public DialplanStepState? Reception;
    }

    // The last attachment stamp handed out by any manager in the process, read by the session mark only; the
    // per-server generation the manager orders its own decisions by is counted apart. See Subscribe.
    private static long _attachStamps;

    /// <summary>Draws the next attachment stamp from the counter every manager in the process shares.</summary>
    private static long NextAttachStamp() => Interlocked.Increment(ref _attachStamps);

    // This engine's mark on a channel instance whose removal it handled (AsteriskChannel.MarkRemovalHandled): positive and
    // unique to the engine among the engines of the process.
    private static int _engineMarks;
    private readonly int _engineMark = (int)((uint)Interlocked.Increment(ref _engineMarks) % int.MaxValue) + 1;

    private ServerIndex IndexOf(string serverId) =>
        _serverIndexes.GetOrAdd(serverId, static _ => new ServerIndex());

    /// <summary>
    /// The unordered server pairs already reported at Warning for sharing a channel id or a
    /// <c>linkedid</c>, each pair ordered ordinally so <c>{a, b}</c> and <c>{b, a}</c> are one key. Its keys
    /// are built only from server ids the host passed to <see cref="AttachToServer"/>, never from ids read
    /// off the wire, so call traffic cannot grow it. It is never cleared: the Warning is once per pair for
    /// the manager's life, and a server that comes back under the same id has the same cause.
    /// </summary>
    private readonly ConcurrentDictionary<(string Low, string High), byte> _warnedServerPairs = new();
    private readonly ConcurrentQueue<ReleaseEntry> _completedOrder = new();

    /// <summary>
    /// Serializes the release walk. The walk judges an entry after taking it off the queue, which is
    /// only sound while no other walk can take an entry between its look at the head and its dequeue;
    /// every arrival and every ending runs a walk, and with several servers attached they run on
    /// different threads at once.
    /// </summary>
    private readonly Lock _releaseLock = new();
    private readonly ConcurrentDictionary<string, ServerSubscriptions> _serverSubs = new();
    private readonly Subject<SessionDomainEvent> _events = new();
    private readonly SessionCorrelator _correlator;
    private readonly SessionOptions _options;
    private readonly SessionStoreBase _store;
    private readonly ILogger<CallSessionManager> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly IWrapUpDurationProvider? _wrapUpDurations;
    private readonly Meter _residencyMeter;
    private readonly SubscriberGuardedObservable<SessionDomainEvent> _guardedEvents;
    private CancellationToken _persistenceToken;

    public CallSessionManager(
        IOptions<SessionOptions> options,
        ILogger<CallSessionManager> logger,
        SessionStoreBase store)
        : this(options, logger, store, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a manager that asks <paramref name="wrapUpDurations"/> for the length of each queue member's
    /// wrap-up, per server and queue, with <see cref="SessionOptions.WrapUpDuration"/> as the fallback. The service
    /// container picks this constructor when an <see cref="IWrapUpDurationProvider"/> is registered, and the one
    /// without it otherwise.
    /// </summary>
    public CallSessionManager(
        IOptions<SessionOptions> options,
        ILogger<CallSessionManager> logger,
        SessionStoreBase store,
        IWrapUpDurationProvider wrapUpDurations)
        : this(options, logger, store, TimeProvider.System, wrapUpDurations ?? throw new ArgumentNullException(nameof(wrapUpDurations)))
    {
    }

    /// <summary>
    /// Initializes a manager whose release cutoff — the instant an ended session must have
    /// completed before to be past <see cref="SessionOptions.CompletedRetention"/> — is read from
    /// <paramref name="timeProvider"/>, so a test can move past the retention period with a fake
    /// clock instead of sitting it out. The same clock gives the two instants of a queue visit: its
    /// start, which stamps <see cref="CallQueuedEvent"/>, and the connect, which stamps
    /// <see cref="CallConnectedEvent"/>; the queue wait-time histogram records the difference, so a
    /// test fixes a visit's length exactly. The start is the instant the manager handles the join or,
    /// for a caller a reload's queue snapshot reports waiting, the instant the snapshot was read minus
    /// the wait Asterisk reports for it. That read instant comes from the Live server's clock, not this
    /// one (this clock stands in only for an entry that carries no read instant), and the start it gives
    /// is compared with the start of a visit this manager already holds, read from this clock: a test
    /// that substitutes this clock alone compares readings of two clocks there. It is also the clock of
    /// an agent's wrap-up: a wrap-up opens and closes on its instants, stamps
    /// <see cref="CallWrapUpEvent"/> with it, and runs one one-shot timer from it per open wrap-up,
    /// created and disposed by this manager (release itself schedules nothing). It also stamps the call's
    /// creation (<see cref="CallSession.CreatedAt"/>), the instant the call last became transferring, and
    /// each connection's announcement, whose one read also sets <see cref="CallSession.ConnectedAt"/>, so
    /// the wait an announcement carries is measured on this clock alone. The session's other timestamps
    /// (<see cref="CallSession.CompletedAt"/>, the hold times, the connected time a dialplan-answered call
    /// is given when it ends) and its audit trail still come from the wall clock, so under a substituted
    /// clock <see cref="CallSession.Duration"/> and <see cref="CallSession.TalkTime"/> subtract readings
    /// of two clocks.
    /// </summary>
    internal CallSessionManager(
        IOptions<SessionOptions> options,
        ILogger<CallSessionManager> logger,
        SessionStoreBase store,
        TimeProvider timeProvider,
        IWrapUpDurationProvider? wrapUpDurations = null)
    {
        _options = options.Value;
        _logger = logger;
        _store = store;
        _timeProvider = timeProvider;
        _wrapUpDurations = wrapUpDurations;
        _correlator = new SessionCorrelator(_options);
        _residencyMeter = SessionMetrics.CreateResidencyMeter(
            active: () => CountHeld(ended: false),
            retained: () => CountHeld(ended: true));
        _guardedEvents = new SubscriberGuardedObservable<SessionDomainEvent>(
            _events,
            reportNext: (ex, evt) => LogSubscriberFault(ex, evt.GetType().Name, evt.SessionId),
            reportTerminal: (ex, signal) => LogSubscriberFaultOnSignal(ex, signal));
    }

    /// <summary>
    /// The meter this manager publishes its resident counts on (<c>sessions.active</c>,
    /// <c>sessions.retained</c>), disposed with the manager. Every manager has its own under the
    /// <c>Verbara.Sdk.Sessions</c> name; a test picks this manager's gauges out by it.
    /// </summary>
    internal Meter ResidencyMeter => _residencyMeter;

    /// <summary>The wrap-up duration provider this manager was built with, or <see langword="null"/> for none.</summary>
    internal IWrapUpDurationProvider? WrapUpDurations => _wrapUpDurations;

    /// <summary>
    /// Sets the token <em>every</em> persistence call runs under, not only the ones at shutdown.
    /// On a host built with any of the SDK's sessions registrations the token comes from a source
    /// the SDK's token-only persistence service owns, and the stop phase is what cancels it: the host
    /// withdrawing its graceful shutdown, or that service's own teardown. An aborted start does not
    /// cancel it.
    /// <para>
    /// That service hands the token to the engine it finds, not to the <see cref="ICallSessionManager"/> the host
    /// resolves: this instance when the interface resolves to it, else the instance the host registered as
    /// <see cref="CallSessionManager"/> behind its own decorator. An engine it does not find — built by a decorator
    /// with <c>new</c> or <c>ActivatorUtilities</c>, unknown to the container — never receives it, and the host logs
    /// one Warning at start saying so.
    /// </para>
    /// </summary>
    internal void SetPersistenceToken(CancellationToken token) => _persistenceToken = token;

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to persist session {SessionId}")]
    private partial void LogPersistError(Exception ex, string sessionId);

    /// <summary>
    /// Saves <paramref name="session"/> to the store — only while this manager still holds it.
    /// <para>
    /// A session it has released is never handed to the store again. A leg can outlive the call it
    /// joined (a late leg reusing the call's <c>linkedid</c>, or one a reload admitted), and its
    /// changes still reach this method; a save then would put back into the default store a call the
    /// SDK has let go of, and hand a durable store a call the SDK no longer tracks. The check runs
    /// again once the save is done, because with several servers attached a walk on another thread
    /// can release the session between the first check and the store's write: if it did, the default
    /// store is told again, after the write, so the write cannot outlast the release.
    /// </para>
    /// </summary>
    private async Task PersistAsync(CallSession session)
    {
        if (!IsHeld(session))
            return;

        try
        {
            await _store.SaveAsync(session, _persistenceToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_persistenceToken.IsCancellationRequested)
        {
            // The persistence token was cancelled — on an SDK sessions host, by the host withdrawing
            // its graceful shutdown or by the token-only persistence service's teardown. The save was cut
            // short on purpose, so it is not a persistence failure and is not logged. A cancellation
            // while the token is still live, such as a store-side timeout, is still logged below.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogPersistError(ex, session.SessionId);
        }

        if (!IsHeld(session))
            _store.OnReleasedByManager(session);
    }

    // Every subscription goes through its own guard over the one subject every raise publishes on, so no raise,
    // present or future, lets a subscriber's exception reach the code after it: the save, the channel index, the
    // release queue, the metrics, and the live state's handler, reload or sweep that raised it.
    /// <inheritdoc />
    public IObservable<SessionDomainEvent> Events => _guardedEvents;

    /// <summary>
    /// Raises <paramref name="notification"/> on <see cref="Events"/>. Every notification of the manager goes through
    /// here, so whatever must hold around every raise is written once. The internal queue-visit signals of
    /// <see cref="IQueueVisitSource"/> are not notifications of <see cref="Events"/> and do not come through here; if
    /// that interface ever becomes public, they must.
    /// <para>Every raise counts as inside the engine's work on the raising thread, so a subscriber that asks for a
    /// release, or for an attach that would wait for one, is refused instead of waiting for its own thread.</para>
    /// <para>Before any subscriber sees it, the notification is stamped with its server's loss mark
    /// (<see cref="SessionDomainEvent.Epoch"/>), without a copy: <paramref name="sampled"/> when the raise carries a mark
    /// sampled before its content was read (an admission's opening, a reload's snapshot), otherwise the mark of the
    /// position <paramref name="attachment"/>'s server has started to deliver, read now — inside one of its events'
    /// delivery, that event's. The mark's attachment stamp is always <paramref name="attachment"/>'s, the
    /// attachment whose handler or walk raised the notification, never one looked up by server instance: a handler of
    /// a detached attachment keeps its own stamp. A raise no attachment produced (a wrap-up, which another
    /// server's delivery can close) passes none and reads the attachment of the notification's server installed now;
    /// with none, or over a connection that is not the SDK's, the mark is <see langword="null"/>.</para>
    /// <para>With the mark, and as part of the same seal, the notification gets the instance identity read at the login
    /// of the AMI session that mark names (<see cref="SessionDomainEvent.Instance"/>): never the connection's current
    /// session's, and <see langword="null"/> whenever the mark is.</para>
    /// </summary>
    private void Publish(SessionDomainEvent notification, ServerSubscriptions? attachment = null,
        SessionLossMark? sampled = null)
    {
        var (epoch, instance) = ReadStamp(notification.ServerId, attachment, sampled);
        notification.Seal(epoch, instance);
        EnterEngineWork();
        try
        {
            _events.OnNext(notification);
        }
        finally
        {
            LeaveEngineWork();
        }
    }

    /// <summary>
    /// The mark <see cref="Publish"/> stamps: <paramref name="sampled"/> when given, else
    /// <paramref name="attachment"/>'s server's started side; with no attachment given, that of the attachment of
    /// <paramref name="serverId"/> installed now. <see langword="null"/> when there is none, or when the server's
    /// connection reports no mark; never a default that reads as complete. Beside it, the identity read for the AMI
    /// session that mark names, <see langword="null"/> with no mark.
    /// </summary>
    private (SessionEventEpoch? Epoch, AsteriskInstanceIdentity? Instance) ReadStamp(string serverId,
        ServerSubscriptions? attachment, SessionLossMark? sampled)
    {
        if (attachment is null && !_serverSubs.TryGetValue(serverId, out attachment))
            return (null, null);

        return (sampled ?? attachment.Server.ReadSessionLossMark()) is { } mark
            ? (new SessionEventEpoch(mark.ConnectionId, mark.Session, mark.DroppedBefore, attachment.EpochAttachment),
                attachment.InstanceOf(mark))
            : (null, null);
    }

    /// <summary>
    /// The mark a reload's queue snapshot sampled for <paramref name="entry"/>'s row when it was read, composed with
    /// the identity of <paramref name="server"/>'s connection; <see langword="null"/> for a live join (raised inside its
    /// own event's delivery), for a row carrying no sample, and over a connection that is not the SDK's.
    /// </summary>
    private static SessionLossMark? SnapshotRowMark(AsteriskQueueEntry entry, VerbaraServer server) =>
        entry.FromSnapshot && entry.LossEpoch is { } row && server.ConnectionIdentity is { } connection
            ? new SessionLossMark(connection, row.AmiSession, row.DroppedBefore)
            : null;

    [LoggerMessage(EventId = 3, EventName = nameof(LogSubscriberFault), Level = LogLevel.Warning,
        Message = "A subscriber of the session events threw on {EventType} for session {SessionId}; the other "
            + "subscribers and the session engine went on")]
    private partial void LogSubscriberFault(Exception ex, string eventType, string sessionId);

    [LoggerMessage(EventId = 4, EventName = nameof(LogSubscriberFaultOnSignal), Level = LogLevel.Warning,
        Message = "A subscriber of the session events threw on {EventType}; the other subscribers and the session "
            + "engine went on")]
    private partial void LogSubscriberFaultOnSignal(Exception ex, string eventType);

    public IEnumerable<CallSession> ActiveSessions => _sessions.Values.Where(s => !HasEnded(s));

    public CallSession? GetById(string sessionId) => _sessions.GetValueOrDefault(sessionId);
    public CallSession? GetByLinkedId(string linkedId) => FindUnique(linkedId, IndexKind.LinkedId);
    public CallSession? GetByChannelId(string uniqueId) => FindUnique(uniqueId, IndexKind.ChannelId);
    public CallSession? GetByBridgeId(string bridgeId) => FindUnique(bridgeId, IndexKind.BridgeId);

    /// <summary>Returns the call indexed by this linked id on the named server, or null.</summary>
    public CallSession? GetByLinkedId(string serverId, string linkedId) =>
        _serverIndexes.TryGetValue(serverId, out var index) ? index.ByLinkedId.GetValueOrDefault(linkedId) : null;

    /// <summary>Returns the call indexed by this channel id on the named server, or null.</summary>
    public CallSession? GetByChannelId(string serverId, string uniqueId) =>
        _serverIndexes.TryGetValue(serverId, out var index) ? index.ByChannelId.GetValueOrDefault(uniqueId) : null;

    /// <summary>Returns the call indexed by this bridge id on the named server, or null.</summary>
    public CallSession? GetByBridgeId(string serverId, string bridgeId) =>
        _serverIndexes.TryGetValue(serverId, out var index)
            && index.BridgeToSession.TryGetValue(bridgeId, out var sessionId)
            && _sessions.TryGetValue(sessionId, out var call)
            && string.Equals(call.ServerId, serverId, StringComparison.Ordinal)
            ? call : null;

    private enum IndexKind { LinkedId, ChannelId, BridgeId }

    private CallSession? FindUnique(string id, IndexKind kind)
    {
        CallSession? found = null;
        foreach (var entry in _serverIndexes)
        {
            var index = entry.Value;
            var candidate = kind switch
            {
                IndexKind.LinkedId => index.ByLinkedId.GetValueOrDefault(id),
                IndexKind.ChannelId => index.ByChannelId.GetValueOrDefault(id),
                _ => index.BridgeToSession.TryGetValue(id, out var sessionId)
                    ? _sessions.GetValueOrDefault(sessionId) : null,
            };
            if (candidate is null || !string.Equals(candidate.ServerId, entry.Key, StringComparison.Ordinal)) continue;
            if (found is not null) return null;
            found = candidate;
        }
        return found;
    }

    public IEnumerable<CallSession> GetRecentCompleted(int count = 100) =>
        _sessions.Values
            .Where(HasEnded)
            .OrderByDescending(s => s.CompletedAt)
            .Take(count);

    /// <summary>
    /// Whether <paramref name="session"/> is in a terminal state. The one split between the calls this
    /// manager holds in progress and the ended ones it still holds: <see cref="ActiveSessions"/>,
    /// <see cref="GetRecentCompleted"/> and the resident-count gauges all read it.
    /// </summary>
    private static bool HasEnded(CallSession session) =>
        session.State is CallSessionState.Completed or CallSessionState.Failed or CallSessionState.TimedOut;

    /// <summary>
    /// How many sessions this manager holds that have ended (<paramref name="ended"/>) or have not —
    /// the values of the <c>sessions.retained</c> and <c>sessions.active</c> gauges.
    /// <para>
    /// The ended count is of the sessions held, not of the release queue's entries. The queue holds
    /// the ended calls whose release is pending, and some ended calls are held with no entry: one
    /// whose entry carried no completion time and was dropped with the call kept; one registered
    /// already ended. A count of the queue would report those released while the process keeps them
    /// — a bound that looks as if it works while the memory stays held, which is what these gauges
    /// exist to show.
    /// </para>
    /// <para>
    /// One pass over the held sessions, which takes no lock and copies nothing (unlike
    /// <c>_sessions.Values</c>). It runs only when a listener collects the gauges, never on a call's
    /// path.
    /// </para>
    /// </summary>
    private long CountHeld(bool ended)
    {
        var count = 0L;
        foreach (var held in _sessions)
            count += HasEnded(held.Value) == ended ? 1 : 0;

        return count;
    }

    public void AttachToServer(VerbaraServer server, string serverId)
    {
        s_attachProbe.Value?.Observe(this, server, serverId);
        if (t_notificationDepth > 0)
            throw AttachRefused(serverId);

        var index = IndexOf(serverId);
        // Every handler runs through this attachment's gate, which only a release closes; the typed delegates are kept
        // so they can be unsubscribed later.
        var gate = new AttachmentGate();
        ServerSubscriptions attachment = null!;
        var onAdded = Gated<AsteriskChannel>(gate, ch => OnChannelAdded(ch, serverId, index, attachment));
        var onRemoved = Gated<AsteriskChannel>(gate, ch => OnChannelRemoved(ch, serverId, index, attachment));
        var onStateChanged = Gated<AsteriskChannel>(gate, arg => OnChannelStateChanged(arg, serverId, index, attachment));
        var onDialBegin = Gated<AsteriskChannel>(gate, arg => OnChannelDialBegin(arg, serverId, index, attachment));
        var onNoCallerDialBegan = Gated<string>(gate, destination => OnNoCallerDialBegan(destination, index, attachment));
        var onDialEnd = Gated<AsteriskChannel>(gate, arg => OnChannelDialEnd(arg, serverId, index, attachment));
        var onDialBegan = Gated<AsteriskChannel, string>(gate,
            (dialing, destination) => OnCallerDialReported(dialing.UniqueId, destination, index, answered: null));
        var onDialEnded = Gated<AsteriskChannel, string, string?>(gate,
            (dialing, destination, status) => OnCallerDialReported(dialing.UniqueId, destination, index,
                answered: string.Equals(status, "ANSWER", StringComparison.Ordinal)));
        var onHeld = Gated<AsteriskChannel>(gate, arg => OnChannelHeld(arg, serverId, index, attachment));
        var onUnheld = Gated<AsteriskChannel>(gate, arg => OnChannelUnheld(arg, serverId, index, attachment));
        var onBridgeEntered = Gated<AsteriskBridge, string>(gate, (bridge, id) => OnBridgeChannelEntered(bridge, id, serverId, index, attachment));
        var onBridgeLeft = Gated<AsteriskBridge, string>(gate, (bridge, id) => OnBridgeChannelLeft(bridge, id, index, attachment));
        var onDialplanStep = Gated<AsteriskChannel>(gate, arg => OnDialplanStep(arg, serverId, index, attachment));
        var onHangupBegun = Gated<AsteriskChannel>(gate, arg => OnHangupBegun(arg, index));
        var onBridgeDestroyed = Gated<AsteriskBridge>(gate, arg => OnBridgeDestroyed(arg, serverId, index));
        var onTransfer = Gated<BridgeTransferInfo>(gate, info => OnTransfer(info, serverId, index, attachment));
        var onCallerJoined = Gated<string, AsteriskQueueEntry>(gate,
            (queueName, entry) => OnQueueCallerJoined(queueName, entry, server, serverId, index, attachment));
        var onCallerLeft = Gated<QueueCallerLeaveReport>(gate, report => OnQueueCallerLeft(report, serverId, index, attachment));
        var onAbandonReported = Gated<string, string>(gate, (id, queue) => OnQueueCallerAbandonReported(id, queue, serverId, index));
        var onQueueStatus = Gated<string, string, string>(gate, (id, channel, value) => OnCallerQueueStatus(id, channel, value, serverId, index));
        var onSnapshotCompleted = Gated<QueueSnapshotCompletion>(gate, completion => OnQueueSnapshotCompleted(completion, serverId));
        var onAgentConnected = Gated<string, string?, string?>(gate,
            (agentId, linkedId, interface_) => OnAgentConnected(agentId, linkedId, interface_, serverId, index, attachment));
        var onQueueCallerConnected = Gated<string?, string?, string?>(gate,
            (callerUniqueId, memberName, memberInterface) =>
                OnQueueCallerConnected(callerUniqueId, memberName, memberInterface, serverId, index, attachment));
        var onQueueCallerCompleted = Gated<QueueCallerCompletion>(gate, completion => OnQueueCallerCompleted(completion, serverId, index));
        var onQueueMemberRingNoAnswer = Gated<QueueMemberRingNoAnswer>(gate,
            report => OnQueueMemberRingNoAnswer(report, index, attachment));

        Action<ChannelSnapshotCompletion> onChannelSnapshotCompleted = _ =>
        {
            if (!gate.TryEnter()) return;
            try
            {
                if (_serverSubs.TryGetValue(serverId, out var current) && ReferenceEquals(current.Gate, gate))
                {
                    RollDialplanStepReading(index, current);
                    DecideCompleteTable(serverId, current);
                }
            }
            finally { gate.Exit(); }
        };

        attachment = new ServerSubscriptions(gate, server,
            onAdded, onRemoved, onStateChanged, onDialBegin, onDialEnd,
            onHeld, onUnheld, onBridgeEntered, onBridgeDestroyed, onTransfer, onCallerJoined,
            onCallerLeft, onAbandonReported, onQueueStatus, onSnapshotCompleted, onAgentConnected, onQueueCallerConnected,
            onQueueCallerCompleted, onQueueMemberRingNoAnswer, onChannelSnapshotCompleted, onNoCallerDialBegan,
            onDialBegan, onDialEnded, onBridgeLeft, onDialplanStep, onHangupBegun);
        StartDialplanStepReading(index);
        if (Subscribe(serverId, attachment))
        {
            Step(HandlerStep.AttachmentReadyToDecide, serverId, string.Empty);
            if (server.ChannelTableCovered)
                DecideCompleteTable(serverId, attachment, bounded: true);
        }
    }

    public void DetachFromServer(string serverId)
    {
        lock (_attachLock)
        {
            if (_serverSubs.TryRemove(serverId, out var subs))
                subs.Detach();
        }
    }

    // --- Event Handlers ---

    /// <summary>
    /// The metadata key under which the SDK records that it did <em>not</em> observe a session
    /// start. It is the opening counterpart of <see cref="EndingProvenanceKey"/>: <c>origin</c> says
    /// how the SDK came to know about the call, <c>cause</c> how it came to know it ended.
    /// </summary>
    private const string OriginKey = "origin";

    /// <summary>
    /// The value <see cref="OriginKey"/> carries when the session was opened from a channel a
    /// <c>Status</c> snapshot reported — a first load or a post-reconnect reload. A consumer reads
    /// it as positive evidence that the call was already in progress when the SDK learned of it, so
    /// <see cref="CallSession.CreatedAt"/> is when the session record was opened rather than when
    /// the call began, and any state on it was reported rather than watched.
    /// </summary>
    private const string OriginReload = "reload";

    /// <summary>
    /// The state a session opens in when the channel it is opened from came out of a <c>Status</c>
    /// snapshot, or <c>null</c> when the snapshot's state says nothing worth carrying and the
    /// session opens in <see cref="CallSessionState.Created"/> exactly as it always has.
    /// <para>
    /// The mapping is the one <see cref="OnChannelStateChanged"/> already performs for a live
    /// channel — <c>Ring</c>/<c>Ringing</c> to <see cref="CallSessionState.Ringing"/>, <c>Up</c> to
    /// <see cref="CallSessionState.Connected"/> — deliberately, so a reloaded call is described in
    /// the same vocabulary as a call the SDK watched. The difference is only <em>when</em> it is
    /// applied: a transition cannot reach either state from <c>Created</c>, so for a reloaded
    /// channel it has to be applied at construction.
    /// </para>
    /// <para>
    /// Every other state — including <see cref="ChannelState.Unknown"/>, which is what a frame
    /// carrying no state header at all becomes — maps to <c>null</c>. <c>Down</c> and <c>Reserved</c>
    /// describe a channel that is not carrying a call yet, and <c>Dialing</c>, <c>OffHook</c>,
    /// <c>Busy</c>, <c>DialingOffHook</c> and <c>PreRing</c> have no session state this SDK has ever
    /// derived from a channel state; inventing one here would be this method asserting more than the
    /// snapshot said.
    /// </para>
    /// </summary>
    private static CallSessionState? ReportedSessionState(ChannelState channelState) => channelState switch
    {
        ChannelState.Ringing or ChannelState.Ring => CallSessionState.Ringing,
        ChannelState.Up => CallSessionState.Connected,
        _ => null,
    };

    /// <summary>
    /// Puts an arriving leg into its call: the call its <c>linkedid</c> names, or a call of its own.
    /// <para>
    /// One call per <c>linkedid</c>, whichever thread reports each leg: the snapshot route and the live
    /// route can deliver two legs of one call at the same moment, so finding the call and opening it
    /// are one atomic step. The leg's would-be session is built first and then published with
    /// <c>TryAdd</c> on the <c>linkedid</c> index; exactly one arrival wins, and the loser's session is
    /// withdrawn unannounced and the leg looks again, this time finding the winner and joining it. The
    /// look is repeated rather than assumed, because the release walk can let go of the call it found
    /// in between. A session is written to the id index before it is published by <c>linkedid</c>, so a
    /// leg that joins it never indexes or saves a session the manager does not hold.
    /// </para>
    /// <para>
    /// A leg that arrives after its call has ended opens a new call: an ended call's state is terminal,
    /// so it could never report that leg's ending. The ended call keeps its participants and its one
    /// ending, and the <c>linkedid</c> resolves to the new call from then on. Whether the call has ended
    /// is read under its lock, the lock its ending is taken under, so a leg never joins a call that ends
    /// before it is added.
    /// </para>
    /// <para>
    /// A leg that is already a present participant of the call — reported again, by a second server
    /// watching the same channel — adds nothing: no participant, no audit entry, no save.
    /// </para>
    /// <para>
    /// A leg whose removal this engine already handled — its arrival was held by an earlier subscriber past the
    /// outbox's bounded turn wait while another thread reported its hangup — opens nothing and joins nothing: that
    /// removal will never come again, so a call it opened or a leg it added could never end. Its call is withdrawn
    /// before it is announced (<see cref="TryPublishArrival"/>), and its join is refused, with the call decided for it
    /// as its removal would have decided it.
    /// </para>
    /// </summary>
    private void OnChannelAdded(AsteriskChannel channel, string serverId, ServerIndex index, ServerSubscriptions delivery)
    {
        // A snoop is a tap Asterisk creates on a call, not a call: it opens and joins nothing. This returns
        // before the release ride and the would-be session, so a snoop builds nothing on either route (a
        // live Newchannel or a reload's snapshot entry, both of which arrive here).
        if (SessionCorrelator.IsSnoopChannel(channel.Name)) return;

        // Release rides arrivals as well as endings, so a process that keeps accepting calls but has
        // stopped completing them still lets go of what it holds past retention. It runs before the
        // leg is correlated, so the leg is not put into a call this same evaluation lets go of. No
        // timer is involved, so an idle process releases nothing.
        EvictStaleCompleted();

        var linkedId = channel.LinkedId;
        if (string.IsNullOrEmpty(linkedId)) linkedId = channel.UniqueId;

        ReportArrivalCollision(serverId, channel.UniqueId, linkedId);

        // The session this leg opens if it finds no live call to join. Built once, fully, before it can
        // be published, so whoever finds it through the linkedid index sees a complete session.
        var direction = _correlator.InferDirection(channel.Context, channel.Extension);
        var session = new CallSession(Guid.NewGuid().ToString("N"), linkedId, serverId, direction,
            _timeProvider.GetUtcNow());

        // An arrival subscribed before installation can lose its removal before that subscription is ready.
        // Keep it pending until iii or completion, without borrowing a newer attachment for its birth stamp.
        session.Unverified = channel.AdmittedFromSnapshot || !delivery.HasBeenInstalled;
        session.AttachmentGeneration = delivery.Generation;
        // The caller's own cause may decide how this call ends only if the engine sees it whole: it opens from its
        // creating channel (Uniqueid equal to the Linkedid), arriving live and ringing, under an attachment already
        // installed, with every reading of the proof available.
        if (!channel.AdmittedFromSnapshot && delivery.HasBeenInstalled
            && channel.AdmittedState == Verbara.Sdk.Enums.ChannelState.Ring
            && !string.IsNullOrEmpty(channel.LinkedId)
            && string.Equals(channel.UniqueId, channel.LinkedId, StringComparison.Ordinal))
        {
            session.CallerCauseProof = ReadCallerCauseProof(delivery);
            // An originate's dial to this channel breaks the proof: Live is asked for it (OnNoCallerDialBegan).
            if (session.CallerCauseProof is not null)
                delivery.Server.Channels.ArmNoCallerDialNotice(channel);
            // Without the proof (an Events or Filter action on the session), the arrival is still evidence for the
            // visible limit when the connection names its AMI session.
            if (session.CallerCauseProof is null && delivery.Server.ReadSessionLossMark() is { } arrivedOn)
                session.RecordArrivalWithoutProof(arrivedOn, delivery.EpochAttachment);
        }
        session.SetParticipantMark(channel.UniqueId, channel.AdmissionMark);
        session.Context = channel.Context;
        session.Extension = channel.Extension;

        // A channel that came out of a Status snapshot — a first load or a post-reconnect reload —
        // is a call the SDK never saw start. The state on it is Asterisk's own account of the call
        // and the only one that will ever arrive: no NewState announcing it is coming, because it
        // already happened. Opening such a call in Created would report a live conversation as one
        // that has not started.
        var reportedState = channel.AdmittedFromSnapshot ? ReportedSessionState(channel.AdmittedState) : null;
        if (channel.AdmittedFromSnapshot)
        {
            // Marked whatever state was reported, including the one the snapshot could not
            // determine: what the marker says is that CreatedAt is when the SDK learned of this
            // call and not when the call began, and that every timestamp before it is unobserved.
            // Positive evidence, read the way the ending's "cause" marker is — never inferred from
            // a null ConnectedAt.
            session.SetMetadata(OriginKey, OriginReload);
            session.OpenedFromSnapshot = true;
        }

        if (reportedState is { } live)
            session.OpenInReportedState(live);

        var callerRole = SessionCorrelator.InferRole(channel.Name, 0);
        session.AddParticipant(new SessionParticipant
        {
            UniqueId = channel.UniqueId,
            Channel = channel.Name,
            Technology = SessionCorrelator.ExtractTechnology(channel.Name),
            Role = callerRole,
            CallerIdNum = channel.CallerIdNum,
            CallerIdName = channel.CallerIdName,
            JoinedAt = DateTimeOffset.UtcNow
        });
        session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
            CallSessionEventType.Created, channel.Name, null, null));

        // The audit trail says where the state came from, so a reader cannot mistake it for an
        // answer or a ring this SDK watched happen. Its timestamp is when the snapshot was read,
        // which is why the state is not also written into ConnectedAt / RingingAt.
        if (reportedState is { } reported)
        {
            session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                reported is CallSessionState.Connected
                    ? CallSessionEventType.Connected
                    : CallSessionEventType.Ringing,
                channel.Name, null, OriginReload));
        }

        Step(HandlerStep.ArrivalBuilt, serverId, channel.UniqueId);

        while (true)
        {
            // Correlation never replaces a held call's present leg. Claims that lose below retry here.
            if (index.ByChannelId.TryGetValue(channel.UniqueId, out var owner))
            {
                lock (owner.SyncRoot)
                {
                    if (!index.ByChannelId.TryGetValue(channel.UniqueId, out var confirmed)
                        || !ReferenceEquals(confirmed, owner))
                        continue;
                    if (IsHeld(owner) && !HasEnded(owner) && !owner.EndingDelivered)
                    {
                        var installed = _serverSubs.TryGetValue(serverId, out var current)
                            && ReferenceEquals(current, delivery);
                        if (installed) ApplyPendingDemotion(owner, delivery);
                        if (FindPresentParticipant(owner, channel.UniqueId) is not null)
                        {
                            if (installed) owner.SetParticipantMark(channel.UniqueId, channel.AdmissionMark);
                            LogArrivalKeptByOwner(serverId, channel.UniqueId, owner.SessionId,
                                delivery.Generation, owner.AttachmentGeneration);
                            return;
                        }
                    }
                    index.ByChannelId.TryRemove(new KeyValuePair<string, CallSession>(channel.UniqueId, owner));
                }
                continue;
            }
            var found = index.ByLinkedId.TryGetValue(linkedId, out var existing);
            if (found)
            {
                Step(HandlerStep.JoinFound, serverId, channel.UniqueId);

                // Outside the new session's lock, so no thread ever holds two calls' locks.
                var join = TryJoin(existing!, channel, index, delivery);
                if (join is JoinResult.Joined or JoinResult.Refused)
                    return;
                if (join is JoinResult.Departed)
                {
                    // The leg was not added. Decide the call as its removal would have: record the leg's departure if
                    // that removal could not, and end the call if nothing else holds it.
                    Step(HandlerStep.ArrivalJoinDeparted, serverId, channel.UniqueId);
                    DecideCall(existing!, channel, source: delivery, sourceId: serverId);
                    return;
                }
                if (join is JoinResult.Owned)
                    continue;
            }

            // No live call to join (the one this leg's linkedid names has ended, or is no longer held): the leg
            // opens its own call, in place of the ended one provided the index still names it.
            var attempt = TryPublishArrival(session, channel, linkedId, found ? existing : null, serverId, index,
                delivery, direction);
            if (attempt is ArrivalResult.Published)
                break;
            if (attempt is ArrivalResult.Withdrawn)
                return;
            if (attempt is ArrivalResult.NotPublished)
                Step(HandlerStep.ArrivalClaimLost, serverId, channel.UniqueId);
        }

        _ = PersistAsync(session);
    }

    private enum ArrivalResult
    {
        NotPublished,
        Published,
        Owned,
        Withdrawn,
    }

    /// <summary>
    /// One attempt to publish an arriving leg's new <paramref name="session"/> and announce it: by session id, then
    /// by its channel id, then by <paramref name="linkedId"/> — replacing <paramref name="existing"/>, the ended call
    /// the index named, or added when the index named none. A lost claim withdraws only this attempt's entries
    /// before returning.
    /// <para>
    /// The whole attempt, the announcement included, runs in one hold of the session's lock. The session-id write
    /// is what makes it held, so a release that selects it in between waits for the lock and finds it announced, or
    /// withdrawn. Every path that attaches anything to a call takes that call's lock and checks that it is held, so a
    /// second leg of the same <c>linkedid</c> never joins this session before it is either announced or withdrawn.
    /// </para>
    /// <para>
    /// A session engine can handle a channel's removal before its arrival: the arrival's notification waits for the
    /// earlier ones only up to a bound, so a subscriber that holds the arrival past it lets the removal through first.
    /// Such an arrival is the only one that finds this engine's removal mark on its channel after publishing. That
    /// removal will never come again, so the arrival withdraws, unannounced, uncounted and unsaved, and puts the
    /// <c>linkedid</c> entry back. An arrival whose channel already left the table but whose removal has not yet
    /// reached this engine — it is queued behind this arrival, or still being raised to an earlier subscriber — finds
    /// no mark and is announced; that removal then finds the call and decides it.
    /// </para>
    /// </summary>
    private ArrivalResult TryPublishArrival(CallSession session, AsteriskChannel channel, string linkedId,
        CallSession? existing, string serverId, ServerIndex index, ServerSubscriptions delivery, CallDirection direction)
    {
        var uniqueId = channel.UniqueId;
        lock (session.SyncRoot)
        {
            _sessions[session.SessionId] = session;
            Step(HandlerStep.ArrivalHeldById, serverId, uniqueId);
            if (!index.ByChannelId.TryAdd(uniqueId, session))
            {
                _sessions.TryRemove(new KeyValuePair<string, CallSession>(session.SessionId, session));
                return ArrivalResult.Owned;
            }

            var published = existing is not null
                ? index.ByLinkedId.TryUpdate(linkedId, session, existing)
                : index.ByLinkedId.TryAdd(linkedId, session);
            if (!published)
            {
                // Another arrival published a call for this linkedid first, or the release walk let go of the ended
                // one. This session was never announced, counted or saved; withdraw it and look again.
                index.ByChannelId.TryRemove(new KeyValuePair<string, CallSession>(uniqueId, session));
                _sessions.TryRemove(new KeyValuePair<string, CallSession>(session.SessionId, session));
                return ArrivalResult.NotPublished;
            }

            Step(HandlerStep.ArrivalPublished, serverId, uniqueId);

            // The index writes above, then the mark read below. The removal handler writes the mark and then reads
            // the index; each side fences between its store and its load, so at least one sees the other's.
            Interlocked.MemoryBarrier();
            if (channel.IsRemovalHandled(_engineMark))
            {
                WithdrawLateArrival(session, linkedId, existing, serverId, uniqueId, index);
                return ArrivalResult.Withdrawn;
            }

            // A release lets go of a call under its lock, so this holds while the lock is held from the id write;
            // checked again rather than assumed, as every announcement is.
            if (!IsHeld(session))
                return ArrivalResult.Withdrawn;

            SessionMetrics.SessionsCreated.Add(1);

            Publish(new CallStartedEvent(session.SessionId, serverId,
                DateTimeOffset.UtcNow, direction, channel.CallerIdNum), delivery, channel.AdmittedFrom?.Mark);
            return ArrivalResult.Published;
        }
    }

    /// <summary>
    /// Takes a published, unannounced arrival back out of every index, under its lock: its channel-id and session-id
    /// entries, and its <c>linkedid</c> entry, which goes back to <paramref name="existing"/>, the ended call the
    /// publish replaced, while that call is still held. The release walk lets go of an ended call without taking its
    /// lock — it removes the call from the held set first and then its <c>linkedid</c> entry, which is a no-op while
    /// the entry names this arrival — so the rollback writes the entry back first and then checks again that the call
    /// is held, removing the entry when it is not: whichever runs second removes it, and a released call is never
    /// indexed again. No other call's lock is taken here.
    /// </summary>
    private void WithdrawLateArrival(CallSession session, string linkedId, CallSession? existing, string serverId,
        string uniqueId, ServerIndex index)
    {
        index.ByChannelId.TryRemove(new KeyValuePair<string, CallSession>(uniqueId, session));
        _sessions.TryRemove(new KeyValuePair<string, CallSession>(session.SessionId, session));
        if (existing is not null && IsHeld(existing))
        {
            Step(HandlerStep.WithdrawalRollingBack, serverId, uniqueId);
            index.ByLinkedId.TryUpdate(linkedId, existing, session);
            Step(HandlerStep.WithdrawalRolledBack, serverId, uniqueId);
            // The entry write above, then the held read below; the release fences between its own two.
            Interlocked.MemoryBarrier();
            if (!IsHeld(existing))
                index.ByLinkedId.TryRemove(new KeyValuePair<string, CallSession>(linkedId, existing));
        }
        else
        {
            index.ByLinkedId.TryRemove(new KeyValuePair<string, CallSession>(linkedId, session));
        }
        Step(HandlerStep.WithdrawalFinished, serverId, uniqueId);
        LogLateArrivalWithdrawn(serverId, uniqueId, linkedId);
    }

    [LoggerMessage(EventId = 21, EventName = nameof(LogLateArrivalWithdrawn), Level = LogLevel.Debug,
        Message = "Server {ServerId} channel {ChannelId} arrived after its removal was handled; "
            + "the call it opened for linkedid {LinkedId} is withdrawn unannounced")]
    private partial void LogLateArrivalWithdrawn(string serverId, string channelId, string linkedId);

    [LoggerMessage(EventId = 20, EventName = nameof(LogArrivalKeptByOwner), Level = LogLevel.Debug,
        Message = "Server {ServerId} channel {ChannelId} arrived from attachment generation {DeliveryGeneration}; "
            + "held owner {OwnerSessionId} at generation {OwnerGeneration} keeps its present leg")]
    private partial void LogArrivalKeptByOwner(string serverId, string channelId, string ownerSessionId,
        long deliveryGeneration, long ownerGeneration);

    private const string ChannelIdKind = "channel id";
    private const string LinkedIdKind = "linkedid";

    // Both live arrivals and cold visits compare before they publish their own channel/linkedid entries.
    // The count gate keeps the single-server path cheap; retained indexes remain part of the comparison.
    private void ReportArrivalCollision(string serverId, string uniqueId, string linkedId)
    {
        if (_serverSubs.Count <= 1) return;
        foreach (var other in _serverIndexes)
        {
            if (string.Equals(other.Key, serverId, StringComparison.Ordinal)) continue;
            if (other.Value.ByChannelId.ContainsKey(uniqueId))
            {
                ReportCrossServerCollision(serverId, other.Key, ChannelIdKind, uniqueId);
                return;
            }
            if (other.Value.ByLinkedId.ContainsKey(linkedId))
            {
                ReportCrossServerCollision(serverId, other.Key, LinkedIdKind, linkedId);
                return;
            }
        }
    }

    /// <summary>
    /// Logs that <paramref name="serverId"/> reported <paramref name="id"/> while the session indexes hold
    /// it for a call of <paramref name="otherServerId"/>: at Warning the first time this unordered pair of
    /// servers collides, at Debug every time after. The lock-free look comes first because in a pool
    /// whose Asterisk servers share an id space nearly every arrival collides, and an insert takes the
    /// key's lock even when the key is already there; the insert alone decides the Warning, so two
    /// servers colliding on two threads at once still log it once.
    /// </summary>
    private void ReportCrossServerCollision(string serverId, string otherServerId, string idKind, string id)
    {
        var pair = string.CompareOrdinal(serverId, otherServerId) < 0
            ? (serverId, otherServerId)
            : (otherServerId, serverId);

        if (!_warnedServerPairs.ContainsKey(pair) && _warnedServerPairs.TryAdd(pair, 0))
            LogCrossServerCollision(serverId, idKind, id, otherServerId);
        else
            LogCrossServerCollisionAgain(serverId, idKind, id, otherServerId);
    }

    [LoggerMessage(EventId = 1, EventName = nameof(LogCrossServerCollision), Level = LogLevel.Warning,
        Message = "Server {ServerId} reported {IdKind} {Id}, which the session indexes already hold for a call of "
            + "server {OtherServerId}. The calls are kept apart, but a lookup naming no server and a consumer keyed "
            + "only by linkedid cannot tell them apart. Give each Asterisk its own 'systemname' in asterisk.conf; "
            + "if both server ids watch the same Asterisk, "
            + "attach it once. Later collisions between these two servers are logged at Debug")]
    private partial void LogCrossServerCollision(string serverId, string idKind, string id, string otherServerId);

    [LoggerMessage(EventId = 2, EventName = nameof(LogCrossServerCollisionAgain), Level = LogLevel.Debug,
        Message = "Server {ServerId} reported {IdKind} {Id}, already held for a call of server {OtherServerId}; "
            + "collision between these servers already reported at Warning")]
    private partial void LogCrossServerCollisionAgain(string serverId, string idKind, string id, string otherServerId);

    private enum JoinResult
    {
        NotJoined,
        Joined,
        Refused,
        Owned,

        /// <summary>
        /// The leg's removal already reached this engine, so it is not added; the caller decides the call for it.
        /// </summary>
        Departed,
    }

    /// <summary>
    /// Adds <paramref name="channel"/> to <paramref name="call"/> unless the call has ended or this manager no longer
    /// holds it, and distinguishes a stale delivery's refusal from a call that cannot be joined.
    /// A leg already present in the call is not added again, and a leg whose removal this engine already handled is not
    /// added at all (<see cref="JoinResult.Departed"/>).
    /// The leg is indexed under the call's lock, so a call let go of meanwhile is never indexed again.
    /// </summary>
    private JoinResult TryJoin(CallSession call, AsteriskChannel channel, ServerIndex index, ServerSubscriptions oracle, bool registrationJoin = false)
    {
        lock (call.SyncRoot)
        {
            if (!IsHeld(call) || HasEnded(call) || call.EndingDelivered)
                return JoinResult.NotJoined;
            if (oracle.Generation < call.AttachmentGeneration)
            {
                LogStaleJoinRefused(call.ServerId, channel.UniqueId, oracle.Generation, call.AttachmentGeneration);
                return JoinResult.Refused;
            }
            if (_serverSubs.TryGetValue(call.ServerId, out var installed) && ReferenceEquals(installed, oracle))
                ApplyPendingDemotion(call, oracle);

            // This leg's removal already decided this call (found by linkedid) before its arrival got here: a leg added
            // now would never be marked left, because that decision will not run again for it. The mark read after the
            // claim refuses this leg as well; checking here first leaves the channel index untouched.
            if (call.HasRecordedDeparture(channel.UniqueId, channel.AdmissionMark))
                return JoinResult.Departed;

            // Every join claims before participant mutations; a precheck cannot arbitrate a racing registration.
            var claimed = index.ByChannelId.TryAdd(channel.UniqueId, call);
            if (!claimed
                && (!index.ByChannelId.TryGetValue(channel.UniqueId, out var owner) || !ReferenceEquals(owner, call)))
            {
                if (registrationJoin) LogRegistrationJoinSkipped(call.SessionId, channel.UniqueId);
                return JoinResult.Owned;
            }

            // The claim above, then the mark read below, fenced as the arrival's publish is: the removal handler either
            // finds this claim or this join finds its mark. The mark covers a removal whose own decision of this call
            // recorded nothing, such as one delivered to an attachment that is no longer the active one.
            Interlocked.MemoryBarrier();
            if (channel.IsRemovalHandled(_engineMark))
            {
                if (claimed) index.ByChannelId.TryRemove(new KeyValuePair<string, CallSession>(channel.UniqueId, call));
                return JoinResult.Departed;
            }

            if (FindPresentParticipant(call, channel.UniqueId) is not null)
            {
                call.SetParticipantMark(channel.UniqueId, channel.AdmissionMark);
                return JoinResult.Joined;
            }

            call.SetParticipantMark(channel.UniqueId, channel.AdmissionMark);
            // A leg the engine did not watch arrive: the call is no longer seen whole.
            if (channel.AdmittedFromSnapshot || !oracle.HasBeenInstalled || registrationJoin)
                call.CallerCauseProof = null;
            // A leg of a call that still holds its proof: an originate's dial to it breaks the proof, so Live is asked
            // for it (OnNoCallerDialBegan). A dial to a leg of any other call changes nothing and is not asked for.
            if (call.CallerCauseProof is not null)
                oracle.Server.Channels.ArmNoCallerDialNotice(channel);

            var role = SessionCorrelator.InferRole(channel.Name, call.Participants.Count);
            call.AddParticipant(new SessionParticipant
            {
                UniqueId = channel.UniqueId,
                Channel = channel.Name,
                Technology = SessionCorrelator.ExtractTechnology(channel.Name),
                Role = role,
                CallerIdNum = channel.CallerIdNum,
                CallerIdName = channel.CallerIdName,
                JoinedAt = DateTimeOffset.UtcNow
            });
            call.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                CallSessionEventType.ParticipantJoined, channel.Name, null, role.ToString()));
            if (channel.AdmittedFromSnapshot)
                RaiseToReportedState(call, channel, ReportedSessionState(channel.AdmittedState));
        }

        _ = PersistAsync(call);
        return JoinResult.Joined;
    }

    /// <summary>
    /// Raises <paramref name="call"/> to the state a snapshot reported for <paramref name="channel"/>, a leg that
    /// joins it from that snapshot as a new participant, when that state is further along and the call is still
    /// created or ringing (<see cref="CallSession.TryRaiseToReportedState"/>), however the call was opened. Records
    /// where the state came from in the audit trail, as the opening does. Nothing is published and no time is
    /// stamped: the state was reported, not observed. Called under the call's lock, only after the leg was added.
    /// </summary>
    private static void RaiseToReportedState(CallSession call, AsteriskChannel channel, CallSessionState? reported)
    {
        if (reported is not { } state || !call.TryRaiseToReportedState(state))
            return;

        call.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
            state is CallSessionState.Connected ? CallSessionEventType.Connected : CallSessionEventType.Ringing,
            channel.Name, null, OriginReload));
    }

    [LoggerMessage(EventId = 19, EventName = nameof(LogStaleJoinRefused), Level = LogLevel.Debug,
        Message = "Server {ServerId} channel {ChannelId} arrived from attachment generation {DeliveryGeneration}, "
            + "older than its call's generation {CallGeneration}; stale join refused")]
    private partial void LogStaleJoinRefused(string serverId, string channelId, long deliveryGeneration, long callGeneration);

    /// <summary>
    /// The metadata key under which the SDK records how a session ended when it did <em>not</em>
    /// observe the ending. The SDK writes two values under it: <see cref="EndingProvenanceReload"/>, and
    /// <see cref="EndingProvenanceExpired"/> on a store's record that no process kept alive. A
    /// session that a version before 2.7.0 ended from its reconciliation sweep, read back from a store,
    /// may carry <c>"orphaned"</c> under the same key; the SDK no longer writes that value.
    /// </summary>
    internal const string EndingProvenanceKey = "cause";

    /// <summary>
    /// The value <see cref="EndingProvenanceKey"/> carries on a stored record that a session store ended
    /// because the process that held its call stopped refreshing it (<see cref="CallSession.TryEndUntracked"/>).
    /// Nothing observed the call's ending: the record only says no process vouched for it any more.
    /// </summary>
    internal const string EndingProvenanceExpired = "expired";

    /// <summary>
    /// The value <see cref="EndingProvenanceKey"/> carries when a completed state reload proved the
    /// call's channels gone. A consumer reads it as positive evidence that the SDK did not observe the
    /// call's ending: the last departure it knows of was learned from a snapshot, not from a <c>Hangup</c> —
    /// never by noticing that <c>HangupCause</c> is null. A connected call whose caller's own hang-up was observed while
    /// it waited in a queue carries it with that caller's cause when a reload then proves its remaining legs gone.
    /// </summary>
    private const string EndingProvenanceReload = "reload";

    /// <summary>
    /// Ends the session a departing channel belongs to.
    /// <para>
    /// A removal arrives by one of two routes, and they carry different knowledge.
    /// <c>ChannelManager.OnHangup</c> observed Asterisk's <c>Hangup</c> and put its cause on the
    /// channel. <c>ChannelManager.ReconcileWithSnapshot</c> observed only that a completed reload
    /// no longer lists the channel: no hangup was seen, no cause exists, and
    /// <see cref="AsteriskChannel.HangupCause"/> still holds its non-nullable default
    /// <c>NotDefined</c> — cause zero. Reading that default here would invent a cause, and
    /// <c>NotDefined</c> is not neutral downstream: a classifier that treats anything other than
    /// <c>NormalClearing</c> as abnormal reads every reconnect-lost call as an abnormal hangup and
    /// acts on it. So a reload-produced ending carries no cause at all and is marked instead.
    /// </para>
    /// </summary>
    private void OnChannelRemoved(AsteriskChannel channel, string serverId, ServerIndex index, ServerSubscriptions source)
    {
        // First, before any index read: this instance's removal has reached this engine, which will never see it
        // again. An arrival of the same instance the outbox raises later (its turn wait ran out behind a subscriber
        // holding the arrival) reads this mark after publishing and withdraws, or refuses its join. The write is a full
        // fence, so the index reads below cannot be satisfied before it is visible: either this handler finds what
        // that arrival published, or the arrival finds the mark.
        channel.MarkRemovalHandled(_engineMark);
        Step(HandlerStep.RemovalMarked, serverId, channel.UniqueId);

        index.ByChannelId.TryGetValue(channel.UniqueId, out var byChannel);
        if (byChannel is not null)
        {
            Step(HandlerStep.RemovalFound, serverId, channel.UniqueId);
            DecideCall(byChannel, channel, source: source, sourceId: serverId);
        }
        // A snoop never joins a call, so its departure decides none by linkedid: without this, the half below would
        // record it on a live call whose linkedid it carries. The by-channel half above still runs, so a session that
        // does hold a snoop by its channel id (one an earlier version wrote to a store and a host restored) still
        // ends when the snoop hangs up.
        if (SessionCorrelator.IsSnoopChannel(channel.Name)) return;
        var key = string.IsNullOrEmpty(channel.LinkedId) ? channel.UniqueId : channel.LinkedId;
        if (index.ByLinkedId.TryGetValue(key, out var byLinked)
            && !ReferenceEquals(byLinked, byChannel)) DecideCall(byLinked, channel, source: source, sourceId: serverId);
    }

    private static bool IsPendingDecision(CallSession call, ServerSubscriptions attachment) =>
        call.Unverified || call.AttachmentGeneration < attachment.Generation;

    /// <summary>The common pending test, confirmed under the call's lock.</summary>
    internal bool IsPendingDecision(CallSession call)
    {
        lock (call.SyncRoot)
            return IsHeld(call) && !HasEnded(call) && !call.EndingDelivered
                && _serverSubs.TryGetValue(call.ServerId, out var attachment)
                && IsPendingDecision(call, attachment);
    }

    /// <summary>
    /// Reads this call's sweep scope and pending state under its lock. A detached latest attachment establishes
    /// historical ownership for legacy counting only; it never supplies an installed decision oracle.
    /// </summary>
    internal bool TryGetSweepState(CallSession call, VerbaraServer expectedServer, bool allowUnknownId, out bool pending, out bool attached)
    {
        lock (call.SyncRoot)
        {
            pending = false;
            attached = false;
            if (!IsHeld(call) || HasEnded(call) || call.EndingDelivered) return false;
            if (_serverSubs.TryGetValue(call.ServerId, out var installed))
            {
                if (!MatchesSweepInstance(installed, expectedServer)) return false;
                attached = true;
                pending = IsPendingDecision(call, installed);
                return true;
            }
            if (_serverIndexes.TryGetValue(call.ServerId, out var index)
                && Volatile.Read(ref index.LatestAttachment) is { } latest)
                return MatchesSweepInstance(latest, expectedServer);
            // An explicit pool id can retain its old count without inventing an instance oracle. The single DI
            // server cannot claim a never-attached id merely because it is the server passed to that service.
            return allowUnknownId;
        }
    }

    // Reject another instance before taking its calls' locks; positive matches are checked again under the lock.
    internal bool IsSweepServer(string serverId, VerbaraServer expectedServer, bool allowUnknownId)
    {
        if (_serverSubs.TryGetValue(serverId, out var attached)) return MatchesSweepInstance(attached, expectedServer);
        if (_serverIndexes.TryGetValue(serverId, out var index)
            && Volatile.Read(ref index.LatestAttachment) is { } latest) return MatchesSweepInstance(latest, expectedServer);
        return allowUnknownId;
    }

    private static bool MatchesSweepInstance(ServerSubscriptions attachment, VerbaraServer expectedServer) =>
        ReferenceEquals(attachment.Server, expectedServer);

    private static void ApplyPendingDemotion(CallSession call, ServerSubscriptions oracle)
    {
        if (call.AttachmentGeneration >= oracle.Generation) return;
        call.Unverified = true;
        call.ClearRecordedDepartures();
        call.LastDeparture = null;
        // The caller's own hang-up cause stays: it is what Asterisk reported on a channel that has hung up, which a
        // lost event cannot undo. It is forgotten only if the caller's channel is admitted alive again.
        call.ClearParticipantMarks();
        call.AttachmentGeneration = oracle.Generation;
    }

    internal void DecideCompleteTable(string serverId, VerbaraServer? expectedServer = null)
    {
        if (!_serverSubs.TryGetValue(serverId, out var subs)
            || (expectedServer is not null && !ReferenceEquals(expectedServer, subs.Server))
            || !subs.Server.ChannelTableCovered) return;
        DecideCompleteTable(serverId, subs);
    }

    private void DecideCompleteTable(string serverId, ServerSubscriptions attachment, bool bounded = false)
    {
        foreach (var call in _sessions.Values)
        {
            if (!string.Equals(call.ServerId, serverId, StringComparison.Ordinal)
                || !IsHeld(call) || HasEnded(call) || call.EndingDelivered
                || !IsPendingDecision(call, attachment)) continue;
            DecideCall(call, expected: attachment, bounded: bounded);
        }
    }

    [LoggerMessage(EventId = 14, EventName = nameof(LogAttachLockExpired), Level = LogLevel.Error,
        Message = "Attaching server {ServerId} could not obtain call {SessionId}'s lock within the walk limit; "
            + "the call remains pending for the next decision")]
    private partial void LogAttachLockExpired(string serverId, string sessionId);

    private static SessionParticipant? FindPresentParticipant(CallSession call, string uniqueId)
    {
        var participants = call.ParticipantStorage;
        for (var i = 0; i < participants.Count; i++)
        {
            var participant = participants[i];
            if (participant.UniqueId == uniqueId && !participant.LeftAt.HasValue) return participant;
        }
        return null;
    }

    private static bool HasPresentParticipant(CallSession call)
    {
        var participants = call.ParticipantStorage;
        for (var i = 0; i < participants.Count; i++)
            if (!participants[i].LeftAt.HasValue) return true;
        return false;
    }

    private void DecideCall(CallSession call, AsteriskChannel? departure = null, ServerSubscriptions? expected = null, ServerSubscriptions? source = null, string? sourceId = null, bool bounded = false)
    {
        if (bounded)
        {
            if (!call.SyncRoot.TryEnter(WalkLockBound))
            {
                if (IsHeld(call) && !HasEnded(call) && !call.EndingDelivered
                    && expected is not null && IsPendingDecision(call, expected)
                    && _serverSubs.TryGetValue(call.ServerId, out var stillAttached)
                    && ReferenceEquals(stillAttached, expected))
                    LogAttachLockExpired(call.ServerId, call.SessionId);
                return;
            }
        }
        else call.SyncRoot.Enter();
        try
        {
            if (!IsHeld(call) || HasEnded(call) || call.EndingDelivered) return;
            var index = IndexOf(call.ServerId);
            ServerSubscriptions subs;
            bool installed;
            if (source is not null)
            {
                if (sourceId != call.ServerId) return;
                if (_serverSubs.TryGetValue(call.ServerId, out var active))
                {
                    if (!ReferenceEquals(active, source)) return;
                    installed = true;
                }
                else
                {
                    if (!source.HasBeenInstalled
                        || !ReferenceEquals(Volatile.Read(ref index.LatestAttachment), source)) return;
                    installed = false;
                }
                subs = source;
            }
            else
            {
                if (!_serverSubs.TryGetValue(call.ServerId, out var attached)) return;
                subs = attached;
                installed = true;
            }
            if (expected is not null && !ReferenceEquals(expected, subs)) return;
            Step(HandlerStep.DecisionOracleCaptured, call.ServerId, call.SessionId);
            if (installed) ApplyPendingDemotion(call, subs);
            if (source is null && !IsPendingDecision(call, subs)) return;
            var table = subs.Server.Channels;
            var complete = subs.Server.ChannelTableCovered;
            var changed = false;
            string? removedDepartureId = null;
            string? heldDepartureId = null;
            var heldDepartedAt = default(DateTimeOffset);
            if (complete)
            {
                var participants = call.ParticipantStorage;
                for (var i = 0; i < participants.Count; i++)
                {
                    var participant = participants[i];
                    if (participant.LeftAt.HasValue) continue;
                    var held = table.GetByUniqueId(participant.UniqueId) is not null;
                    var departing = table.IsDeparting(participant.UniqueId);
                    if (departing) participant.FoundDeparting = true;
                    if (held || departing) continue;
                    changed = true;
                    participant.LeftAt = DateTimeOffset.UtcNow;
                    participant.HangupCause = null;
                    call.RecordDeparture(participant.UniqueId, call.GetParticipantMark(participant.UniqueId));
                    // A leg a decision found being removed left the table before every departure recorded since, so
                    // its retirement is ordered before them. One the table never held nor was found removing — its
                    // Newchannel refused by the connection — is the last departure the call knows of: nothing proves
                    // it left before the departures already recorded.
                    if (participant.FoundDeparting) call.LastDeparture ??= (true, null);
                    else call.LastDeparture = (true, null);
                    call.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow, CallSessionEventType.ParticipantLeft,
                        participant.Channel, null, EndingProvenanceReload));
                    index.ByChannelId.TryRemove(new KeyValuePair<string, CallSession>(participant.UniqueId, call));
                }
            }
            if (departure is not null)
            {
                if (call.RecordDeparture(departure.UniqueId, departure.AdmissionMark))
                {
                    changed = true;
                    var departedAt = DateTimeOffset.UtcNow;
                    if (call.IsHeldChannel(departure.UniqueId))
                    {
                        heldDepartureId = departure.UniqueId;
                        heldDepartedAt = departedAt;
                    }
                    var participant = FindPresentParticipant(call, departure.UniqueId);
                    if (participant is not null && call.GetParticipantMark(participant.UniqueId) <= departure.AdmissionMark)
                    {
                        participant.LeftAt = departedAt;
                        participant.HangupCause = departure.RemovedByReload ? null : departure.HangupCause;
                    }
                    call.LastDeparture = (departure.RemovedByReload, departure.RemovedByReload ? null : departure.HangupCause);
                    if (!departure.RemovedByReload)
                        call.RecordCallerHangup(departure.UniqueId, departure.HangupCause);
                    if (call.CallerCauseProof is not null
                        && string.Equals(departure.UniqueId, call.LinkedId, StringComparison.Ordinal)
                        && WentOnWithoutCaller(call, subs.Server, departure.UniqueId))
                        call.CallerCauseProof = null;
                    call.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow, CallSessionEventType.ParticipantLeft,
                        departure.Name, null, departure.RemovedByReload ? EndingProvenanceReload : departure.HangupCause.ToString()));
                }
                if (call.GetParticipantMark(departure.UniqueId) <= departure.AdmissionMark
                    && index.ByChannelId.TryRemove(new KeyValuePair<string, CallSession>(departure.UniqueId, call)))
                    removedDepartureId = departure.UniqueId;
            }
            // Read the same immutable linked-channel snapshot and predicate without per-departure iterators/delegates.
            // Check present rows after recording this decision's departure, including rows under another linkedid.
            var presentDeparting = false;
            if (complete && call.Unverified)
            {
                var participants = call.ParticipantStorage;
                for (var i = 0; i < participants.Count; i++)
                {
                    var participant = participants[i];
                    if (participant.LeftAt.HasValue) continue;
                    var held = table.GetByUniqueId(participant.UniqueId);
                    var departing = table.IsDeparting(participant.UniqueId);
                    var mark = call.GetParticipantMark(participant.UniqueId);
                    // A held current incarnation is distinct from an older same-id departure still being delivered.
                    if (held is not null && held.AdmissionMark == mark && !ChannelManager.IsDeparting(held)) continue;
                    if (departing && !call.HasRecordedDeparture(participant.UniqueId, mark)) presentDeparting = true;
                }
            }
            var channels = table.ChannelsOfLinkedId(call.LinkedId);
            var remaining = false;
            var allRemainingPresent = true;
            var departingUnrecorded = false;
            for (var i = 0; i < channels.Length; i++)
            {
                var channel = channels[i];
                // A snoop carrying this linkedid is a tap on the call, not one of its channels, and its own hangup no
                // longer decides by linkedid: counting it here would keep the call open after its real legs leave.
                // One the call holds as a participant (restored from an earlier version) is still counted above.
                if (SessionCorrelator.IsSnoopChannel(channel.Name)) continue;
                if (ChannelManager.IsDeparting(channel))
                {
                    if (call.HasRecordedDeparture(channel.UniqueId, channel.AdmissionMark)) continue;
                    departingUnrecorded = true;
                }
                remaining = true;
                if (complete && call.Unverified && FindPresentParticipant(call, channel.UniqueId) is null)
                    allRemainingPresent = false;
            }
            if (!HasPresentParticipant(call) && !remaining && (complete || !call.Unverified || !installed))
            {
                var provenance = call.LastDeparture ?? (Reload: true, Cause: (HangupCause?)null);
                FinishCall(call, provenance.Reload, provenance.Cause, removedDepartureId, subs);
                call.ClearRecordedDepartures();
            }
            else if (complete && call.Unverified && allRemainingPresent && !presentDeparting && !departingUnrecorded)
                call.Unverified = false;
            // A held channel that departs while the call goes on ends its own hold at its departure: Asterisk sends no
            // end of hold for it (none before or after its Hangup in any recorded capture), and the call's other
            // channels may talk on for minutes, as after an attended transfer whose transferer held the call. The call
            // keeps its state. A call that ended in this decision had every running hold stopped at its ending.
            if (heldDepartureId is not null && !HasEnded(call))
                call.EndHoldOfDeparted(heldDepartureId, heldDepartedAt);
            if (changed && !HasEnded(call)) _ = PersistAsync(call);
        }
        finally { call.SyncRoot.Exit(); }
    }

    private void FinishCall(CallSession session, bool byReload, HangupCause? observedCause, string? removedDepartureId,
        ServerSubscriptions attachment)
    {
        var index = IndexOf(session.ServerId);
        var participants = session.ParticipantStorage;
        // A successful identity removal just above cannot regain this call while its lock is held:
        // every admission/registration claim for this call takes that same lock. Other keys keep identity removal.
        for (var i = 0; i < participants.Count; i++)
            if (!string.Equals(participants[i].UniqueId, removedDepartureId, StringComparison.Ordinal))
                index.ByChannelId.TryRemove(new KeyValuePair<string, CallSession>(participants[i].UniqueId, session));
        // A call that was connected and is over while it waits in a later queue ends on its caller's own cause, the
        // cause of the channel that waits there, never on the last departure's: app_queue may hang up a member leg
        // that was still ringing (no cause) just after the caller, in either order, and that leg decides nothing. That holds when a reload proves the remaining legs gone
        // after the caller's own hang-up was observed: only a call whose caller's hang-up was not observed ends by the
        // reload, with no cause. Every other call keeps the last departure's cause. Which cause decides the ending does
        // not change how its last departure was learned: a reload that proved the remaining legs gone still marks it.
        // A call back in transferring after a queue visit that ended unanswered, and that nobody has answered since,
        // ends the same way: the channel that waited in the queue is still the one waiting.
        var endsWhileWaiting = session.EndsOnWaitingCallersCause;
        if (endsWhileWaiting && session.CallerHangupCause is { } callersOwn)
        {
            if (byReload)
                session.SetMetadata(EndingProvenanceKey, EndingProvenanceReload);
            observedCause = callersOwn;
            byReload = false;
        }
        else if (!byReload && session.HasBeenConnected
            && session.CallerHangupCause is { } callerCause and not HangupCause.NotDefined
            && CallerCauseDecides(session, attachment))
        {
            // A connected inbound call the engine saw whole ends on its caller's own cause, whichever leg Asterisk
            // reports leaving last: 16 completes it and any other defined cause fails it. A caller cause of 0 decides
            // nothing, and every call without the proof keeps the previous rule (the last departure's cause).
            observedCause = callerCause;
        }
        session.HangupCause = observedCause;

        if (byReload)
        {
            // Marked on the session, which is what a consumer can reach from the SessionId
            // on CallEndedEvent. The event carries the state the call ended in, not how its
            // ending was learned.
            session.SetMetadata(EndingProvenanceKey, EndingProvenanceReload);

            // No cause exists, so the outcome follows from what the session already was: a
            // call that was up really took place and is over; one that never connected
            // never became a call. A call is up when it connected, and also when the SDK
            // observed its answer while it was still in its initial state, with no dial or
            // queue reaching it (an IVR, an originate answered with no dial onward): that one
            // ends completed from its observed answer. Transferring is deliberately absent —
            // it has no valid transition to Completed — and falls to the Failed arm below, unless
            // it is back there after a queue visit that ended unanswered and nobody has answered
            // it since: that one ends completed, as a connected call waiting in a queue does.
            if (!session.TryCompleteAnsweredInInitialState(OnlyThePbxAnswered(session, attachment))
                && !session.TryCompleteConnectedWhileWaiting())
            {
                var reloadTarget = session.State is CallSessionState.Connected
                    or CallSessionState.OnHold or CallSessionState.Conference
                    ? CallSessionState.Completed
                    : CallSessionState.Failed;

                if (!session.TryTransition(reloadTarget))
                    session.TryTransition(CallSessionState.Failed);
            }

            LogEndedByReload(session.SessionId, session.LinkedId, session.State);
        }
        else
        {
            var targetState = observedCause == HangupCause.NormalClearing
                ? CallSessionState.Completed
                : CallSessionState.Failed;

            // Try the natural progression if needed. A call still in its initial state ends
            // failed, unless the SDK observed its answer and it hung up with normal clearing or
            // with a cause of 0: then the dialplan answered it, no dial or queue reached it, and
            // it is a completed call. Asterisk sends 0 (not defined) on some ordinary endings, so
            // here it decides nothing and the call's own history does, as when a reload proves the
            // call gone. The cause is kept as sent, never read as normal clearing.
            if (session.State == CallSessionState.Created)
            {
                if (observedCause is not (HangupCause.NormalClearing or HangupCause.NotDefined)
                    || !session.TryCompleteAnsweredInInitialState(OnlyThePbxAnswered(session, attachment)))
                    session.TryTransition(CallSessionState.Failed);
            }
            else if (endsWhileWaiting)
            {
                // Queued and transferring end only Failed by the table; a call that was connected ends completed on a
                // normal clearing of the waiting channel.
                if (targetState != CallSessionState.Completed || !session.TryCompleteConnectedWhileWaiting())
                    session.TryTransition(CallSessionState.Failed);
            }
            else if (!session.TryTransition(targetState))
            {
                session.TryTransition(CallSessionState.Failed);
            }
        }

        OnSessionCompleted(session, attachment);
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Session {SessionId} (linked {LinkedId}) ended as {State} because a state reload "
            + "proved its channels gone; no hangup was observed, so no cause is recorded")]
    private partial void LogEndedByReload(string sessionId, string linkedId, CallSessionState state);

    private void OnChannelStateChanged(AsteriskChannel channel, string serverId, ServerIndex index,
        ServerSubscriptions attachment)
    {
        if (!index.ByChannelId.TryGetValue(channel.UniqueId, out var session)) return;

        Step(HandlerStep.StateChangeFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            var changed = false;
            switch (channel.State)
            {
                case ChannelState.Ringing or ChannelState.Ring:
                    if (session.TryTransition(CallSessionState.Ringing))
                    {
                        session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                            CallSessionEventType.Ringing, channel.Name, null, null));
                        changed = true;
                    }
                    else if (channel.State == ChannelState.Ringing)
                    {
                        // A ring observed while the call is still in its initial state (an originated
                        // leg ringing before any dial names it) is recorded, not followed: the call
                        // stays where it is. Ring is a receiving leg's arrival, not a ring.
                        var ringingAt = DateTimeOffset.UtcNow;
                        if (session.TryRecordRingInInitialState(ringingAt))
                        {
                            session.AddEvent(new CallSessionEvent(ringingAt,
                                CallSessionEventType.Ringing, channel.Name, null, null));
                            changed = true;
                        }
                    }
                    break;

                case ChannelState.Up:
                    // The PBX's own answer of the caller: recorded once, and never a connection from any state.
                    if (session.PbxAnsweredAt is null && IsPbxAnswer(session, channel.UniqueId, attachment))
                    {
                        var answeredAt = DateTimeOffset.UtcNow;
                        session.PbxAnsweredAt = answeredAt;
                        session.RecordAnswerInInitialState(answeredAt);
                        changed = true;
                        break;
                    }

                    // A queued call waits on app_queue: a member's leg that answers, carrying the
                    // caller's linked id, is not the queue connecting it. Only app_queue's own report
                    // does that (OnQueueCallerConnected, OnAgentConnected).
                    // A left-alone call's own answer is the dialplan's: nobody is with the caller.
                    if (session.State is CallSessionState.Queued or CallSessionState.LeftAlone)
                        break;

                    // A never-connected call back from an unanswered visit (and dialing or ringing): the waiting
                    // channel's own answer is the dialplan's, not someone answering it, and no answer in the initial
                    // state either, since the call entered a queue.
                    if (session.IsUnansweredWaitingCallersOwnReport(channel.UniqueId))
                        break;

                    if (EnterConnected(session) is { } answeredFrom)
                    {
                        RecordConnectionMember(session, answeredFrom, agentId: null, memberInterface: null);
                        session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                            CallSessionEventType.Connected, channel.Name, null, null));
                        PublishConnected(session, answeredFrom, agentId: null, memberInterface: null, attachment);
                        changed = true;
                    }
                    else
                    {
                        // The answer of a call still in its initial state (an IVR, an originate
                        // answered with no dial onward) moves nothing: it is recorded, and read only
                        // when the call ends. Nothing is published or counted here; it is saved, as the
                        // stored record keeps it.
                        var answered = session.AnsweredInInitialStateAt is null;
                        session.RecordAnswerInInitialState(DateTimeOffset.UtcNow);
                        changed |= answered && session.AnsweredInInitialStateAt is not null;
                    }
                    break;
            }

            if (changed)
                _ = PersistAsync(session);
        }
    }

    private void OnChannelHeld(AsteriskChannel channel, string serverId, ServerIndex index, ServerSubscriptions attachment)
    {
        if (!index.ByChannelId.TryGetValue(channel.UniqueId, out var session)) return;

        Step(HandlerStep.HoldFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            var returned = ReturnFromUnansweredVisit(session, channel.UniqueId);
            if (session.IsHoldRunning)
            {
                // A second channel of the call is put on hold while a hold runs: it joins the running hold, which it
                // neither restarts nor announces again, and the call keeps its state.
                session.StartHold(channel.UniqueId);
                _ = PersistAsync(session);
            }
            else if (session.State == CallSessionState.LeftAlone)
            {
                // A hold while left alone moves no state and publishes nothing; its time counts.
                session.StartHold(channel.UniqueId);
                _ = PersistAsync(session);
            }
            else if (session.State == CallSessionState.OnHold)
            {
                // A call still on hold whose hold clock stopped (its held channel hung up while the call went on, or a
                // record restored with none running): the new hold counts, and the call, already on hold, publishes
                // nothing.
                session.StartHold(channel.UniqueId);
                _ = PersistAsync(session);
            }
            else if (session.TryTransition(CallSessionState.OnHold))
            {
                session.StartHold(channel.UniqueId);
                session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                    CallSessionEventType.Hold, channel.Name, null, channel.HoldMusicClass));
                Publish(new CallHeldEvent(session.SessionId, session.ServerId, DateTimeOffset.UtcNow), attachment);
                _ = PersistAsync(session);
            }
            else if (returned)
                _ = PersistAsync(session);
        }
    }

    private void OnChannelUnheld(AsteriskChannel channel, string serverId, ServerIndex index, ServerSubscriptions attachment)
    {
        if (!index.ByChannelId.TryGetValue(channel.UniqueId, out var session)) return;

        Step(HandlerStep.UnholdFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            var returned = ReturnFromUnansweredVisit(session, channel.UniqueId);

            // An unhold ends only the hold of a channel that is held: Asterisk also reports one when a channel enters a
            // bridge, with no hold before it, and that one ends nothing. The call's hold clock stops at the end of hold
            // of its last held channel, and only then does a call on hold resume, with one call-resumed event; an end
            // of hold while another channel of the call is still held moves and publishes nothing. From any other
            // state it is no answer either (a connection is made only by an answer, a dial outcome, a bridge entry or
            // app_queue): a held call that left on-hold meanwhile (a blind transfer of it) only stops counting.
            // A call on hold whose hold clock stopped at its held channel's hang-up while the call went on is resumed only
            // by a held channel's end of hold (one held since): an unhold from a channel that was never held, such as
            // the one Asterisk reports for a channel entering a bridge, ends nothing. A call on hold with no hold clock
            // running for another reason (a record restored with none) resumes on any end of hold, as before.
            var noHoldToEnd = !session.IsHoldRunning && !session.HoldEndedAtDeparture;
            var wasHeld = session.IsHeldChannel(channel.UniqueId);
            var holdOver = session.EndHoldOf(channel.UniqueId) || noHoldToEnd;
            if (holdOver && session.State == CallSessionState.OnHold && session.TryTransition(CallSessionState.Connected))
            {
                session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                    CallSessionEventType.Unhold, channel.Name, null, null));
                Publish(new CallResumedEvent(session.SessionId, session.ServerId, DateTimeOffset.UtcNow), attachment);
                _ = PersistAsync(session);
            }
            else if (wasHeld || returned)
                _ = PersistAsync(session);
        }
    }

    private void OnBridgeChannelEntered(AsteriskBridge bridge, string uniqueId, string serverId, ServerIndex index,
        ServerSubscriptions attachment)
    {
        if (!index.ByChannelId.TryGetValue(uniqueId, out var session)) return;

        Step(HandlerStep.BridgeEntryFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session) || HasEnded(session) || session.EndingDelivered)
                return;

            if (session.BridgeId is { } previousBridge
                && !string.Equals(previousBridge, bridge.BridgeUniqueid, StringComparison.Ordinal))
            {
                index.BridgeToSession.TryRemove(
                    new KeyValuePair<string, string>(previousBridge, session.SessionId));
            }
            session.BridgeId = bridge.BridgeUniqueid;
            index.BridgeToSession[bridge.BridgeUniqueid] = session.SessionId;
            var returned = ReturnFromUnansweredVisit(session, uniqueId);
            var callers = session.IsCaller(uniqueId);
            if (callers)
            {
                ClearStepMark(session, attachment);
                NoteArrivedCallerBridged(session, uniqueId, index, attachment);
            }

            // A left-alone call is connected again only by its caller entering a bridge where someone already is; another
            // channel's entry, or the caller's into an empty bridge, leaves it alone.
            if (session.State == CallSessionState.LeftAlone && (!callers || bridge.NumChannels < 2))
            {
                _ = PersistAsync(session);
                return;
            }

            // A queued call is connected only by app_queue's report of it (OnQueueCallerConnected,
            // OnAgentConnected): a member leg can enter a bridge that app_queue never connects, as a
            // pooled agent that never acknowledges does. The bridge is still recorded above.
            if (session.State == CallSessionState.Queued)
                return;

            // A never-connected call back from an unanswered visit is not connected by its waiting channel entering a
            // bridge alone: only by the entry of another channel of the call, someone who answered, or by the caller
            // entering a bridge where someone already is, a party the manager may not index to the call (a conference,
            // a leg of another call). The bridge's count is read after this entry, which the bridge manager applied
            // before raising it, so it counts the caller and whoever was already there.
            if (session.IsUnansweredWaitingCallersOwnReport(uniqueId) && bridge.NumChannels < 2)
            {
                if (returned)
                    _ = PersistAsync(session);
                return;
            }

            if (EnterConnected(session) is { } bridgedFrom)
            {
                RecordConnectionMember(session, bridgedFrom, agentId: null, memberInterface: null);
                session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                    CallSessionEventType.Connected, null, null, $"bridge:{bridge.BridgeUniqueid}"));
                PublishConnected(session, bridgedFrom, agentId: null, memberInterface: null, attachment);
                _ = PersistAsync(session);
            }
            else if (returned)
                _ = PersistAsync(session);
        }
    }

    private void OnTransfer(BridgeTransferInfo info, string serverId, ServerIndex index, ServerSubscriptions attachment)
    {
        if (string.Equals(info.TransferType, "Attended", StringComparison.Ordinal))
            RecordAttendedTransfer(info, serverId, index, attachment);

        var session = GetByBridgeId(serverId, info.BridgeId);
        if (session is null) return;

        Step(HandlerStep.TransferFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            // One clock read, on the manager's clock, is the transfer's instant: the notification's timestamp and the
            // start the announcement of the call's return to connected waits from.
            var transferredAt = _timeProvider.GetUtcNow();
            var wasConnected = session.State == CallSessionState.Connected;
            if (session.TryTransition(CallSessionState.Transferring))
            {
                // A new transfer, not the return from an unanswered queue visit.
                session.TransferringAfterUnansweredVisit = false;
                session.TransferringAt = transferredAt;
                session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                    CallSessionEventType.Transfer, null, info.TargetChannel, info.TransferType));
                Publish(new CallTransferredEvent(session.SessionId, session.ServerId,
                    transferredAt, info.TransferType, info.TargetChannel), attachment);

                // A successful attended transfer into a bridge that already joins the call: the destination entered
                // that bridge before the transfer was reported, and nothing after the report announces a connection,
                // so the call is back in conversation now, announced once, from the transfer's own clock read.
                if (wasConnected && JoinsTheCallAlready(info, session, index, attachment.Server))
                {
                    var enteredFrom = EnterConnected(session);
                    RecordConnectionMember(session, enteredFrom, null, null);
                    PublishConnected(session, enteredFrom, null, null, attachment, transferredAt);
                }

                _ = PersistAsync(session);
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="info"/> is a successful attended transfer whose destination is a bridge the report names,
    /// holding, as the server's bridge table reads when the report is delivered, at least two channels of
    /// <paramref name="session"/>. A failed transfer, a transfer to an application, a report that names no destination,
    /// and a destination bridge holding fewer than two of the call's channels are not. Called under the session's lock.
    /// </summary>
    private static bool JoinsTheCallAlready(BridgeTransferInfo info, CallSession session, ServerIndex index,
        VerbaraServer server)
    {
        if (!string.Equals(info.TransferType, "Attended", StringComparison.Ordinal)
            || !string.Equals(info.Result, "Success", StringComparison.Ordinal)
            || !string.Equals(info.DestType, "Bridge", StringComparison.Ordinal)
            || info.DestinationBridgeId is not { } destination
            || server.Bridges.GetById(destination) is not { } bridge)
            return false;

        var ofTheCall = 0;
        foreach (var member in bridge.Channels)
        {
            if (index.ByChannelId.TryGetValue(member.Key, out var owner) && ReferenceEquals(owner, session)
                && ++ofTheCall >= 2)
                return true;
        }
        return false;
    }

    /// <summary>
    /// A caller joined <paramref name="queueName"/>, live or as a queue snapshot reports it. The call is found by the
    /// caller channel's Uniqueid, which the join and the snapshot entry carry and a channel rename does not change. An
    /// entry added through Live's public join, which carries none, is resolved through Live's channel table by the
    /// channel's current name.
    /// </summary>
    private void OnQueueCallerJoined(string queueName, AsteriskQueueEntry entry, VerbaraServer server, string serverId, ServerIndex index,
        ServerSubscriptions attachment)
    {
        var uniqueId = entry.UniqueId ?? server.Channels.GetByName(entry.Channel)?.UniqueId;
        if (uniqueId is null || !index.ByChannelId.TryGetValue(uniqueId, out var session)) return;

        Step(HandlerStep.QueueJoinFound, serverId, uniqueId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            var now = _timeProvider.GetUtcNow();
            var reportedJoin = ReportedJoin(now, entry);

            // A queue snapshot that finds the caller still waiting in the visit this manager holds open
            // reports that same visit again. Nothing is published and nothing on the session changes: the
            // visit keeps its start, and the queue's metrics count neither an abandon nor a second offer.
            if (IsHeldVisit(session, queueName, entry, reportedJoin))
                return;

            // Every other join opens a new visit, not announced and not left yet, which starts when
            // Asterisk says the caller joined: for a snapshot caller, its captured read instant minus the
            // reported wait (falling back to now when no instant is carried), and otherwise now. The one start stamps both the visit and CallQueuedEvent,
            // so the queue's metrics and the histogram measure the visit from the same moment.
            var visitStartedAt = reportedJoin ?? now;
            session.QueueName = queueName;
            session.QueueVisitAnnounced = false;
            session.QueueVisitLeft = false;
            session.QueueVisitAbandonReported = false;
            session.QueueVisitEndedUnanswered = false;
            session.AwaitingAnswerAfterUnansweredVisit = false;
            ClearStepMark(session, attachment);
            session.QueueVisitStartedAt = visitStartedAt;
            session.QueueVisitLossEpoch = entry.LossEpoch ?? server.ReadEventLossEpoch();
            session.QueueVisitJoinOrdinal = entry.JoinOrdinal;
            session.QueueVisitJoinLocation = entry.JoinLocation;
            session.OpenVisitCaller(uniqueId, entry.Channel);

            // The state a visit that ends unanswered returns the call to: the one it leaves here. A join that finds the
            // call still queued (a second queue right after an unanswered one) keeps the first visit's.
            var beforeVisit = session.State;
            if (session.TryTransition(CallSessionState.Queued))
                session.StateBeforeQueueVisit = beforeVisit;
            session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                CallSessionEventType.QueueJoined, entry.Channel, null, queueName));

            Step(HandlerStep.QueueVisitWritten, serverId, uniqueId);

            // Under the lock, so a release of the call either precedes this whole join, which then finds the call
            // no longer held, or follows its announcement: the release is the call's last notification.
            Publish(new CallQueuedEvent(session.SessionId, session.ServerId,
                visitStartedAt, queueName, entry.Position), attachment, SnapshotRowMark(entry, server));
        }

        _ = PersistAsync(session);
    }

    /// <inheritdoc/>
    internal event Action<QueueVisitSignal>? VisitLeft;

    /// <inheritdoc/>
    internal event Action<QueueVisitSignal>? VisitAbandonReported;

    /// <inheritdoc/>
    internal event Action<QueueVisitSignal>? VisitTimedOut;

    event Action<QueueVisitSignal>? IQueueVisitSource.VisitLeft
    {
        add => VisitLeft += value;
        remove => VisitLeft -= value;
    }

    event Action<QueueVisitSignal>? IQueueVisitSource.VisitAbandonReported
    {
        add => VisitAbandonReported += value;
        remove => VisitAbandonReported -= value;
    }

    event Action<QueueVisitSignal>? IQueueVisitSource.VisitTimedOut
    {
        add => VisitTimedOut += value;
        remove => VisitTimedOut -= value;
    }

    /// <summary>
    /// The caller's current queue visit, under the session's lock, when <paramref name="queueName"/> (if given) is its
    /// queue and this manager opened it: the visit's start, which names it in every signal. A session registered
    /// already in a queue carries the queue's name but no visit this manager opened, and gets <see langword="null"/>.
    /// </summary>
    private static DateTimeOffset? CurrentVisit(CallSession session, string? queueName) =>
        session.QueueName is not null
        && (queueName is null || string.Equals(session.QueueName, queueName, StringComparison.OrdinalIgnoreCase))
            ? session.QueueVisitStartedAt
            : null;

    /// <summary>
    /// Asterisk's report that the caller left a queue (<c>QueueCallerLeave</c>), read from the report itself whether or
    /// not Live's queue table still held the caller, and found by the caller's Uniqueid. When it is the queue of the
    /// call's current visit, the visit is marked left (<see cref="CallSession.QueueVisitLeft"/>, which
    /// <see cref="IsHeldVisit"/> reads) and <see cref="VisitLeft"/> is raised, once per visit: the leave ends the visit's
    /// wait in the queue's metrics. The signal carries whether app_queue reported the visit abandoned before it, and
    /// whether the SDK may have lost events since the visit opened: the event-loss epoch of the leave differs from the
    /// one recorded when the visit opened (a reconnect, or an event the AMI connection's full buffer dropped).
    /// <para>
    /// A reconnect raises no raw leave, and Live's own removals raise none either, so a caller the reload then finds still
    /// waiting keeps its visit open, which is what lets the reload recognise it. app_queue sends the leave before it
    /// connects the caller, so the mark never keeps a visit from being announced.
    /// </para>
    /// </summary>
    private void OnQueueCallerLeft(QueueCallerLeaveReport report, string serverId, ServerIndex index,
        ServerSubscriptions attachment)
    {
        if (!index.ByChannelId.TryGetValue(report.UniqueId, out var session)) return;

        Step(HandlerStep.QueueLeftFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            if (!string.Equals(session.QueueName, report.Queue, StringComparison.OrdinalIgnoreCase)
                || session.QueueVisitLeft)
            {
                return;
            }

            session.QueueVisitLeft = true;
            var mayHaveLostEvents = session.QueueVisitLossEpoch is not { } opened || opened != report.LossEpoch;

            // An abandon and then this leave, or a leave with no abandon whose dialplan location differs from the join's
            // (the exit key): the visit ended unanswered. Every answered visit leaves with its join's values, and a visit
            // whose join was not seen has none to compare, so neither is judged. Nor is the location when events may
            // have been lost since the visit opened: the caller may have left and re-joined from elsewhere unseen, and a
            // reload that finds it waiting keeps the held visit with the first join's location. The call waits in queued
            // until the next report of the channel that waited there (ReturnFromUnansweredVisit), not at this leave.
            // The key exit is the same judgement, told to the queue tracker on the leave's signal so it counts the visit
            // left by key: no abandon reported, no possible loss, and a location that differs from the join's.
            var leftByKey = session.State == CallSessionState.Queued && !session.QueueVisitAbandonReported
                && !mayHaveLostEvents && IsExitKeyLeave(session.QueueVisitJoinLocation, report.Location);
            if (session.State == CallSessionState.Queued && (session.QueueVisitAbandonReported || leftByKey))
                session.QueueVisitEndedUnanswered = true;

            // A call that was connected before is left alone at this leave, whatever state it had before the visit: its
            // caller carries on in the dialplan with nobody. A call never connected waits for its caller's next report.
            // Not when the caller's hang-up has begun: a caller that hangs up while waiting is reported abandoned and
            // leaving after its HangupRequest, and the call ends with its hang-up instead (EnterLeftAlone refuses it).
            if (!(session.QueueVisitEndedUnanswered && session.HasBeenConnected
                    && EnterLeftAlone(session, attachment, report.UniqueId)))
                _ = PersistAsync(session);

            if (CurrentVisit(session, report.Queue) is not { } visit)
                return;

            VisitLeft?.Invoke(new QueueVisitSignal(session.SessionId, session.QueueName!, visit,
                session.QueueVisitAbandonReported, mayHaveLostEvents, LeftByKey: leftByKey));
        }
    }

    /// <summary>
    /// Whether a leave with no abandon before it left by the queue's exit key: the join's and the leave's dialplan
    /// locations are both known and differ in <c>Context</c>, <c>Exten</c> or <c>Priority</c>. Asked only when the
    /// leave carries the event-loss epoch the visit opened under; across a possible loss the held join may be an
    /// earlier visit's, so the comparison says nothing.
    /// </summary>
    private static bool IsExitKeyLeave(QueueDialplanLocation? joined, QueueDialplanLocation? left) =>
        joined is not null && left is not null && joined != left;

    /// <summary>
    /// app_queue's report that it counted the caller's visit abandoned (<c>QueueCallerAbandon</c>), found by the
    /// caller's Uniqueid: the current visit, when it is in that queue and not connected, is marked abandon-reported and
    /// <see cref="VisitAbandonReported"/> is raised, once per visit.
    /// </summary>
    private void OnQueueCallerAbandonReported(string uniqueId, string queueName, string serverId, ServerIndex index)
    {
        if (!index.ByChannelId.TryGetValue(uniqueId, out var session)) return;

        Step(HandlerStep.QueueAbandonFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            if (CurrentVisit(session, queueName) is not { } visit
                || session.QueueVisitAnnounced
                || session.QueueVisitAbandonReported)
            {
                return;
            }

            session.QueueVisitAbandonReported = true;
            _ = PersistAsync(session);
            VisitAbandonReported?.Invoke(new QueueVisitSignal(session.SessionId, session.QueueName!, visit));
        }
    }

    /// <summary>
    /// app_queue's <c>QUEUESTATUS</c> on a channel, found by its Uniqueid: <c>TIMEOUT</c> on the caller of a visit the
    /// queue never connected raises <see cref="VisitTimedOut"/> for that visit. Every other value raises nothing.
    /// </summary>
    private void OnCallerQueueStatus(string uniqueId, string channel, string status, string serverId, ServerIndex index)
    {
        if (!string.Equals(status, "TIMEOUT", StringComparison.Ordinal)
            || !index.ByChannelId.TryGetValue(uniqueId, out var session))
        {
            return;
        }

        Step(HandlerStep.QueueStatusFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            if (CurrentVisit(session, queueName: null) is not { } visit || session.QueueVisitAnnounced)
                return;

            VisitTimedOut?.Invoke(new QueueVisitSignal(session.SessionId, session.QueueName!, visit));
        }
    }

    /// <summary>
    /// A load's <c>QueueStatus</c> snapshot of <paramref name="serverId"/> completed: every call of that server whose
    /// current visit is still open (not left, not connected, not ended), which joined before the snapshot was asked for
    /// and which the snapshot does not list, was no longer waiting when Asterisk answered. Its leave was never received
    /// (it fell in an outage), so the visit is marked left and <see cref="VisitLeft"/> is raised for it, as a leave
    /// after which events may have been lost. A snapshot that did not complete raises no completion, and a visit that
    /// joined after the request is not closed by it: the snapshot could not list it.
    /// </summary>
    private void OnQueueSnapshotCompleted(QueueSnapshotCompletion completion, string serverId)
    {
        foreach (var session in _sessions.Values)
        {
            lock (session.SyncRoot)
            {
                if (!IsHeld(session)
                    || session.ServerId != serverId
                    || HasEnded(session)
                    || CurrentVisit(session, queueName: null) is not { } visit
                    || session.QueueVisitLeft
                    || session.QueueVisitAnnounced
                    || completion.JoinedAfterRequest(session.QueueVisitJoinOrdinal)
                    || completion.Lists(session.QueueVisitCallerUniqueId, session.QueueVisitCallerChannel))
                {
                    continue;
                }

                session.QueueVisitLeft = true;
                VisitLeft?.Invoke(new QueueVisitSignal(session.SessionId, session.QueueName!, visit,
                    session.QueueVisitAbandonReported, EventsMayHaveBeenLost: true, LeaveMissed: true));
            }
        }
    }

    /// <summary>
    /// How far after the start of the visit this manager holds open a queue snapshot may place the caller's
    /// join and still be reporting that same visit: the last condition of <see cref="IsHeldVisit"/>.
    /// <para>
    /// The join a snapshot places is the reload instant minus the <c>Wait</c> Asterisk reports, and Asterisk
    /// counts that wait in whole seconds. For a caller that never left, the join lands within about a second
    /// of the one the manager saw, plus the difference between how long the two reports took to reach it. A
    /// re-join restarts app_queue's wait, so for a caller that left and re-joined the queue while the SDK was
    /// disconnected, the join lands well after.
    /// </para>
    /// <para>
    /// Measured on Asterisk 20.20.1, 22.9.0 and 23.4.1, with a queue that times the caller out after 4 s, plays
    /// a 2 s announcement and puts it back into the same queue, while the SDK's AMI connection was cut and
    /// restored: the join the snapshot placed was between 1.0 s before and 0.1 s after the held start for a
    /// caller that never left (120 reloads), and between 5.5 s and 18.6 s after it for one that had re-joined
    /// (360 reloads). 2 s keeps a margin of about 1.9 s on the first side, and lies 3.5 s below the shortest
    /// re-join measured. A quicker loop is still taken for the same visit: a 1 s queue timeout with no
    /// announcement re-joins about 1.0 s after the first join, on the same three versions. The value is
    /// Asterisk's rounding plus delivery delay, not a deployment choice, which is why it is not an option.
    /// </para>
    /// </summary>
    internal static readonly TimeSpan SameVisitWaitTolerance = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether a queue entry for <paramref name="queueName"/> reports the visit <paramref name="session"/>
    /// already holds open, rather than a new one. Called under the session's lock. It does only when all of
    /// these hold:
    /// <list type="number">
    /// <item>The entry came from a queue snapshot. A live join is app_queue's report that the caller has just
    /// entered the queue, and app_queue never sends one while the caller's previous visit has not left.</item>
    /// <item>It is for the visit's queue, compared as Live keys queues (ordinal, ignoring case). A report of
    /// another queue is a move this manager did not see.</item>
    /// <item>This manager saw the visit open (<see cref="CallSession.QueueVisitStartedAt"/> is set). A session
    /// restored from elsewhere names its queue, but no visit of it was counted here.</item>
    /// <item>The visit has not been announced (<see cref="CallSession.QueueVisitAnnounced"/>). A visit the
    /// queue connected is over, and a later report of the queue is the caller put back into it.</item>
    /// <item>Asterisk has not reported the caller leaving the queue since the visit opened
    /// (<see cref="CallSession.QueueVisitLeft"/>). app_queue closes every visit with that leave, so a later
    /// report is a re-join.</item>
    /// <item>The join the entry reports, <paramref name="reportedJoin"/>, is no more than
    /// <see cref="SameVisitWaitTolerance"/> after the visit's start. An entry that reports no join (no
    /// <c>Wait</c>, or a negative one) meets it.</item>
    /// </list>
    /// So a caller that left and re-joined the same queue while the SDK was disconnected, whose snapshot
    /// reports no wait or a join within the tolerance, is taken for the visit held: one visit, where Asterisk
    /// counts two and an abandon. Neither its leave nor its re-join reached the SDK.
    /// </summary>
    private static bool IsHeldVisit(CallSession session, string queueName, AsteriskQueueEntry entry,
        DateTimeOffset? reportedJoin) =>
        entry.FromSnapshot
        && string.Equals(session.QueueName, queueName, StringComparison.OrdinalIgnoreCase)
        && session.QueueVisitStartedAt is { } heldStart
        && !session.QueueVisitAnnounced
        && !session.QueueVisitLeft
        && (reportedJoin is not { } join || join - heldStart <= SameVisitWaitTolerance);

    /// <summary>
    /// When the caller joined the queue by Asterisk's own account: its captured snapshot read instant, or
    /// <paramref name="now"/> for callers without one, minus the wait a queue snapshot reports for the caller
    /// (<c>QueueEntry</c>'s <c>Wait</c>, which Asterisk counts in whole seconds, so within about a second of
    /// the true join).
    /// <para>
    /// <c>null</c> when the entry reports no such wait: a live join, which Asterisk sends as the caller
    /// joins; a snapshot entry with no <c>Wait</c>; a negative one, which Asterisk does not send; and one
    /// reaching back before the earliest instant a <see cref="DateTimeOffset"/> can hold, which Asterisk
    /// cannot have measured either, and which would otherwise fail the whole reload on this one entry.
    /// </para>
    /// </summary>
    private static DateTimeOffset? ReportedJoin(DateTimeOffset now, AsteriskQueueEntry entry)
    {
        var reportedAt = entry.SnapshotReadAt ?? now;
        return entry is { FromSnapshot: true, ReportedWaitSeconds: long waitSeconds and >= 0 }
            && waitSeconds <= reportedAt.UtcTicks / TimeSpan.TicksPerSecond
                ? reportedAt - TimeSpan.FromSeconds(waitSeconds)
                : null;
    }

    /// <summary>
    /// A report of channel <paramref name="uniqueId"/> of <paramref name="session"/>: a hold or its end, a dial it
    /// begins or that dial's outcome, or its entry into a bridge. When the call waits in
    /// <see cref="CallSessionState.Queued"/> after a visit that ended unanswered (an abandon and then the leave) and the
    /// channel is the one that waited there, this is the call's next report: the call returns, silently, to the state it
    /// had before the visit (<see cref="CallSession.TryReturnFromUnansweredVisit"/>), and the report is then handled
    /// there. A report of any other channel of the call (a member's leg, even after the abandon), the caller's own
    /// dialplan and variable reports, and the queue's own frames return nothing; the caller's hang-up ends the call from
    /// queued. Returns whether the call returned. Called under the session's lock.
    /// </summary>
    private static bool ReturnFromUnansweredVisit(CallSession session, string uniqueId) =>
        session.TryReturnFromUnansweredVisit(uniqueId);

    /// <summary>
    /// Moves <paramref name="session"/> into <see cref="CallSessionState.Connected"/> through the transition table and
    /// returns the state it left, or <see langword="null"/> when the table refused the move (the call is already
    /// connected, or in a state that cannot reach it) and nothing changed. What it returns is the one thing
    /// <see cref="PublishConnected"/> decides on. Called under the session's lock.
    /// </summary>
    private static CallSessionState? EnterConnected(CallSession session)
    {
        var from = session.State;
        return session.TryTransition(CallSessionState.Connected) ? from : null;
    }

    /// <summary>
    /// Whether a move into <see cref="CallSessionState.Connected"/> that left <paramref name="enteredFrom"/>, what
    /// <see cref="EnterConnected"/> returned, makes a connection: it left <see cref="CallSessionState.Dialing"/>,
    /// <see cref="CallSessionState.Ringing"/>, <see cref="CallSessionState.Queued"/> or
    /// <see cref="CallSessionState.Transferring"/>. A refused move, and a return from
    /// <see cref="CallSessionState.OnHold"/> or <see cref="CallSessionState.Conference"/>, make none.
    /// </summary>
    private static bool MakesConnection(CallSessionState? enteredFrom) =>
        enteredFrom is CallSessionState.Dialing or CallSessionState.Ringing or CallSessionState.Queued
            or CallSessionState.Transferring or CallSessionState.LeftAlone;

    /// <summary>
    /// Records, for a move that makes a connection (<see cref="MakesConnection"/>), the agent and the member interface
    /// the connect that made it reported, as the call's <see cref="CallSession.AgentId"/> and
    /// <see cref="CallSession.AgentInterface"/>, each <see langword="null"/> when that connect reported none (a leg's
    /// answer, a dial outcome, a bridge entry, or app_queue's report, which names no agent). It replaces an earlier
    /// connection's; a move that makes no connection changes neither. Called under the session's lock, before the
    /// connection is announced.
    /// </summary>
    private static void RecordConnectionMember(CallSession session, CallSessionState? enteredFrom, string? agentId,
        string? memberInterface)
    {
        if (!MakesConnection(enteredFrom))
            return;

        session.AgentId = agentId;
        session.AgentInterface = memberInterface;
    }

    /// <summary>
    /// The one place a <see cref="CallConnectedEvent"/> is published. It publishes exactly when
    /// <paramref name="enteredFrom"/>, what <see cref="EnterConnected"/> returned, says the call has just entered
    /// <see cref="CallSessionState.Connected"/> from <see cref="CallSessionState.Dialing"/>,
    /// <see cref="CallSessionState.Ringing"/>, <see cref="CallSessionState.Queued"/> or
    /// <see cref="CallSessionState.Transferring"/>, whichever report made the move: a leg's answer, a dial outcome, a
    /// bridge entry, a known agent's connect or app_queue's report. It publishes nothing for a refused move (a report
    /// that finds the call already connected), nor for a return from <see cref="CallSessionState.OnHold"/> or
    /// <see cref="CallSessionState.Conference"/>; a call a reload or an admission opens connected, and the answer of a
    /// call still in its initial state, make no move at all. Called under the session's lock.
    /// <para>
    /// One clock read, on the manager's clock, is both the event's timestamp and, for the call's first announcement,
    /// <see cref="CallSession.ConnectedAt"/>, set here and nowhere else on a transition, so a subscriber always finds the
    /// call connected and its connected time set; a caller that already read the clock for the report that made the
    /// move (a transfer's return) passes that reading as <paramref name="at"/>. For a connection that answers a queue visit (the move came from
    /// <see cref="CallSessionState.Queued"/>) it also records the visit's wait in the queue wait-time histogram
    /// (<c>sessions.wait_time</c>), from the visit's start (<see cref="CallSession.QueueVisitStartedAt"/>) to this
    /// connection, falling back to the call's wait since it was created for a visit the manager never saw open; a wait
    /// of zero is a sample, a negative one, from a clock stepping back, is dropped.
    /// </para>
    /// <para>
    /// The event describes its own connection. Its <see cref="CallConnectedEvent.WaitTime"/> runs to this connection
    /// from the visit's start for a connection from <see cref="CallSessionState.Queued"/>, from the call's creation
    /// (<see cref="CallSession.CreatedAt"/>) for one from <see cref="CallSessionState.Dialing"/> or
    /// <see cref="CallSessionState.Ringing"/>, which is always the call's first, and from the instant the call last
    /// became transferring (<see cref="CallSession.TransferringAt"/>) for one from
    /// <see cref="CallSessionState.Transferring"/>; it is zero when that start is unknown. Its
    /// <see cref="CallConnectedEvent.QueueName"/> is the visit's queue only for a connection from
    /// <see cref="CallSessionState.Queued"/>. Its <see cref="CallConnectedEvent.AgentId"/> and
    /// <see cref="CallConnectedEvent.AgentInterface"/> are <paramref name="agentId"/> and
    /// <paramref name="memberInterface"/>, which each caller takes from the connect that moved the call, and passes
    /// as <see langword="null"/> for a connection a leg's answer, a dial outcome or a bridge entry made.
    /// </para>
    /// </summary>
    private void PublishConnected(CallSession session, CallSessionState? enteredFrom, string? agentId,
        string? memberInterface, ServerSubscriptions attachment, DateTimeOffset? at = null)
    {
        if (!MakesConnection(enteredFrom))
            return;

        var connectedAt = at ?? _timeProvider.GetUtcNow();
        session.ConnectedAt ??= connectedAt;
        session.TransferringAfterUnansweredVisit = false;
        session.AwaitingAnswerAfterUnansweredVisit = false;
        var answersAVisit = enteredFrom is CallSessionState.Queued;
        DateTimeOffset? waitedFrom = enteredFrom switch
        {
            CallSessionState.Queued => session.QueueVisitStartedAt,
            CallSessionState.Transferring => session.TransferringAt,
            CallSessionState.LeftAlone => session.LeftAloneAt,
            _ => session.CreatedAt,
        };
        var wait = waitedFrom is { } start ? connectedAt - start : TimeSpan.Zero;
        Publish(new CallConnectedEvent(session.SessionId, session.ServerId, connectedAt, agentId,
            answersAVisit ? session.QueueName : null, wait) { AgentInterface = memberInterface }, attachment);

        if (!answersAVisit)
            return;

        var visitWait = session.QueueVisitStartedAt is not null ? wait : session.WaitTime ?? TimeSpan.Zero;
        if (visitWait >= TimeSpan.Zero)
            SessionMetrics.WaitTimeMs.Record(visitWait.TotalMilliseconds);
    }

    /// <summary>
    /// Delivers the ending of a call whose participants have all left: drops its bridge index entry,
    /// queues its release and records its tracing span, completion measurements and <see cref="CallEndedEvent"/>. Runs under the
    /// session's lock, from <see cref="OnChannelRemoved"/>.
    /// <para>
    /// Every participant can be found to have left more than once: a departure can still be reported
    /// for a call that has already ended, through a channel id that still names it. A leg that arrives
    /// after the call ended does not join it — it opens a call of its own (<see cref="OnChannelAdded"/>).
    /// The ending is delivered only the first time, keyed on the session's own delivery marker, never on
    /// its state. A repeat saves the session — and, like every save, only while this manager still holds
    /// that same object (<see cref="PersistAsync"/>): once it has been released, a save would hand the
    /// store a call the SDK has let go of.
    /// </para>
    /// <para>
    /// <paramref name="attachment"/> is the attachment whose handler or decision ended the call; the ending carries
    /// its server's loss mark read when it is raised.
    /// </para>
    /// </summary>
    private void OnSessionCompleted(CallSession session, ServerSubscriptions attachment)
    {
        if (!session.TryMarkEndingDelivered())
        {
            _ = PersistAsync(session);
            return;
        }

        if (session.BridgeId is { } bridgeId)
            IndexOf(session.ServerId).BridgeToSession.TryRemove(
                new KeyValuePair<string, string>(bridgeId, session.SessionId));

        QueueForRelease(session);

        // Record tracing span
        using var activity = SessionActivitySource.StartSessionCompleted(
            session.SessionId, session.Direction, session.State, session.Duration);

        // Record metrics
        SessionMetrics.DurationMs.Record(session.Duration.TotalMilliseconds);
        if (session.TalkTime.HasValue)
            SessionMetrics.TalkTimeMs.Record(session.TalkTime.Value.TotalMilliseconds);
        if (session.HoldTime > TimeSpan.Zero)
            SessionMetrics.HoldTimeMs.Record(session.HoldTime.TotalMilliseconds);

        switch (session.State)
        {
            case CallSessionState.Completed:
                SessionMetrics.SessionsCompleted.Add(1);
                break;
            case CallSessionState.Failed:
                SessionMetrics.SessionsFailed.Add(1);
                break;
        }

        // Read here, after the call's final transition, so the ending carries the state the call ended in.
        Publish(new CallEndedEvent(session.SessionId, session.ServerId,
            DateTimeOffset.UtcNow, session.HangupCause, session.Duration, session.TalkTime)
        {
            FinalState = session.State,
        }, attachment);

        // After the ending, so a wrap-up it opens is never reported before it.
        EndConnectedLegsAtCallEnd(session);

        _ = PersistAsync(session);
        EvictStaleCompleted();
    }

    /// <summary>
    /// Whether this manager still holds <paramref name="session"/> itself — not merely a session with
    /// the same id.
    /// <para>
    /// Every handler that found a call through a lookup checks it again first thing under the call's lock, and
    /// changes, indexes and announces nothing when it is no longer held. A release lets go of a call under that same
    /// lock, announcing it and taking it out of every lookup in one hold, so a handler that takes the lock afterwards
    /// finds it no longer held, and an entry a handler wrote before is removed by the release: no index entry names a
    /// call let go of, and no notification of it follows its release.
    /// </para>
    /// </summary>
    private bool IsHeld(CallSession session) =>
        _sessions.TryGetValue(session.SessionId, out var held) && ReferenceEquals(held, session);

    /// <summary>
    /// How many entries the release queue holds for <paramref name="sessionId"/>: the number of times
    /// the session's ending was queued and not yet walked past. Read by tests, which have no other way
    /// to see the queue; nothing in the manager reads it.
    /// </summary>
    internal int ReleaseQueueEntriesFor(string sessionId) =>
        _completedOrder.Count(entry => string.Equals(entry.Session.SessionId, sessionId, StringComparison.Ordinal));

    /// <summary>
    /// Queues <paramref name="session"/>, whose ending has just been delivered, for release once
    /// <see cref="SessionOptions.CompletedRetention"/> has passed since its completion time — the time
    /// it carries <em>now</em>, recorded with the entry.
    /// <para>
    /// Internal rather than private so a test can put at the head an entry no route of the manager
    /// produces, and show that the walk gets past it: the walk's progress must not depend on how an
    /// entry went bad.
    /// </para>
    /// </summary>
    internal void QueueForRelease(CallSession session) =>
        _completedOrder.Enqueue(new ReleaseEntry(session, session.CompletedAt));

    /// <summary>
    /// Releases every queued call past <see cref="SessionOptions.CompletedRetention"/>, oldest first.
    /// Runs on every arrival, before the arriving leg is correlated, and on every ending, after its
    /// <see cref="CallEndedEvent"/>; nothing schedules it, and one walk runs at a time.
    /// <para>
    /// An entry leaves the queue first and is judged afterwards. The one thing read before it leaves
    /// is its own record: a completion time that proves the call ended inside retention keeps it, and
    /// the walk stops there. Every other entry is taken off — one naming a session no longer held, one
    /// with no completion time, one past retention — so no entry can hold the head, and with it every
    /// call queued after it, for the life of the process. That was the wedge: the walk used to take an
    /// entry off only once it could evaluate it, and stopped at the first it could not.
    /// </para>
    /// </summary>
    internal void EvictStaleCompleted()
    {
        lock (_releaseLock)
        {
            var cutoff = _timeProvider.GetUtcNow() - _options.CompletedRetention;

            // Under the lock only this walk dequeues, so the entry taken off is the head just read.
            while (_completedOrder.TryPeek(out var head) && !head.EndedWithin(cutoff)
                   && _completedOrder.TryDequeue(out var entry))
            {
                // No completion time: the entry says nothing about how old the call is, so it is
                // dropped and the call kept. Holding is the direction this bound fails in; releasing
                // on no evidence is not.
                if (entry.CompletedAt is null)
                    continue;

                Release(entry.Session);
            }
        }
    }

    /// <summary>
    /// Lets go of an ended session past retention. Each index gives up its entry only while that entry
    /// is this very session object, so an entry naming a session no longer held — released by an
    /// earlier entry for the same call — changes nothing, and a newer session reusing the id or the
    /// <c>linkedid</c> is never removed on an older one's account.
    /// <para>
    /// The store is told last, once the session is out of <c>_sessions</c>, so no save that checks
    /// afterwards can find it held. The default in-memory store keeps this same object and lets go of
    /// it; a durable store keeps its own retention and does nothing.
    /// </para>
    /// </summary>
    private void Release(CallSession session)
    {
        var index = IndexOf(session.ServerId);
        _sessions.TryRemove(new KeyValuePair<string, CallSession>(session.SessionId, session));
        index.ByLinkedId.TryRemove(new KeyValuePair<string, CallSession>(session.LinkedId, session));
        _store.OnReleasedByManager(session);
    }


    /// <summary>
    /// One delivered ending waiting for release: the session it ended, and the completion time that
    /// session carried when the ending was delivered. The walk judges the entry by that recorded time,
    /// never by reading the session again, so nothing done to a session after its ending — a consumer
    /// clearing or moving its public <see cref="CallSession.CompletedAt"/> — can make an entry hold the
    /// queue.
    /// </summary>
    private readonly record struct ReleaseEntry(CallSession Session, DateTimeOffset? CompletedAt)
    {
        /// <summary>
        /// Whether this entry's own record proves its call ended at or after <paramref name="cutoff"/>,
        /// that is, inside retention. An entry with no completion time proves nothing and answers no.
        /// </summary>
        public bool EndedWithin(DateTimeOffset cutoff) => CompletedAt >= cutoff;
    }

    /// <summary>Registers a reconstructed call within its server, joins its attached server's held legs and decides it.</summary>
    /// <remarks>
    /// <para>A held session id, a null or empty linkedid, a linkedid already held on the same server, or a leg that
    /// server maps to another call refuses the registration. A refusal is logged at Information and leaves existing
    /// entries unchanged; the refused call is neither joined, persisted nor announced. Registering the same instance
    /// again returns false without changing its indexes, notifications or store. A bridge already mapped on that
    /// server is kept and logged at Debug. An accepted registration announces no new call start.</para>
    /// <para>Do not call this member synchronously from a session-event subscriber: the join takes channel locks,
    /// while session events are published under a call lock. Schedule the registration outside that callback.</para>
    /// </remarks>
    public bool RegisterReconstructedSession(CallSession session)
    {
        var index = IndexOf(session.ServerId);
        _serverSubs.TryGetValue(session.ServerId, out var attachment);
        // Keep the registration's index writes under its own call lock, held by id before linkedid.
        lock (session.SyncRoot)
        {
            var added = _sessions.TryAdd(session.SessionId, session);
            Step(HandlerStep.RegistrationHeldById, session.ServerId, session.SessionId);
            if (!IsHeld(session))
            {
                LogRegistrationRefused(session.ServerId, session.LinkedId, session.SessionId,
                    "session id is already held by another instance", session.SessionId);
                return false;
            }
            if (!added)
            {
                LogRegistrationRefused(session.ServerId, session.LinkedId, session.SessionId,
                    "the same instance is already registered", session.SessionId);
                return false;
            }
            if (string.IsNullOrEmpty(session.LinkedId))
            {
                WithdrawRefusedRegistration(session, index);
                LogRegistrationRefused(session.ServerId, session.LinkedId, session.SessionId,
                    "linkedid is null or empty", null);
                return false;
            }

            // Cheap early rejection only; each later TryAdd still decides the atomic ownership claim.
            foreach (var participant in session.Participants)
            {
                if (index.ByChannelId.TryGetValue(participant.UniqueId, out var owner)
                    && !ReferenceEquals(owner, session))
                {
                    WithdrawRefusedRegistration(session, index);
                    LogRegistrationLegRefused(session.ServerId, session.LinkedId, session.SessionId,
                        participant.UniqueId, owner.SessionId);
                    return false;
                }
            }
            Step(HandlerStep.RegistrationClaimsReady, session.ServerId, session.SessionId);

            if (!index.ByLinkedId.TryAdd(session.LinkedId, session))
            {
                index.ByLinkedId.TryGetValue(session.LinkedId, out var owner);
                WithdrawRefusedRegistration(session, index);
                LogRegistrationRefused(session.ServerId, session.LinkedId, session.SessionId,
                    "linkedid is already held on this server", owner?.SessionId);
                return false;
            }
            foreach (var participant in session.Participants)
            {
                if (!index.ByChannelId.TryAdd(participant.UniqueId, session))
                {
                    index.ByChannelId.TryGetValue(participant.UniqueId, out var owner);
                    WithdrawRefusedRegistration(session, index);
                    LogRegistrationLegRefused(session.ServerId, session.LinkedId, session.SessionId,
                        participant.UniqueId, owner?.SessionId);
                    return false;
                }
                Step(HandlerStep.RegistrationLegClaimed, session.ServerId, participant.UniqueId);
            }

            // The call becomes an accepted registration only after every leg claim has succeeded. One registered in a
            // state only a connection reaches was connected, as a session restored from its snapshot is.
            session.MarkConnectedWhenInAConnectedState();
            session.Unverified = true;
            session.AttachmentGeneration = attachment?.Generation ?? 0;
            if (session.BridgeId is not null
                && !index.BridgeToSession.TryAdd(session.BridgeId, session.SessionId))
            {
                index.BridgeToSession.TryGetValue(session.BridgeId, out var ownerId);
                LogRegistrationBridgeSkipped(session.ServerId, session.LinkedId, session.SessionId,
                    session.BridgeId, ownerId);
            }
        }

        if (attachment is not null)
        {
            attachment.Server.Channels.VisitHeld(session.LinkedId, channel =>
            {
                // A snoop held under the call's linkedid is a tap on one of its legs, not a leg: the
                // reconstructed call takes it in no more than a live call does. Returns before the call lock.
                if (SessionCorrelator.IsSnoopChannel(channel.Name)) return;

                // VisitHeld holds the channel lock; the call lock is always inside it.
                lock (session.SyncRoot)
                {
                    if (!IsHeld(session) || HasEnded(session) || session.EndingDelivered) return;
                    if (!_serverSubs.TryGetValue(session.ServerId, out var current)
                        || !ReferenceEquals(current, attachment)) return;
                    if (index.ByChannelId.TryGetValue(channel.UniqueId, out var owner)
                        && !ReferenceEquals(owner, session))
                    {
                        LogRegistrationJoinSkipped(session.SessionId, channel.UniqueId);
                        return;
                    }
                    Step(HandlerStep.RegistrationJoinReady, session.ServerId, channel.UniqueId);
                    TryJoin(session, channel, index, attachment, registrationJoin: true);
                }
            });
            DecideCall(session, expected: attachment);
        }
        _ = PersistAsync(session);

        return true;
    }

    // Called only for this registration's new held-id claim, before any bridge is written. A live handler
    // that found the provisional linkedid waits for this lock, then rechecks IsHeld after withdrawal.
    private void WithdrawRefusedRegistration(CallSession session, ServerIndex index)
    {
        foreach (var participant in session.Participants)
            index.ByChannelId.TryRemove(new KeyValuePair<string, CallSession>(participant.UniqueId, session));
        if (!string.IsNullOrEmpty(session.LinkedId))
            index.ByLinkedId.TryRemove(new KeyValuePair<string, CallSession>(session.LinkedId, session));
        _sessions.TryRemove(new KeyValuePair<string, CallSession>(session.SessionId, session));
    }

    [LoggerMessage(EventId = 16, EventName = nameof(LogRegistrationRefused), Level = LogLevel.Information,
        Message = "Reconstructed session {SessionId} of server {ServerId} with linkedid {LinkedId} was refused: "
            + "{Reason}; held session {HolderSessionId}")]
    private partial void LogRegistrationRefused(string serverId, string? linkedId, string sessionId,
        string reason, string? holderSessionId);

    [LoggerMessage(EventId = 17, EventName = nameof(LogRegistrationLegRefused), Level = LogLevel.Information,
        Message = "Reconstructed session {SessionId} of server {ServerId} with linkedid {LinkedId} was refused: "
            + "channel {ChannelId} is already mapped to session {HolderSessionId}")]
    private partial void LogRegistrationLegRefused(string serverId, string linkedId, string sessionId,
        string channelId, string? holderSessionId);

    [LoggerMessage(EventId = 18, EventName = nameof(LogRegistrationBridgeSkipped), Level = LogLevel.Debug,
        Message = "Reconstructed session {SessionId} of server {ServerId} with linkedid {LinkedId} skipped "
            + "bridge {BridgeId}: already mapped to session {HolderSessionId}")]
    private partial void LogRegistrationBridgeSkipped(string serverId, string linkedId, string sessionId,
        string bridgeId, string? holderSessionId);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Reconstructed session {SessionId} did not join channel {ChannelId}: another call owns it")]
    private partial void LogRegistrationJoinSkipped(string sessionId, string channelId);

    /// <summary>Set by the first <see cref="DisposeAsync"/>; every later call returns at once.</summary>
    private int _disposeStarted;

    /// <summary>
    /// Detaches every server, ends the wrap-ups, completes <see cref="Events"/> and withdraws the gauges. A second and
    /// every later call returns without doing anything: a host whose container holds this engine as itself and behind a
    /// decorator that forwards its disposal disposes it twice. A call that overlaps the first returns at once too,
    /// before the first has finished: only a caller that awaits the first call knows the disposal is complete.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;

        foreach (var serverId in _serverSubs.Keys.ToArray())
            DetachFromServer(serverId);

        // Before the stream completes: a wrap-up's timer raises from a pool thread, and a raise on a
        // completed, disposed stream would throw there. Open wrap-ups are dropped unreported.
        await StopWrapUpsAsync().ConfigureAwait(false);

        _events.OnCompleted();
        _events.Dispose();

        // Withdraws the gauges. Their callbacks hold this manager, and a meter stays published until it
        // is disposed, so an undisposed one would keep every call the manager held reachable.
        _residencyMeter.Dispose();
    }

    // --- Agent event handlers ---

    private void OnAgentConnected(string agentId, string? linkedId, string? interface_, string serverId, ServerIndex index,
        ServerSubscriptions attachment)
    {
        if (linkedId is null || !index.ByLinkedId.TryGetValue(linkedId, out var session))
            return;

        Step(HandlerStep.AgentConnectFound, serverId, linkedId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            session.AddEvent(new CallSessionEvent(
                DateTimeOffset.UtcNow,
                CallSessionEventType.AgentConnected,
                interface_,
                null,
                $"Agent {agentId}"));

            // The connect that makes a connection records its agent and its interface, replacing an earlier
            // connection's; one that finds the call already connected replaces neither.
            var connectedFrom = EnterConnected(session);
            RecordConnectionMember(session, connectedFrom, agentId, interface_);
            if (session.QueueName is not null)
                session.QueueVisitAnnounced = true;

            // The agent's open wrap-up ends at its next connect, before that call is announced. A call
            // the manager saw join no queue counts the agent's leg here and ends it with the call, unless
            // the agent's AgentComplete naming a queue ends it first (a missed join); a queue call's leg
            // is counted by app_queue's connect report, which follows (OnQueueCallerConnected).
            var wrapUpKey = AgentWrapUpKey(agentId);
            CloseWrapUpAtConnect(wrapUpKey);
            if (session.QueueName is null)
                CountConnectedLeg(session, new WrapUpLeg(serverId, interface_, wrapUpKey, agentId, OpensAtCallEnd: true));

            // A known agent's connect arrives before app_queue's own report of it (OnQueueCallerConnected), so
            // for a queued call this is the connection, and the announcement that carries the agent; the report
            // that follows finds the call connected and announces nothing.
            PublishConnected(session, connectedFrom, agentId, interface_, attachment);
        }

        _ = PersistAsync(session);
    }

    /// <summary>
    /// app_queue connected a queue caller to a member (<c>AgentConnect</c>), whether or not the member is
    /// an agent the SDK knows by name: the queue visit is answered, and, when this report makes the connection, the
    /// call records the member's interface as its <see cref="CallSession.AgentInterface"/> and no
    /// <see cref="CallSession.AgentId"/>, replacing an earlier connection's. The caller
    /// is looked up by its own channel, <paramref name="callerUniqueId"/>, which a <c>Linkedid</c> rewrite
    /// does not move.
    /// <para>
    /// Only a call the manager saw join a queue is acted on. For one it did not see join
    /// (<see cref="CallSession.QueueName"/> unset), the queue's metrics never counted an offer, so
    /// counting an answer would make answered exceed offered; such a call is announced by the report that
    /// connects it: its answer, its dial outcome, its bridge or a known agent's connect.
    /// </para>
    /// </summary>
    private void OnQueueCallerConnected(string? callerUniqueId, string? memberName, string? memberInterface,
        string serverId, ServerIndex index, ServerSubscriptions attachment)
    {
        if (callerUniqueId is null || !index.ByChannelId.TryGetValue(callerUniqueId, out var session))
            return;

        Step(HandlerStep.QueueConnectFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            if (session.QueueName is null)
                return;

            session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                CallSessionEventType.AgentConnected, memberInterface, null, memberName));

            // In this order: first whether this report makes a new connection; then, only when it does, the
            // call records its member and, as app_queue's report names no agent, no agent, replacing an earlier
            // connection's, before the call is announced so a consumer of the announcement reads them; then the
            // wrap-up key, read from the call as written. A report that finds the call already connected (the
            // connect of an agent known by name, which runs first, made the connection) replaces neither.
            var connectedFrom = EnterConnected(session);
            RecordConnectionMember(session, connectedFrom, agentId: null, memberInterface);
            session.QueueVisitAnnounced = true;

            // The member's wrap-up is keyed on the member this report names: the agent known by name when the
            // call records that agent at this interface (its connect made this connection), otherwise the
            // interface on this server. Its open wrap-up ends here, before the call is announced, and the leg
            // counts as connected until the member's AgentComplete.
            if (memberInterface is not null)
            {
                var agentId = session.AgentId is not null
                    && string.Equals(session.AgentInterface, memberInterface, StringComparison.Ordinal)
                        ? session.AgentId
                        : null;
                var wrapUpKey = agentId is not null
                    ? AgentWrapUpKey(agentId)
                    : MemberWrapUpKey(serverId, memberInterface);
                CloseWrapUpAtConnect(wrapUpKey);
                CountConnectedLeg(session, new WrapUpLeg(serverId, memberInterface, wrapUpKey, agentId, OpensAtCallEnd: false));
            }

            // app_queue's report names no agent: a connection it makes is announced with its member and no agent.
            PublishConnected(session, connectedFrom, agentId: null, memberInterface, attachment);
        }

        _ = PersistAsync(session);
    }

    /// <summary>
    /// app_queue rang a member for a waiting caller and the member did not answer (<c>AgentRingNoAnswer</c>): one
    /// <see cref="CallRingNoAnswerEvent"/> for the call, raised under its lock inside the report's delivery. The call is
    /// found on the delivering server by the caller's own channel, else by the <c>Linkedid</c>, as the member's
    /// <c>AgentComplete</c> is; a report for no held call, or for a call that has ended, raises nothing. It is raised
    /// whether or not the manager saw the caller join a queue: a missed ring is not an offer, so it cannot make
    /// answered exceed offered. The member is the agent the report names, else its interface; a report naming
    /// neither raises nothing. Nothing about the call itself changes.
    /// </summary>
    private void OnQueueMemberRingNoAnswer(QueueMemberRingNoAnswer report, ServerIndex index,
        ServerSubscriptions attachment)
    {
        var memberInterface = string.IsNullOrEmpty(report.MemberInterface) ? null : report.MemberInterface;
        if ((string.IsNullOrEmpty(report.Agent) ? memberInterface : report.Agent) is not { } agentId)
            return;

        CallSession? session = null;
        if (report.CallerUniqueId is { } callerUniqueId)
            index.ByChannelId.TryGetValue(callerUniqueId, out session);
        if (session is null && report.LinkedId is { } linkedId)
            index.ByLinkedId.TryGetValue(linkedId, out session);
        if (session is null)
            return;

        lock (session.SyncRoot)
        {
            if (!IsHeld(session) || HasEnded(session) || session.EndingDelivered)
                return;

            var queue = string.IsNullOrEmpty(report.Queue) ? session.QueueName : report.Queue;
            Publish(new CallRingNoAnswerEvent(session.SessionId, session.ServerId, _timeProvider.GetUtcNow(),
                agentId, queue) { AgentInterface = memberInterface }, attachment);
        }
    }

    // --- Dial event handlers ---

    /// <summary>
    /// A dial that names no dialing channel (an originate's), heard on Live's internal notice that carries only that
    /// shape, and only when it was asked for: its destination is a leg of a call that held its caller-cause proof when
    /// the leg was indexed (<c>ChannelManager.ArmNoCallerDialNotice</c>), or a channel Live does not hold. The call
    /// holding its destination was originated, so its caller's own cause no longer decides its ending. Recorded whatever
    /// the call's ownership; a destination the index does not resolve is counted on the attachment as a marker it could
    /// not place.
    /// </summary>
    private static void OnNoCallerDialBegan(string destinationUniqueId, ServerIndex index, ServerSubscriptions attachment)
    {
        if (!index.ByChannelId.TryGetValue(destinationUniqueId, out var session))
        {
            attachment.Gate.CountUnattributedMarker();
            return;
        }

        lock (session.SyncRoot)
            session.CallerCauseProof = null;
    }

    /// <summary>
    /// An attended transfer, matched to the calls of its three channel ids, or of its bridge ids when none of those is
    /// known. Only one shape is known to keep the caller (a successful transfer into a bridge whose transferee is the
    /// call's caller and whose transferers are not); any other attended transfer of a call breaks its proof. Recorded
    /// whatever the call's ownership; one placed on no call is counted on the attachment.
    /// </summary>
    private void RecordAttendedTransfer(BridgeTransferInfo info, string serverId, ServerIndex index,
        ServerSubscriptions attachment)
    {
        // Every one of the three ids is judged, so no call they name escapes the judgement.
        var placed = JudgeTransferOf(info.TransfererUniqueId, info, index);
        placed = JudgeTransferOf(info.SecondTransfererUniqueId, info, index) || placed;
        placed = JudgeTransferOf(info.TransfereeUniqueId, info, index) || placed;
        if (placed) return;

        if (GetByBridgeId(serverId, info.BridgeId) is { } first)
        {
            JudgeTransfer(first, info);
            placed = true;
        }
        if (info.SecondBridgeId is { } secondBridge && GetByBridgeId(serverId, secondBridge) is { } second)
        {
            JudgeTransfer(second, info);
            placed = true;
        }
        if (!placed)
            attachment.Gate.CountUnattributedMarker();
    }

    private static bool JudgeTransferOf(string? uniqueId, BridgeTransferInfo info, ServerIndex index)
    {
        if (uniqueId is null || !index.ByChannelId.TryGetValue(uniqueId, out var session)) return false;
        JudgeTransfer(session, info);
        return true;
    }

    private static void JudgeTransfer(CallSession session, BridgeTransferInfo info)
    {
        lock (session.SyncRoot)
        {
            var caller = session.FirstParticipantUniqueId;
            var keepsCaller = caller is not null
                && string.Equals(info.Result, "Success", StringComparison.Ordinal)
                && string.Equals(info.DestType, "Bridge", StringComparison.Ordinal)
                && info.TransfererUniqueId is { } transferer && info.SecondTransfererUniqueId is { } second
                && string.Equals(info.TransfereeUniqueId, caller, StringComparison.Ordinal)
                && !string.Equals(transferer, caller, StringComparison.Ordinal)
                && !string.Equals(second, caller, StringComparison.Ordinal);
            if (!keepsCaller)
                session.CallerCauseProof = null;
        }
    }

    /// <summary>
    /// Whether, as the call's creating channel <paramref name="creating"/> departs, a bridge holding one of the call's
    /// other participants holds two or more channels other than it: the conversation goes on without the caller. Read
    /// from the server's bridge table, which every bridge entry and leave the attachment received has updated; a
    /// channel whose leave was never received counts as still in.
    /// </summary>
    private static bool WentOnWithoutCaller(CallSession call, VerbaraServer server, string creating)
    {
        var participants = call.ParticipantStorage;
        for (var i = 0; i < participants.Count; i++)
        {
            var id = participants[i].UniqueId;
            if (string.Equals(id, creating, StringComparison.Ordinal)
                || server.Bridges.GetBridgeForChannel(id) is not { } bridge)
                continue;
            var members = bridge.Channels;
            if (members.Count - (members.ContainsKey(creating) ? 1 : 0) >= 2)
                return true;
        }
        return false;
    }

    /// <summary>
    /// The proof read when a call opens under <paramref name="attachment"/>; <see langword="null"/> when a reading is not
    /// available (the server's connection is not the SDK's <c>AmiConnection</c>) or an <c>Events</c> or <c>Filter</c>
    /// action was written on the AMI session. Every reading is taken at each open; a call whose readings all equal those
    /// of the proof the attachment read last gets that same instance.
    /// </summary>
    private static CallerCauseProof? ReadCallerCauseProof(ServerSubscriptions attachment)
    {
        var server = attachment.Server;
        if (server.ConnectionIdentity is not { } connection || server.ReadSessionLossMark() is not { } mark
            || server.ReadConnectionGuards(mark.Session) is not { } guards || guards.ShapingActions != 0)
            return null;
        var reconnects = server.ReconnectCount;
        var handlerFaults = attachment.Gate.HandlerFaults;
        var unattributedMarkers = attachment.Gate.UnattributedMarkers;
        // Every reading that can move on one attachment is compared. Its stamp and its server never change, and the mark
        // names the connection.
        if (Volatile.Read(ref attachment.LastProof) is { } last && last.Mark == mark && last.Reconnects == reconnects
            && last.HandlerFaults == handlerFaults && last.UnattributedMarkers == unattributedMarkers
            && last.ObserverFaults == guards.ObserverFaults)
        {
            return last;
        }

        var proof = new CallerCauseProof(attachment.EpochAttachment, server, connection, reconnects, mark,
            handlerFaults, unattributedMarkers, guards.ObserverFaults);
        Volatile.Write(ref attachment.LastProof, proof);
        return proof;
    }

    /// <summary>
    /// Whether the caller's own cause decides the ending of <paramref name="session"/>, delivered by
    /// <paramref name="attachment"/>: the call holds its proof, and every reading of it is unchanged. The attachment is
    /// the one that opened the call, still the installed one and never detached; the server instance, its connection,
    /// its reconnects and the AMI session's loss mark are the same; no handler of the attachment threw and no marker went
    /// unplaced since; no observer of the connection threw; and no <c>Events</c> or <c>Filter</c> action was written on
    /// the AMI session. Called under the session's lock.
    /// </summary>
    private bool CallerCauseDecides(CallSession session, ServerSubscriptions attachment)
    {
        if (session.CallerCauseProof is not { } proof) return false;
        var server = attachment.Server;
        return proof.AttachmentStamp == attachment.EpochAttachment
            && !attachment.Detached.IsCompleted
            && _serverSubs.TryGetValue(session.ServerId, out var installed) && ReferenceEquals(installed, attachment)
            && ReferenceEquals(proof.Server, server)
            && server.ConnectionIdentity == proof.Connection
            && server.ReconnectCount == proof.Reconnects
            && server.ReadSessionLossMark() is { } mark && mark == proof.Mark
            && server.ReadConnectionGuards(mark.Session) is { } guards
            && guards.ShapingActions == 0 && guards.ObserverFaults == proof.ObserverFaults
            && attachment.Gate.HandlerFaults == proof.HandlerFaults
            && attachment.Gate.UnattributedMarkers == proof.UnattributedMarkers;
    }

    /// <summary>
    /// The begin (<paramref name="answered"/> <see langword="null"/>) or the end of a dial that channel
    /// <paramref name="caller"/> placed to <paramref name="destination"/>, as Live reported the pair: one the call's
    /// creating channel placed is kept on a call opened with the caller-cause proof, so the caller's answer can be told
    /// from the PBX's (<see cref="IsPbxAnswer"/>). A dial that names the creating channel as its destination needs nothing
    /// here: with no dialing channel it is an originate's, which <see cref="OnNoCallerDialBegan"/> already takes the proof
    /// from; with one, its destination is a channel the dial created, never a creating channel that arrived ringing.
    /// Moves no state and publishes nothing.
    /// </summary>
    private static void OnCallerDialReported(string caller, string destination, ServerIndex index, bool? answered)
    {
        if (!index.ByChannelId.TryGetValue(caller, out var session))
            return;

        lock (session.SyncRoot)
        {
            if (!string.Equals(session.FirstParticipantUniqueId, caller, StringComparison.Ordinal))
                return;
            if (answered is { } ended)
                session.RecordCallerDialEnded(destination, ended);
            else
                session.RecordCallerDialBegan(destination);
        }
    }

    /// <summary>
    /// Whether the answer of channel <paramref name="uniqueId"/>, delivered by <paramref name="attachment"/>, is the PBX's
    /// own answer of the call: the channel created the call and is still its first participant, the call was never
    /// connected, every dial the channel placed ended unanswered, no queue visit of the call is open, and the proof the
    /// call opened with holds at this answer (<see cref="CallerCauseDecides"/>: it arrived ringing under an installed
    /// attachment, and nothing since may have hidden an event from the engine). Anything else is handled as before.
    /// Called under the session's lock.
    /// </summary>
    private bool IsPbxAnswer(CallSession session, string uniqueId, ServerSubscriptions attachment) =>
        !session.HasBeenConnected
        && string.Equals(uniqueId, session.LinkedId, StringComparison.Ordinal)
        && string.Equals(session.FirstParticipantUniqueId, uniqueId, StringComparison.Ordinal)
        && !(session.State == CallSessionState.Queued && !session.QueueVisitLeft)
        && session.CallerDialsEndedUnanswered
        && CallerCauseDecides(session, attachment);

    /// <summary>
    /// Whether a call ending in its initial state was answered only by the PBX and the engine still saw it whole at this
    /// ending: it then keeps no connected time. Without the proof the answer is back-filled, as before. Called under the
    /// session's lock.
    /// </summary>
    private bool OnlyThePbxAnswered(CallSession session, ServerSubscriptions attachment) =>
        session.PbxAnsweredAt is not null && CallerCauseDecides(session, attachment);

    private void OnChannelDialBegin(AsteriskChannel channel, string serverId, ServerIndex index,
        ServerSubscriptions attachment)
    {
        if (!index.ByChannelId.TryGetValue(channel.UniqueId, out var session)) return;

        Step(HandlerStep.DialBeginFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            var returned = ReturnFromUnansweredVisit(session, channel.UniqueId);
            if (session.IsCaller(channel.UniqueId))
                ClearStepMark(session, attachment);
            if (session.TryTransition(CallSessionState.Dialing))
            {
                session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                    CallSessionEventType.Dialing, channel.Name, channel.DialedChannel, null));
                _ = PersistAsync(session);
            }
            else if (returned)
                _ = PersistAsync(session);
        }
    }

    private void OnChannelDialEnd(AsteriskChannel channel, string serverId, ServerIndex index,
        ServerSubscriptions attachment)
    {
        if (!index.ByChannelId.TryGetValue(channel.UniqueId, out var session)) return;

        Step(HandlerStep.DialEndFound, session.ServerId, session.SessionId);

        lock (session.SyncRoot)
        {
            if (!IsHeld(session))
                return;

            _ = ReturnFromUnansweredVisit(session, channel.UniqueId);
            session.AddEvent(new CallSessionEvent(DateTimeOffset.UtcNow,
                CallSessionEventType.Connected, channel.Name, null, $"dial:{channel.DialStatus}"));

            // app_queue's own Dial() reports ANSWER on the caller before it connects the member, and
            // it can still give up between the two. A queued call is connected only by app_queue's
            // report of the connection (OnQueueCallerConnected, OnAgentConnected); the dial outcome
            // stays in the trail above.
            // A left-alone call is connected again only by a dial its caller placed that someone answered.
            if (channel.DialStatus == "ANSWER" && session.State != CallSessionState.Queued
                && (session.State != CallSessionState.LeftAlone || session.IsCaller(channel.UniqueId))
                && EnterConnected(session) is { } dialedFrom)
            {
                RecordConnectionMember(session, dialedFrom, agentId: null, memberInterface: null);
                PublishConnected(session, dialedFrom, agentId: null, memberInterface: null, attachment);
            }
        }
        _ = PersistAsync(session);
    }

    // --- Bridge destroyed handler ---

    private void OnBridgeDestroyed(AsteriskBridge bridge, string serverId, ServerIndex index)
    {
        if (index.BridgeToSession.TryRemove(bridge.BridgeUniqueid, out var sessionId) &&
            _sessions.TryGetValue(sessionId, out var session))
        {
            lock (session.SyncRoot)
            {
                if (IsHeld(session) && session.ServerId == serverId && session.BridgeId == bridge.BridgeUniqueid)
                    session.BridgeId = null;
            }
        }
    }

    // Subscription management: stores the typed, gated delegates for proper += subscribe and -= unsubscribe
    private sealed class ServerSubscriptions(
        AttachmentGate gate,
        VerbaraServer server,
        Action<AsteriskChannel> onAdded,
        Action<AsteriskChannel> onRemoved,
        Action<AsteriskChannel> onStateChanged,
        Action<AsteriskChannel> onDialBegin,
        Action<AsteriskChannel> onDialEnd,
        Action<AsteriskChannel> onHeld,
        Action<AsteriskChannel> onUnheld,
        Action<AsteriskBridge, string> onBridgeEntered,
        Action<AsteriskBridge> onBridgeDestroyed,
        Action<BridgeTransferInfo> onTransfer,
        Action<string, AsteriskQueueEntry> onCallerJoined,
        Action<QueueCallerLeaveReport> onCallerLeft,
        Action<string, string> onAbandonReported,
        Action<string, string, string> onQueueStatus,
        Action<QueueSnapshotCompletion> onSnapshotCompleted,
        Action<string, string?, string?> onAgentConnected,
        Action<string?, string?, string?> onQueueCallerConnected,
        Action<QueueCallerCompletion> onQueueCallerCompleted,
        Action<QueueMemberRingNoAnswer> onQueueMemberRingNoAnswer,
        Action<ChannelSnapshotCompletion> onChannelSnapshotCompleted,
        Action<string> onNoCallerDialBegan,
        Action<AsteriskChannel, string> onDialBegan,
        Action<AsteriskChannel, string, string?> onDialEnded,
        Action<AsteriskBridge, string> onBridgeLeft,
        Action<AsteriskChannel> onDialplanStep,
        Action<AsteriskChannel> onHangupBegun)
    {
        /// <summary>The gate every handler of this attachment runs through.</summary>
        public AttachmentGate Gate { get; } = gate;
        public VerbaraServer Server { get; } = server;
        // Assigned once under _attachLock before this attachment can deliver a notification.
        public long Generation { get; private set; }
        // The mark's attachment stamp: unique in the process, compared for equality only, never against Generation.
        public long EpochAttachment { get; private set; }
        public void InitializeGeneration(long generation, long epochAttachment)
        {
            Generation = generation;
            EpochAttachment = epochAttachment;
        }

        // The identity this attachment stamped last and the AMI session it was read for, so a run of notifications of one
        // session shares one instance and the hot path compares the session instead of reading the name. Replaced whole;
        // two raises that miss it together each build an equal value, and either may stay.
        private InstanceStamp? _lastInstance;

        // The caller-cause proof this attachment read last, for the next call that opens on the same readings
        // (ReadCallerCauseProof, the only reader and writer). Replaced whole, never changed; two arrivals that miss it
        // together each build their own, and either may stay, since each arrival compares it with its own readings. It
        // names no server but the attachment's own and no call, so it keeps nothing alive that the attachment does not.
        public CallerCauseProof? LastProof;

        /// <summary>
        /// The identity read at the login of the AMI session <paramref name="mark"/> names: <see langword="null"/> when
        /// that read gave none. Keyed by the mark's connection and session, never by the server's current session.
        /// </summary>
        public AsteriskInstanceIdentity? InstanceOf(SessionLossMark mark)
        {
            if (Volatile.Read(ref _lastInstance) is { } last && last.Session == mark.Session
                && last.ConnectionId == mark.ConnectionId)
            {
                return last.Identity;
            }

            var identity = Server.ReadSystemName(mark) is { } name ? new AsteriskInstanceIdentity(name) : null;
            Volatile.Write(ref _lastInstance, new InstanceStamp(mark.ConnectionId, mark.Session, identity));
            return identity;
        }

        private sealed record InstanceStamp(Guid ConnectionId, long Session, AsteriskInstanceIdentity? Identity);
        private int _hasBeenInstalled;
        // Monotonic history, separate from current membership: a captured old arrival still owns its birth stamp.
        public bool HasBeenInstalled => Volatile.Read(ref _hasBeenInstalled) != 0;
        public void MarkInstalled() => Volatile.Write(ref _hasBeenInstalled, 1);

        public void Attach(CallSessionManager manager, string serverId)
        {
            Server.ChannelSnapshotCompleted += onChannelSnapshotCompleted;
            Server.ChannelTableSettled += onChannelSnapshotCompleted;
            Server.Channels.ChannelAdded += onAdded;
            manager.Step(HandlerStep.AttachmentArrivalSubscribed, serverId, string.Empty);
            Server.Channels.ChannelRemoved += onRemoved;
            Server.Channels.ChannelStateChanged += onStateChanged;
            Server.Channels.ChannelDialBegin += onDialBegin;
            Server.Channels.NoCallerDialBegan += onNoCallerDialBegan;
            Server.Channels.ChannelDialEnd += onDialEnd;
            Server.Channels.CallerDialBegan += onDialBegan;
            Server.Channels.CallerDialEnded += onDialEnded;
            Server.Channels.ChannelHeld += onHeld;
            Server.Channels.ChannelUnheld += onUnheld;
            Server.Bridges.ChannelEntered += onBridgeEntered;
            Server.Bridges.ChannelLeft += onBridgeLeft;
            // Only the steps the engine asks for: the first one after the arm below or a new AMI session, and a caller's
            // next one after an empty bridge leave. Any other step queues nothing for the engine.
            Server.Channels.DialplanStepNoticed += onDialplanStep;
            // The start of an armed caller's hang-up, which makes its next step the hang-up's; Live keeps the fact on every
            // channel while this is subscribed.
            Server.Channels.HangupBegunNoticed += onHangupBegun;
            Server.Channels.ArmDialplanStepNotice();
            Server.Bridges.BridgeDestroyed += onBridgeDestroyed;
            Server.Bridges.TransferOccurred += onTransfer;
            Server.Queues.CallerJoined += onCallerJoined;
            Server.Queues.CallerLeaveReported += onCallerLeft;
            Server.Queues.CallerAbandonReported += onAbandonReported;
            Server.Queues.CallerQueueStatus += onQueueStatus;
            Server.Queues.QueueSnapshotCompleted += onSnapshotCompleted;
            Server.Agents.AgentConnected += onAgentConnected;
            Server.Agents.QueueCallerConnected += onQueueCallerConnected;
            Server.Agents.QueueCallerCompleted += onQueueCallerCompleted;
            Server.Agents.QueueMemberRingNoAnswered += onQueueMemberRingNoAnswer;
        }

        // A one-way lifetime notification for admission waits. Keep leaves the handler gate open.
        private readonly TaskCompletionSource _detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Detached => _detached.Task;

        public void Detach()
        {
            _detached.TrySetResult();
            Server.ChannelSnapshotCompleted -= onChannelSnapshotCompleted;
            Server.ChannelTableSettled -= onChannelSnapshotCompleted;
            Server.Channels.ChannelAdded -= onAdded;
            Server.Channels.ChannelRemoved -= onRemoved;
            Server.Channels.ChannelStateChanged -= onStateChanged;
            Server.Channels.ChannelDialBegin -= onDialBegin;
            Server.Channels.NoCallerDialBegan -= onNoCallerDialBegan;
            Server.Channels.ChannelDialEnd -= onDialEnd;
            Server.Channels.CallerDialBegan -= onDialBegan;
            Server.Channels.CallerDialEnded -= onDialEnded;
            Server.Channels.ChannelHeld -= onHeld;
            Server.Channels.ChannelUnheld -= onUnheld;
            Server.Bridges.ChannelEntered -= onBridgeEntered;
            Server.Bridges.ChannelLeft -= onBridgeLeft;
            Server.Channels.DialplanStepNoticed -= onDialplanStep;
            Server.Channels.HangupBegunNoticed -= onHangupBegun;
            Server.Bridges.BridgeDestroyed -= onBridgeDestroyed;
            Server.Bridges.TransferOccurred -= onTransfer;
            Server.Queues.CallerJoined -= onCallerJoined;
            Server.Queues.CallerLeaveReported -= onCallerLeft;
            Server.Queues.CallerAbandonReported -= onAbandonReported;
            Server.Queues.CallerQueueStatus -= onQueueStatus;
            Server.Queues.QueueSnapshotCompleted -= onSnapshotCompleted;
            Server.Agents.AgentConnected -= onAgentConnected;
            Server.Agents.QueueCallerConnected -= onQueueCallerConnected;
            Server.Agents.QueueCallerCompleted -= onQueueCallerCompleted;
            Server.Agents.QueueMemberRingNoAnswered -= onQueueMemberRingNoAnswer;
        }
    }
}
