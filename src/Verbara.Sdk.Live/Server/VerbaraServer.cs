using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Verbara.Sdk;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Ami;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Ami.Events.Base;
using Verbara.Sdk.Ami.Internal;
using Verbara.Sdk.Live.Agents;
using Verbara.Sdk.Live.Bridges;
using Verbara.Sdk.Live.Channels;
using Verbara.Sdk.Live.Diagnostics;
using Verbara.Sdk.Live.Conferences;
using Verbara.Sdk.Live.Queues;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.Live.Server;

internal static partial class VerbaraServerLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "[LIVE] State loaded: channels={Channels} queues={Queues} agents={Agents}")]
    public static partial void InitialStateLoaded(ILogger logger, int channels, int queues, int agents);

    [LoggerMessage(Level = LogLevel.Error, Message = "[LIVE] Connection error")]
    public static partial void ConnectionError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "[LIVE] Connection closed")]
    public static partial void ConnectionClosed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "[LIVE] Reconnected: reloading state")]
    public static partial void Reconnected(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "[LIVE] Reconnect reload failed")]
    public static partial void ReconnectReloadFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[LIVE] {Action} not registered yet: Asterisk is still loading its modules; asking again when it reports FullyBooted, or every {IntervalMs} ms")]
    public static partial void ActionNotRegisteredYet(ILogger logger, string action, int intervalMs);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[LIVE] {Action} never registered: still refused {BudgetSeconds} s after the load's first refusal, so the load completes without it (Asterisk: {Message}). An AMI user with 'system' in read receives FullyBooted and is not kept waiting")]
    public static partial void ActionNeverRegistered(ILogger logger, string action, int budgetSeconds, string message);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[LIVE] Status refused: {Message}; the channel table was not reconciled, so no held channel was removed and no call was ended. The AMI user needs 'system', 'call' or 'reporting' in write for a load to reconcile the channels")]
    public static partial void StatusRefused(ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[LIVE] Queues reconciled: queues={Queues} queue_status_refused={Refused}")]
    public static partial void QueuesReconciled(ILogger logger, int queues, bool refused);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "[LIVE] Settling the agents failed while a queue listing that had already failed settled the agents it changed")]
    public static partial void AgentSettleFailedAfterListingFailure(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[LIVE] Queue discovery asked: queue={Queue}")]
    public static partial void QueueDiscoveryAsked(ILogger logger, string queue);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[LIVE] Queue discovery finished: queue={Queue} listed={Listed} queue_status_refused={Refused}")]
    public static partial void QueueDiscoveryFinished(ILogger logger, string queue, bool listed, bool refused);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[LIVE] Queue discovery ended with its AMI session or the server, nothing more applied: queue={Queue}")]
    public static partial void QueueDiscoveryEnded(ILogger logger, string queue);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[LIVE] Relief listing of a conference did not complete, its reliefs are announced as leaves not observed: conference={Conference}")]
    public static partial void ReliefListingNotCompleted(ILogger logger, string conference, Exception? exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[LIVE] Relief listing of a conference asked: conference={Conference}")]
    public static partial void ReliefListingAsked(ILogger logger, string conference);

    [LoggerMessage(Level = LogLevel.Error, Message = "[LIVE] Queue discovery failed: queue={Queue}")]
    public static partial void QueueDiscoveryFailed(ILogger logger, string queue, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[LIVE] Status refused again in this AMI session: {Message}; the channel table was not reconciled")]
    public static partial void StatusRefusedAgain(ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[LIVE] Channels reconciled: channels={Channels} status_refused={StatusRefused}")]
    public static partial void ChannelsReconciled(ILogger logger, int channels, bool statusRefused);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[LIVE] {Action} refused: {Message}; the conference rooms were not reconciled, so they keep what they held. The AMI user needs 'reporting' in write for a load to restore the conference rooms")]
    public static partial void ConferenceListingRefused(ILogger logger, string action, string message);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[LIVE] {Action} refused again in this AMI session: {Message}; the conference rooms were not reconciled")]
    public static partial void ConferenceListingRefusedAgain(ILogger logger, string action, string message);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[LIVE] {Action} answered with an error: {Message}; the table it lists was not reconciled from it")]
    public static partial void ListingNotApplied(ILogger logger, string action, string message);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[LIVE] {List} barrier: waited {WaitMs} ms for the event pump to dispatch through event {Ordinal}, outcome={Outcome}")]
    public static partial void BarrierWaited(ILogger logger, string list, double waitMs, long ordinal, string outcome);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[LIVE] {List} barrier ran out after {BoundSeconds} s: the event pump had not dispatched every event received before the listing completed, so only its non-destructive half was applied (what it lists was admitted, nothing was removed or ended)")]
    public static partial void BarrierDeferred(ILogger logger, string list, int boundSeconds);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[LIVE] {List}: only its non-destructive half was applied, since this load's wait for the event pump had already run out and the pump has not reached the listing's end")]
    public static partial void BarrierStillDeferred(ILogger logger, string list);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[LIVE] {List} reconciled without waiting for the event pump: the reconciliation runs inside an event handler, which holds the dispatch it would wait for")]
    public static partial void BarrierSkippedInDispatch(ILogger logger, string list);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[LIVE] A load's wait for the event pump ran out: one full reload runs once the pump has dispatched what it held")]
    public static partial void DeferredReloadScheduled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[LIVE] The full reload scheduled after a load's wait for the event pump ran out failed")]
    public static partial void DeferredReloadFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[LIVE] Initial state load interrupted: its AMI session ended and the connection is {State}, so the start returns and the reload that follows the reconnect loads the state ({Reason})")]
    public static partial void InitialLoadInterrupted(ILogger logger, AmiConnectionState state, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[LIVE] Reconnect reload interrupted: its AMI session ended and the connection is {State} ({Reason})")]
    public static partial void ReloadInterrupted(ILogger logger, AmiConnectionState state, string reason);

    /// <summary>The Warning a server logs when its AMI connection announces a loss nobody asked for.</summary>
    internal const string AmiConnectionLostLine = "[LIVE] AMI connection lost: live state is stale until it reconnects and reloads";

    [LoggerMessage(Level = LogLevel.Warning, Message = AmiConnectionLostLine)]
    public static partial void AmiConnectionLost(ILogger logger, Exception? exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "[LIVE] ConnectionLost handler error")]
    public static partial void ConnectionLostHandlerError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[LIVE] An UnreconciledLossDelivered subscriber threw; the other subscribers were still told")]
    public static partial void UnreconciledLossSubscriberFailed(ILogger logger, Exception exception);
}

/// <summary>
/// Aggregate root for real-time Asterisk state tracking.
/// Listens to AMI events and maintains live domain objects:
/// channels, queues, agents, and conference rooms.
/// </summary>
public sealed class VerbaraServer : IVerbaraServer
{
    /// <summary>
    /// How long a load waits before it asks again for a request that Asterisk refused because the module answering it
    /// has not registered it yet, when Asterisk has not reported <c>FullyBooted</c> on the session. It is the whole
    /// wait only for an AMI user without <c>system</c> in its read permissions, which never receives the report.
    /// </summary>
    /// <remarks>
    /// Measured on Asterisk 20.20.1, 22.9.0 and 23.4.1, over raw AMI sessions logged in right after a container
    /// restart: <c>QueueStatus</c> starts working 80–131 ms after the login and <c>Agents</c> 50–111 ms after it, and
    /// <c>FullyBooted</c> arrives 17–28 ms after <c>QueueStatus</c> works. At this interval a load that logged in at
    /// the start of that window is answered within one or two more asks.
    /// </remarks>
    internal static readonly TimeSpan NotRegisteredRetryInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// How long after its first refusal of that kind a load stops asking again, and completes without the refused
    /// state. One budget per load: a load whose two refused modules are both absent waits it once, not once per request.
    /// </summary>
    /// <remarks>
    /// Measured on Asterisk 20.20.1, 22.9.0 and 23.4.1: <c>FullyBooted</c> arrives 101–154 ms after the login, so an
    /// Asterisk still refusing a request 10 s after the first refusal has finished starting, and does not have the
    /// module loaded. Only a user who never receives <c>FullyBooted</c> reaches the budget: with the report, a refusal
    /// after it is taken as final at once, and one before it is asked again when it arrives.
    /// </remarks>
    internal static readonly TimeSpan NotRegisteredRetryBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The start of the <c>Message</c> with which Asterisk refuses an action no module has registered, matched ordinally
    /// and ignoring case.
    /// </summary>
    /// <remarks>
    /// Measured as <c>Response: Error</c> with <c>Message: Invalid/unknown command: QueueStatus. Use Action:
    /// ListCommands to show available commands.</c>, and the same for <c>Agents</c>, on Asterisk 18.26.4, 20.20.1,
    /// 22.9.0 and 23.4.1. Asterisk answers it both while app_queue or app_agent_pool is still loading, and for good when
    /// the module is not loaded at all; only <c>FullyBooted</c> tells the two apart.
    /// </remarks>
    internal const string UnknownCommandPrefix = "Invalid/unknown command";

    /// <summary>
    /// How long a list's reconciliation waits for the AMI connection's event pump to dispatch every event received before
    /// the list completed. Fixed, and below the 30 s reconciliation interval, so one server whose handlers are stuck does
    /// not stretch every server's sweep. When it runs out, the reconciliation applies only its non-destructive half, and a
    /// load schedules one full reload. A load waits it out once: its later lists no longer wait.
    /// </summary>
    internal static readonly TimeSpan BarrierBound = TimeSpan.FromSeconds(10);

    private readonly IAmiConnection _connection;
    private readonly ILogger<VerbaraServer> _logger;
    private IDisposable? _subscription;
    // The observer _subscription delivers to: a reconnect reload replaces the subscription only once this one's stream ended.
    private EventObserver? _observer;
    private IAriClient? _ariClient;
    private readonly Meter _instanceMeter;

    public ChannelManager Channels { get; }
    public QueueManager Queues { get; }
    public AgentManager Agents { get; }
    /// <summary>
    /// The server's conference table: ConfBridge rooms and their participants, from the <c>Confbridge*</c> events and,
    /// on each load, Asterisk's conference listing.
    /// </summary>
    public ConferenceManager Conferences { get; }
    public BridgeManager Bridges { get; }

    /// <summary>Fired when the AMI connection is lost or completed.</summary>
    /// <remarks>
    /// <para>
    /// Raised once for each loss of the established AMI connection that the caller did not ask for, with what
    /// ended it: <see langword="null"/> when the connection's stream ended (Asterisk closed it, or it was reset: the
    /// socket transport reports both as an end of stream), a <see cref="TimeoutException"/> when the heartbeat's Ping
    /// went unanswered, or the reader's exception when the AMI stream could not be read. It is raised whether automatic
    /// reconnection is on or off. From that moment until the connection's <see cref="IAmiConnection.Reconnected"/>, or
    /// the caller's own successful <c>ConnectAsync</c>, and the reload that follows it, the channels, queues and agents
    /// this server holds are not being updated.
    /// </para>
    /// <para>
    /// It is raised after <see cref="IAmiConnection.State"/> has left <see cref="AmiConnectionState.Connected"/>,
    /// and before the <see cref="IAmiConnection.Reconnected"/> of the same outage, which is delivered behind it on the
    /// same ordered queue, as this server's reload after a caller's connect is. It is not raised for the caller's own
    /// <c>DisconnectAsync</c> or <c>DisposeAsync</c>, nor a second time when the reconnect loop gives up at
    /// <c>MaxReconnectAttempts</c>: a connection that gave up reads
    /// <see cref="AmiConnectionState.Disconnected"/>. Handlers run on a thread-pool thread, one after the other; they
    /// never hold the connection's reader, heartbeat or reconnect, but this server's reload after the reconnect waits
    /// for them, so a slow one delays it: keep them short. A handler that throws is logged and the others still run.
    /// A handler may end the connection, or remove this server from its pool, and wait for that.
    /// </para>
    /// <para>
    /// That is over the SDK's own <see cref="AmiConnection"/>. Over another <see cref="IAmiConnection"/>, it is raised
    /// when that connection calls <see cref="IObserver{T}.OnError"/> (with the error) or
    /// <see cref="IObserver{T}.OnCompleted"/> (with <see langword="null"/>) on its observers, on the thread that calls
    /// it; the SDK's own connection never calls either, so nothing is raised twice.
    /// </para>
    /// </remarks>
    public event Action<Exception?>? ConnectionLost;

    /// <summary>The underlying AMI connection for this server.</summary>
    public IAmiConnection Connection => _connection;

    /// <summary>The optional ARI client for this server.</summary>
    public IAriClient? AriClient => _ariClient;

    /// <summary>The Asterisk version string.</summary>
    public string? AsteriskVersion => _connection.AsteriskVersion;

    /// <summary>
    /// The last Status refusal, or <see langword="null"/> when none remains. A later Status read in full clears it,
    /// even when its reconciliation is deferred; cancellation and the end of an AMI session leave it unchanged.
    /// </summary>
    public StatusRefusal? LastStatusRefusal => Volatile.Read(ref _lastStatusRefusal);

    // The clock a load's waits for a starting Asterisk run on: the interval between two asks, and the budget, which
    // is measured with GetTimestamp so that a step of the wall clock cannot stretch or cut it. Settable by tests (via
    // InternalsVisibleTo) to drive both on a manual clock.
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    // The clock a list reconciliation's wait for the event pump is bounded on, when not the server's own: null reads
    // TimeProvider at the moment of the wait, so a test that replaces the server's clock after construction moves this
    // wait with it. Set by a test (via InternalsVisibleTo) whose count of the timers on TimeProvider must not see it.
    internal TimeProvider? BarrierClock { get; set; }

    // Cancelled once DisposeAsync has begun: a full reload scheduled before it stops waiting and does not start after it,
    // a reconnect's reload stops reading and does not start after it, and a list reconciliation waiting for the event pump
    // stops. Never disposed, so any of them may read its token at any time.
    private readonly CancellationTokenSource _disposing = new();

    // The disposal's completion, set by the first DisposeAsync: every later call awaits it instead of releasing again.
    // Completed once the releases have ended and so has the reconnect's reload the first call left out of its wait.
    private TaskCompletionSource? _disposal;

    // The reconnect's reload this flow runs inside, set before its load: a disposal called from it does not wait for it.
    private readonly AsyncLocal<Task?> _ownReload = new();

    // The last reconnect's reload that entered the gate; it never throws. Read by tests (via InternalsVisibleTo) to tell
    // when it has ended.
    internal Task ReconnectReload { get; private set; } = Task.CompletedTask;

    // The last full reload a load whose barrier ran out scheduled; it never throws. Read by tests (via
    // InternalsVisibleTo) to tell when it has ended.
    internal Task ScheduledReload { get; private set; } = Task.CompletedTask;
    private readonly Lock _deferredLoadsGate = new();
    private readonly HashSet<Task> _deferredLoads = [];

    // The targeted queue discoveries of one AMI session (DiscoverQueue): the session they belong to (its FullyBooted
    // task, which a reconnect renews), the one discovery in flight per queue name, and the names whose completed listing
    // listed no row of the queue, not asked again on that session. Keyed as queues are, ignoring case. A new session
    // starts both empty; a completed listing of every queue clears the second.
    // No queue is asked for alone on a session until a listing of every queue (its load's, a reconnect's reload or a
    // ReconcileQueuesAsync) has ended on it, however it ended, or a load on it has ended before its listing; nor while one
    // is read: a name an event gives before then waits in _namedDuringListing, and is asked for once the listing ends
    // only if the table still holds no listing of the queue. Only a session that has ended stays shut.
    private readonly Lock _discoveryGate = new();

    // The relief listings in flight, one per conference: a signature that arrives while its room's listing is in flight
    // asks for one more once it ends, because a listing requested before a signature cannot resolve it.
    private readonly Lock _reliefGate = new();
    private readonly Dictionary<string, ReliefListing> _reliefListings = new(StringComparer.Ordinal);
    private Task? _discoverySession;
    private readonly Dictionary<string, QueueDiscovery> _discoveries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unlistedQueues = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _namedDuringListing = new(StringComparer.OrdinalIgnoreCase);
    private bool _sessionQueuesListed;
    private int _fullQueueListingsOpen;

    // The test seams below are null in production. Each is awaited where it is observed, so a test that holds the load
    // there awaits its own release instead of blocking the thread that runs the load; a null seam costs one check.

    /// <summary>Observes the actual list/deferred fence selected immediately before its wait; null in production.</summary>
    internal Func<string, long, ValueTask>? FenceWaitObserved { get; set; }

    /// <summary>
    /// Null in production; observes a relief listing that resolved, before its loop checks under the relief gate whether
    /// a relief is still pending in the room. Its argument is the room.
    /// </summary>
    internal Func<string, ValueTask>? ReliefListingResolved { get; set; }

    /// <summary>
    /// Null in production; observes a channel application after it wrote the verified flag and before it leaves. Its
    /// argument says whether the application applied in full.
    /// </summary>
    internal Func<bool, ValueTask>? ChannelApplicationWritten { get; set; }

    /// <summary>Null in production; observes collection of a queue row without publishing a queue event.</summary>
    internal Func<ValueTask>? QueueRowBuffered { get; set; }

    /// <summary>Null in production; observes a listing a load is about to request, by its AMI action name.</summary>
    internal Func<string, ValueTask>? ListingRequested { get; set; }

    /// <summary>Null in production; observes a load whose <c>Agents</c> list has passed its fence, before it is applied.</summary>
    internal Func<ValueTask>? AgentsListFenced { get; set; }

    /// <summary>
    /// Null in production; observes a channel read that has begun and has not yet opened: before its loss sample, its
    /// opening number and its count, which it takes together.
    /// </summary>
    internal Func<ValueTask>? ChannelReadBegun { get; set; }

    /// <summary>
    /// Null in production; observes a notice evaluation that has read the public reading true and has not yet decided
    /// whether to post. Not awaited, unlike the seams above: the evaluation is synchronous, so a test that holds it there
    /// blocks the evaluating thread, which must be a thread-pool thread (the end of a load, or the loss watcher's signal).
    /// </summary>
    internal Action? LossNoticeDeciding { get; set; }

    // How many reconnects this server has started to reload after. Moves the event-loss epoch.
    private long _reconnects;

    // The last session a caller's connect brought back that this server reloaded: a host that started the server
    // twice is subscribed twice, and the session still has one automatic reload.
    private long _callerSessionReloaded;

    // How many loads of this server are running: the start's, a reconnect's reload, RequestInitialStateAsync's. A
    // channel reconciliation alone is not counted.
    private int _loadsInFlight;

    /// <summary>
    /// Whether a load of this server — the start's, the reload after a reconnect, or
    /// <see cref="RequestInitialStateAsync"/> — is running now. Read by a caller that would rather not reconcile the
    /// channels while a load reads them anyway; nothing waits on it, and a load may begin right after it was read.
    /// </summary>
    internal bool IsLoadInFlight => Volatile.Read(ref _loadsInFlight) > 0;

    /// <summary>
    /// Whether this server's connection has logged in again after a loss and the handlers of that session's return —
    /// this server's reload among them — have not returned yet: the reload has not started, and over the reconnect loop
    /// the lost session's buffered events may still be in delivery. Read by a caller that would rather not reconcile the
    /// channels before the reload; nothing waits on it. Always <see langword="false"/> on a connection other than the
    /// SDK's own.
    /// </summary>
    internal bool IsReconnectPending => _connection is AmiConnection ami && ami.ReconnectPending;

    // 1 once ReconcileChannelsAsync has logged a refused Status at Warning in the current AMI session; the reload after
    // a reconnect sets it back to 0, so the first refusal of every session is a Warning and the ones after it are Debug.
    private int _statusRefusalWarned;

    private StatusRefusal? _lastStatusRefusal;

    // 1 once a load has logged a refused conference listing at Warning in the current AMI session; the reload after a
    // reconnect sets it back to 0, so the first refusal of every session is a Warning and the ones after it are Debug.
    private int _conferenceRefusalWarned;

    /// <summary>
    /// The server's event-loss epoch now (see <see cref="EventLossEpoch"/>). Read inside the event observer, it is the
    /// epoch of the event being delivered: over an <see cref="AmiConnection"/>, its dropped count is the one its session
    /// had when that event arrived, not when it is delivered, so an event dropped while that one waited in a full buffer
    /// moves the epoch of the events after it, and not its own. Two reads that differ mean the SDK may have missed an
    /// event between them; two that are equal mean it lost none it could know of.
    /// </summary>
    internal EventLossEpoch ReadEventLossEpoch()
    {
        var mark = _connection is AmiConnection ami ? ami.EventLossMark : default;
        return new EventLossEpoch(Interlocked.Read(ref _reconnects), mark.Session, mark.DroppedBefore);
    }

    /// <summary>
    /// The connection's loss mark at the position its delivery has started, for the session engine: inside an event's
    /// delivery the mark of that event, anywhere else the mark of the event whose delivery started last (see
    /// <c>AmiConnection.DeliveredLossMark</c>); never a drop still ahead of delivery. <see langword="null"/> when the
    /// connection is not the SDK's <see cref="AmiConnection"/>, which reports no drops and no ordered session.
    /// </summary>
    internal SessionLossMark? ReadSessionLossMark()
    {
        if (_connection is not AmiConnection ami)
            return null;
        var mark = ami.DeliveredLossMark;
        return new SessionLossMark(ami.Incarnation, mark.Session, mark.DroppedBefore);
    }

    // The latest AMI session of the connection on which the session engine was handed a dialplan step; sessions count up.
    private long _dialplanStepSession = -1;

    /// <summary>
    /// Records that a dialplan step of AMI session <paramref name="amiSession"/> reached the session engine. Kept here, not
    /// with the engine's reading, which is per server id: a server that is replaced and attached again on the same session
    /// finds it. Only moves forward; two engines attached to the server may write it at once.
    /// </summary>
    internal void RecordDialplanStep(long amiSession)
    {
        var seen = Volatile.Read(ref _dialplanStepSession);
        while (seen < amiSession)
        {
            var before = Interlocked.CompareExchange(ref _dialplanStepSession, amiSession, seen);
            if (before == seen)
                return;
            seen = before;
        }
    }

    /// <summary>Whether <see cref="RecordDialplanStep"/> recorded a step of AMI session <paramref name="amiSession"/>.</summary>
    internal bool HasDeliveredDialplanStep(long amiSession) => Volatile.Read(ref _dialplanStepSession) == amiSession;

    /// <summary>
    /// The instance's <c>SystemName</c> as the login of the AMI session <paramref name="mark"/> names read it, for the
    /// session engine: <see langword="null"/> when that read gave none, when the mark is not this connection instance's,
    /// and over a connection that is not the SDK's <see cref="AmiConnection"/>. Keyed by the mark's session, never the
    /// connection's current one, so an event of a lost session delivered after the next login keeps the lost session's.
    /// </summary>
    internal string? ReadSystemName(SessionLossMark mark) =>
        _connection is AmiConnection ami && ami.Incarnation == mark.ConnectionId ? ami.SystemNameOf(mark.Session) : null;

    /// <summary>
    /// The connection's loss mark at the position its delivery has applied: the mark of the event whose observers all
    /// returned last (see <c>AmiConnection.AppliedLossMark</c>), the same inside a delivery as outside it.
    /// <see langword="null"/> when the connection is not the SDK's <see cref="AmiConnection"/>.
    /// </summary>
    internal SessionLossMark? ReadAppliedSessionLossMark()
    {
        if (_connection is not AmiConnection ami)
            return null;
        var mark = ami.AppliedLossMark;
        return new SessionLossMark(ami.Incarnation, mark.Session, mark.DroppedBefore);
    }

    /// <summary>
    /// The identity of the connection instance, drawn once when it was built, so a mark can be composed from an
    /// <see cref="EventLossEpoch"/>; <see langword="null"/> when the connection is not the SDK's <see cref="AmiConnection"/>.
    /// </summary>
    internal Guid? ConnectionIdentity => (_connection as AmiConnection)?.Incarnation;

    /// <summary>How many reconnects the server has reloaded after: the reconnect part of <see cref="EventLossEpoch"/>.</summary>
    internal long ReconnectCount => Interlocked.Read(ref _reconnects);

    /// <summary>
    /// For the session engine, read like <see cref="ReadSessionLossMark"/>: the connection's count of faults its observers
    /// threw, and how many <c>Events</c> or <c>Filter</c> actions were written on AMI session <paramref name="amiSession"/>.
    /// <see langword="null"/> when the connection is not the SDK's <see cref="AmiConnection"/>, which counts neither.
    /// </summary>
    internal (long ObserverFaults, long ShapingActions)? ReadConnectionGuards(long amiSession) =>
        _connection is AmiConnection ami ? (ami.ObserverFaultCount, ami.SessionShapingActions(amiSession)) : null;

    /// <summary>
    /// The server's event-loss epoch now, read from the connection's current event buffer: inside an observer's
    /// <c>OnNext</c> or an <c>OnEvent</c> handler as anywhere else, it counts a drop the buffer refused while the event
    /// being delivered waited, which <see cref="ReadEventLossEpoch"/> there does not. What a channel read samples, and what
    /// the coverage reads compare with what it covered.
    /// </summary>
    internal EventLossEpoch ReadCurrentEventLossEpoch()
    {
        var mark = _connection is AmiConnection ami ? ami.CurrentEventLossMark : default;
        return new EventLossEpoch(Interlocked.Read(ref _reconnects), mark.Session, mark.DroppedBefore);
    }

    // The epoch the newest covering channel read sampled, with that read's opening number, so that an older sample never
    // replaces a newer one. Null until a channel read has covered.
    private sealed record CoveredEpoch(long Opening, EventLossEpoch Epoch);

    private readonly Lock _channelReadGate = new();
    private CoveredEpoch? _coveredEpoch;

    // The channel reads of this server in flight — each counted from before it opens its read window until after it has
    // closed it — and how many were ever counted.
    private int _channelReadsInFlight;
    private long _channelReadOpenings;

    private enum LossState
    {
        None,
        Undelivered,
        Delivered,
    }

    // The epoch first, then the delivery, then the session's state: a refusal writes its ordinal before it counts the
    // loss, so a counted loss is never read as delivered before its ordinal, and a session change is read as pending and
    // undelivered from the session's end until the handlers of its return have returned.
    private LossState ReadLossState()
    {
        if (_connection is not AmiConnection ami)
            return LossState.None;

        var covered = Volatile.Read(ref _coveredEpoch);
        var current = ReadCurrentEventLossEpoch();
        var moved = covered is null
            ? current.DroppedBefore > 0 || current.Reconnects > 0 || current.AmiSession > 1
            : covered.Epoch != current;
        var delivered = ami.DeliveredThroughLastLoss;
        if (ami.ReconnectPending || ami.State != AmiConnectionState.Connected)
            return LossState.Undelivered;
        if (!moved)
            return LossState.None;
        return delivered ? LossState.Delivered : LossState.Undelivered;
    }

    /// <summary>
    /// Whether a loss is pending: the connection's event-loss epoch has moved since the epoch the last covering channel read
    /// sampled (with none yet, any loss at all), or its AMI session has ended or been replaced and the handlers of its
    /// return have not returned. Pending from the refusal itself, whatever its delivery. Always <see langword="false"/> on
    /// a connection other than the SDK's own, which reports no loss.
    /// </summary>
    internal bool HasPendingLoss => ReadLossState() != LossState.None;

    /// <summary>
    /// Whether a loss is pending and the connection has not delivered through it: an event received before it is still
    /// buffered or in its handler, or the connection's AMI session ended and its reconnect is pending.
    /// </summary>
    internal bool HasUndeliveredLoss => ReadLossState() == LossState.Undelivered;

    /// <summary>
    /// Whether a loss is pending and the connection has delivered through it: every event received before it has been
    /// dispatched, and no reconnect is pending. The loss a covering channel read sent now would cover. The name the
    /// session sweep reads: the public <see cref="HasUnreconciledLoss"/> without its condition that no load of the server
    /// runs, because the sweep applies that condition itself (<see cref="IsLoadInFlight"/>) and tags its skip for it.
    /// </summary>
    internal bool HasDeliveredUnreconciledLoss => ReadLossState() == LossState.Delivered;

    /// <summary>
    /// Whether this server has a lost event to reconcile now: <see langword="false"/> does not mean that nothing was
    /// lost. <see langword="true"/> when an event the connection's full buffer dropped (one no action had received in its
    /// answer) has been delivered through — every event received before it has been dispatched to its handlers — and no
    /// covering channel read (<see cref="ReconcileChannelsAsync"/>, a load or the reload after a reconnect) has covered
    /// it since.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It reads <see langword="false"/> in five cases although an event may have been lost: while the loss is still
    /// behind the backlog (an event received before it is buffered or in its handler: a <c>Status</c> sent then would
    /// queue behind the events it should see past); while a reconnect is pending or the connection is not
    /// <see cref="AmiConnectionState.Connected"/> (the reload after the reconnect owns that loss); while a load of this
    /// server is running — its start's, the reload after a reconnect, or <see cref="RequestInitialStateAsync"/> — which
    /// reads the channels itself (a reconciliation started then would overlap its read, and neither would cover); once a
    /// covering channel read has covered it; and always over an <see cref="IAmiConnection"/> that is not the SDK's own
    /// <see cref="AmiConnection"/>, which reports no loss.
    /// </para>
    /// <para>
    /// A reconciliation covers the loss when its <c>live channel-reconcile</c> span carries
    /// <c>live.reconcile.covered = true</c>: one that was refused, ran out of its wait for the event pump, overlapped
    /// another channel read or ran inside an event handler leaves the loss uncovered, and this reading
    /// <see langword="true"/> after the call — except while a load of this server is running, for example when the read
    /// it overlapped is that load's own: then it reads <see langword="false"/> until the load ends, and
    /// <see langword="true"/> after it unless the load covered the loss. Read it after the call, and again once no load
    /// runs, to know whether to try again. <see cref="UnreconciledLossDelivered"/> is raised once for each loss, when
    /// this first reads true for it. One non-blocking read, no lock.
    /// </para>
    /// </remarks>
    public bool HasUnreconciledLoss => ReadLossState() == LossState.Delivered && !IsLoadInFlight;

    /// <summary>
    /// Raised, naming this server, once for each loss, when <see cref="HasUnreconciledLoss"/> first reads true for it:
    /// when the connection's delivery passes a lost event, or, when a load of this server or a pending reconnect was
    /// holding the reading false then, when that load or reconnect ends without having covered it. It says "look now";
    /// the reading says what to do.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Drops delivered through together give one notice, and a later drop delivered through gives another. One notice
    /// per loss: when the reconciliation a handler starts does not cover (it was refused, overlapped another channel
    /// read, or ran out of its wait), the reading stays true — or, while a load of this server runs, reads true again
    /// once that load ends without covering — and no second notice comes for the same loss, nor when a
    /// later load of this server (<see cref="RequestInitialStateAsync"/>, a reload) ends without covering it, so read
    /// <see cref="HasUnreconciledLoss"/> after the reconciliation and try again yourself. A notice may find the reading
    /// <see langword="false"/> by the time a handler reads it, when a load of this server started or another read covered
    /// the loss meanwhile: read <see cref="HasUnreconciledLoss"/> before reconciling, and reconcile only while it reads
    /// <see langword="true"/>. A subscriber
    /// added after the reading turned true hears nothing for that loss: subscribe before <see cref="StartAsync"/>, or read
    /// <see cref="HasUnreconciledLoss"/> once after subscribing.
    /// </para>
    /// <para>
    /// Raised on a thread-pool thread, never on the connection's reader and never inside an event dispatch, so a
    /// <see cref="ReconcileChannelsAsync"/> started from a handler waits for the backlog and can cover the loss. Return
    /// quickly: start the reconciliation, do not wait for it inside the handler. A handler that does not return delays
    /// neither the connection's reading nor its event delivery. Each subscriber is invoked on its own: one that throws is
    /// logged once at Warning and counted on <c>live.server.subscriber_faults</c>, and the others are still invoked.
    /// No notice is started once <see cref="DisposeAsync"/> has begun; one whose raise had already begun may still reach
    /// its handlers. Never raised over an <see cref="IAmiConnection"/> that is not the SDK's own
    /// <see cref="AmiConnection"/>.
    /// </para>
    /// </remarks>
    public event Action<VerbaraServer>? UnreconciledLossDelivered;

    // The loss mark of the last notice raised: one notice per mark, compared by equality like every loss mark, and read and
    // written only under the gate, with the mark it is compared with sampled there too.
    private readonly Lock _noticeGate = new();
    private EventLossEpoch? _notifiedMark;
    private long _lossNoticesPosted;

    /// <summary>
    /// How many notices this server has decided to raise, counted when the decision is taken (the raise itself is posted
    /// to the thread pool); read by tests, which can then tell "no notice" from "not yet" without waiting.
    /// </summary>
    internal long LossNoticesPosted => Interlocked.Read(ref _lossNoticesPosted);

    private void OnLossDeliveredThrough(long session) => AnnounceUnreconciledLoss();

    // Evaluated at each moment the reading can turn true: the delivery passing a loss, a pending reconnect settling, and
    // the last running load of this server ending. Each of the three writes its own state with a full fence and only then
    // evaluates, so whichever happens last sees all three. The three are not serialized with one another, so the mark,
    // the reading and the decision are taken together under the gate: an evaluation that read an older mark outside it
    // could otherwise record that mark over a newer one announced meanwhile, and announce the older loss again. Inside,
    // the mark is read before the reading: a drop counted between the two either leaves the reading false (it is not
    // delivered yet) or is delivered and announced again later, so a mark is never recorded for a drop whose delivery
    // has not been read. The reading outside the gate only spares it the evaluations that would find nothing.
    private void AnnounceUnreconciledLoss()
    {
        if (_disposing.IsCancellationRequested || UnreconciledLossDelivered is null)
            return;

        if (!HasUnreconciledLoss)
            return;

        LossNoticeDeciding?.Invoke();
        lock (_noticeGate)
        {
            var mark = ReadCurrentEventLossEpoch();
            if (!HasUnreconciledLoss || mark == _notifiedMark)
                return;
            _notifiedMark = mark;
            Interlocked.Increment(ref _lossNoticesPosted);
        }

        // Posted with no execution context: never on the caller's thread (the connection's notification queue, or its
        // loss watcher), and with no dispatch frame flowing, so a reconciliation started from a handler can cover.
        ThreadPool.UnsafeQueueUserWorkItem(static server => server.RaiseUnreconciledLossDelivered(), this, preferLocal: false);
    }

    private void RaiseUnreconciledLossDelivered()
    {
        if (_disposing.IsCancellationRequested || UnreconciledLossDelivered is not { } handlers)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(this);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ReportNoticeSubscriberFailure(ex);
            }
        }
    }

    // The counter first, then the line: a logger that throws on it leaves the fault counted and the later subscribers told.
    private void ReportNoticeSubscriberFailure(Exception failure)
    {
        LiveMetrics.ServerSubscriberFaults.Add(1);
        try
        {
            VerbaraServerLog.UnreconciledLossSubscriberFailed(_logger, failure);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The host's logger failed on the report: the line is lost, the fault stays counted, and the subscribers
            // after this one are still told.
        }
    }

    /// <summary>
    /// Whether the channel table is complete (<see cref="ChannelTableComplete"/>) and no loss is pending since the epoch
    /// its last covering read sampled: a table no dropped event has left untrusted.
    /// </summary>
    internal bool ChannelTableCovered => ChannelTableComplete && !HasPendingLoss;

    // Opens a channel read: its loss sample, then its opening number and its count, in one acquisition of the gate, so
    // that sample order is opening order and PublishCoveredEpoch's "highest opening wins" means "newest sample wins".
    // Counted before the read opens its window: overlapped when another read is in flight then.
    private (EventLossEpoch Sampled, (long Session, long Ordinal) Received, (long Opening, bool Overlapped) Count)
        OpenChannelRead(LoadSession? session)
    {
        lock (_channelReadGate)
        {
            var (sampled, received) = SampleChannelRead(session);
            var opening = ++_channelReadOpenings;
            var overlapped = ++_channelReadsInFlight > 1;
            ChannelReadOpened?.Invoke(opening, sampled);
            return (sampled, received, (opening, overlapped));
        }
    }

    // The loss epoch, then the reader's position, both before the read is counted and before Status is sent. In this order
    // a dropped Hangup the epoch counts has its channel's creation event at or below the position. Two lock-free volatile
    // reads of values that only grow: nothing here takes a lock, so taking them under the read gate orders no other lock.
    // Called with the read gate held, by OpenChannelRead only.
    private (EventLossEpoch Sampled, (long Session, long Ordinal) Received) SampleChannelRead(LoadSession? session)
    {
        var sampled = ReadCurrentEventLossEpoch();
        var received = session?.Connection.ReceivedThrough ?? default;
        return (sampled, received);
    }

    /// <summary>
    /// Null in production; called inside the read gate's acquisition that opens a channel read, after its sample and its
    /// count, with the opening number the read took and the loss sample it returns and publishes: the guard that the
    /// sample is taken inside that acquisition, not before it.
    /// </summary>
    internal Action<long, EventLossEpoch>? ChannelReadOpened { get; set; }

    /// <summary>Whether the current thread holds the channel-read gate; read by a test from <see cref="ChannelReadOpened"/>.</summary>
    internal bool ChannelReadGateHeld => _channelReadGate.IsHeldByCurrentThread;

    /// <summary>The opening number of the newest covering channel read, 0 before any; read by tests.</summary>
    internal long CoveredOpening => Volatile.Read(ref _coveredEpoch)?.Opening ?? 0;

    // Whether another read was counted after the one opened as opening, whether or not it has ended since.
    private bool ChannelReadRaisedSince(long opening)
    {
        lock (_channelReadGate)
            return _channelReadOpenings != opening;
    }

    // Lowered after the read's window has closed.
    private void LowerChannelRead()
    {
        lock (_channelReadGate)
            _channelReadsInFlight--;
    }

    private void PublishCoveredEpoch(long opening, EventLossEpoch epoch)
    {
        lock (_channelReadGate)
        {
            if (_coveredEpoch is null || _coveredEpoch.Opening < opening)
                Volatile.Write(ref _coveredEpoch, new CoveredEpoch(opening, epoch));
        }
    }

    public VerbaraServer(IAmiConnection connection, ILogger<VerbaraServer> logger)
    {
        _connection = connection;
        _logger = logger;
        Channels = new ChannelManager(logger);
        if (connection is AmiConnection sourceConnection)
            Channels.SourceEventReader = () => sourceConnection.DispatchingEvent;
        Queues = new QueueManager(logger);
        Agents = new AgentManager(logger) { Memberships = Queues.AgentMembershipsOf };
        Conferences = new ConferenceManager(logger);
        Bridges = new BridgeManager(logger);
        _instanceMeter = new Meter("Verbara.Sdk.Live", "1.0.0");

        // A channel a reconciliation proved gone takes its waiting caller out of the queue table, in the same
        // reconciliation: no QueueCallerLeave will come for it.
        Channels.ChannelRemoved += OnChannelRemoved;
    }

    // An app_agent_pool member names its agent after the technology, which Asterisk matches without regard to case; any
    // other interface names no agent. A pause is not a live agent event for a reload's ordering: it speaks of no login.
    private void SettleAgentMember(string memberInterface)
    {
        const string AgentTechnology = "Agent/";
        if (memberInterface.StartsWith(AgentTechnology, StringComparison.OrdinalIgnoreCase))
            Agents.OnMembershipsChanged(memberInterface[AgentTechnology.Length..]);
    }

    /// <summary>
    /// Settles, as a live member event does, every member interface a queue listing applied or removed. Each in its own
    /// attempt, so a failure settling one agent does not skip the next. A subscriber of
    /// <see cref="AgentManager.AgentStateChanged"/> that throws never reaches here: the manager isolates it, counts it on
    /// <c>live.agents.subscriber_faults</c> and logs it. Returns what settling threw: <see langword="null"/>, the one
    /// failure, or an <see cref="AggregateException"/> of several.
    /// </summary>
    private Exception? SettleAgentMembers(HashSet<string> memberInterfaces)
    {
        List<Exception>? failures = null;
        foreach (var memberInterface in memberInterfaces)
        {
            try
            {
                SettleAgentMember(memberInterface);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                (failures ??= []).Add(ex);
            }
        }

        return failures switch
        {
            null => null,
            [var single] => single,
            _ => new AggregateException(failures),
        };
    }

    private void OnChannelRemoved(AsteriskChannel channel)
    {
        if (channel.RemovedByReload)
            Queues.OnChannelRemovedByReconciliation(channel.UniqueId, channel.Name);
    }

    /// <summary>
    /// Assign an ARI client to this server post-construction.
    /// Used by cluster orchestrators that create the ARI connection after AMI is established.
    /// </summary>
    public void SetAriClient(IAriClient ariClient) => _ariClient = ariClient;

    /// <summary>
    /// Initialize state by subscribing to AMI events and loading current state.
    /// Call this after the AMI connection is established.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asterisk accepts an AMI login before its modules have loaded. Until app_queue and app_agent_pool have registered
    /// their actions it refuses the queues' and the agents' requests as an unknown command, which is also its answer
    /// for good when the module is not loaded. The load does not take such a refusal as an empty table: it asks again
    /// once Asterisk reports <c>FullyBooted</c>, which Asterisk sends only to an AMI user with <c>system</c> in its read
    /// permissions, or every 200 ms for a user without it. A load that logs in while Asterisk starts therefore takes
    /// that much longer. A user without <c>system</c>, on a PBX where app_queue or app_agent_pool is not loaded, waits
    /// 10 s once per load, after which the load completes without what was refused and logs a warning.
    /// </para>
    /// <para>
    /// When the AMI session ends before the load completes and the connection is reconnecting, the start returns
    /// without an exception and logs a warning: the reload that follows the reconnect loads the state, and until then
    /// the managers hold what the load had read. Whether the connection is reconnecting is read from its state when
    /// the load stops, so a reconnect that gives up after the start has returned is not reported by the start. A
    /// <c>Connecting</c> or <c>Connected</c> written by the caller's own <c>ConnectAsync</c> is not reconnecting: nothing
    /// retries that connect, so the start throws. The server stays subscribed all the same: once a session of the
    /// caller's has replaced a lost one, it reloads over an <see cref="AmiConnection"/>, whether the start returned or threw.
    /// </para>
    /// <para>
    /// Over an <see cref="AmiConnection"/> a session that comes back after a loss reloads this server whoever brought it
    /// back: the reconnect loop, which raises <see cref="IAmiConnection.Reconnected"/>, or the caller's own
    /// <c>ConnectAsync</c>, which does not. Over any other <see cref="IAmiConnection"/> only
    /// <see cref="IAmiConnection.Reconnected"/> does. Neither takes a second start, and a session the connection logged
    /// in before this start is the start's to load.
    /// </para>
    /// <para>
    /// None of the start's own awaits resumes on the caller's <see cref="SynchronizationContext"/>: a thread that blocks
    /// on it from a single-threaded context completes, and what the load raises after its first asynchronous step runs
    /// off that context.
    /// </para>
    /// </remarks>
    /// <exception cref="AmiNotConnectedException">
    /// The connection was not established when the start began; or its AMI session ended before the load completed
    /// and the connection will not come back, because automatic reconnection is off, the reconnect gave up, or the
    /// caller ended the connection or connected it again itself. The state is not reported as loaded.
    /// </exception>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var observer = new EventObserver(this);
        _subscription = _connection.Subscribe(observer);
        Volatile.Write(ref _observer, observer);
        _connection.Reconnected += OnReconnected;
        // Subscribed before the load, so that a loss which cuts the load short is announced too.
        if (_connection is AmiConnection amiConnection)
        {
            amiConnection.Lost += OnConnectionLost;
            amiConnection.CallerReconnected += OnCallerReconnected;
            amiConnection.ReconnectSettled += OnReconnectSettled;
            amiConnection.LossDeliveredThrough += OnLossDeliveredThrough;
        }

        // Register observable gauges for live state (all typed as long for consistent metric reporting)
        _instanceMeter.CreateObservableGauge<long>("live.channels.active",
            () => Channels.ChannelCount, description: "Active channels");
        _instanceMeter.CreateObservableGauge<long>("live.queues.count",
            () => Queues.QueueCount, description: "Configured queues");
        _instanceMeter.CreateObservableGauge<long>("live.agents.total",
            () => Agents.AgentCount, description: "Total tracked agents");
        _instanceMeter.CreateObservableGauge<long>("live.agents.available",
            () => Agents.Agents.Count(a => a.State == AgentState.Available),
            description: "Agents in Available state");
        _instanceMeter.CreateObservableGauge<long>("live.agents.on_call",
            () => Agents.Agents.Count(a => a.State == AgentState.OnCall),
            description: "Agents currently on a call");
        _instanceMeter.CreateObservableGauge<long>("live.agents.paused",
            () => Agents.Agents.Count(a => a.State == AgentState.Paused),
            description: "Agents in Paused state");
        _instanceMeter.CreateObservableGauge<long>("live.agents.total_hold_secs",
            () => Agents.Agents.Sum(a => a.TotalHoldTimeSecs),
            unit: "s", description: "Aggregate hold time across all agents since login");
        _instanceMeter.CreateObservableGauge<long>("live.agents.total_talk_secs",
            () => Agents.Agents.Sum(a => a.TotalTalkTimeSecs),
            unit: "s", description: "Aggregate talk time across all agents since login");

        var states = new LoadConnectionStates(_connection);
        try
        {
            await LoadAsync(states, cancellationToken).ConfigureAwait(false);
        }
        catch (AmiNotConnectedException ex) when (states.ReconnectWillReload)
        {
            // The session ended under the load and the connection is reconnecting: OnReconnected, subscribed above,
            // reloads the state once it has. Failing the start would take down a host that the reconnect repairs.
            VerbaraServerLog.InitialLoadInterrupted(_logger, states.AtStop ?? _connection.State, ex.Message);
        }
    }

    private void OnReconnected() => ReloadNewSession(_disposing.Token);

    private void OnReconnectSettled(long session)
    {
        AnnounceSettledTable();
        AnnounceUnreconciledLoss();
    }

    // A table can become covered at a moment no channel read's own completion announces: the end of a pending reconnect,
    // and the exit of an application that waited out its bound behind one that verified the table while it was still
    // counted. Announced here, so that the decisions waiting on a covered table are taken again.
    private void AnnounceSettledTable()
    {
        // A delivery reads its handlers once, so a disposal that began after that read does not unhook this one.
        if (_disposing.IsCancellationRequested || !ChannelTableCovered)
            return;
        ChannelTableSettled?.Invoke(new ChannelSnapshotCompletion(this, Interlocked.Read(ref _reconnects),
            (_connection as AmiConnection)?.FullyBooted));
    }

    /// <summary>
    /// Raised when the channel table becomes covered (<see cref="ChannelTableCovered"/>) at a moment no channel read's
    /// own completion announces: at the end of a pending reconnect, on the connection's notification queue, and when a
    /// channel application that waited out its bound is the last to leave behind one that verified the table, on that
    /// reader's thread. Never raised once the server is being disposed. Separate from
    /// <see cref="ChannelSnapshotCompleted"/>, which a channel read that applied in full raises when it completes.
    /// </summary>
    internal event Action<ChannelSnapshotCompletion>? ChannelTableSettled;

    /// <summary>
    /// The session a caller's own connect brought back after a loss. The connection delivers it behind that loss, for
    /// its current session only, and raises it at most once for a session; a server subscribed twice hears it twice.
    /// </summary>
    private void OnCallerReconnected(long session)
    {
        // The delivery reads its handlers once, so a disposal that began after that read does not unhook this one.
        if (_disposing.IsCancellationRequested)
            return;

        if (Interlocked.Exchange(ref _callerSessionReloaded, session) == session)
            return;

        ReloadNewSession(_disposing.Token);
    }

    // Justification: called from the two event handlers above, which are synchronous up to the first await on purpose.
    // All exceptions are caught in the try/catch below — no unobserved exceptions.
#pragma warning disable VSTHRD100 // Avoid async void — required by Action event delegate
    private int _channelTableVerified;
    private int _channelApplications;
    private long _channelVerifiedSession;
    private Task? _channelVerifiedConnection;
    internal bool ChannelTableComplete => Volatile.Read(ref _channelTableVerified) != 0
        && Volatile.Read(ref _channelApplications) == 0
        && Interlocked.Read(ref _channelVerifiedSession) == Interlocked.Read(ref _reconnects)
        && (_connection is not AmiConnection ami || ReferenceEquals(Volatile.Read(ref _channelVerifiedConnection), ami.FullyBooted));
    // Attachment generations belong to the subscriber. The emitting instance/session lets a new
    // subscription accept a read that was already in flight when that attachment was installed.
    internal event Action<ChannelSnapshotCompletion>? ChannelSnapshotCompleted;
    internal string? PoolId { get; set; }

    /// <summary>
    /// Requests the channel-only snapshot needed by an admission on a table that is not covered
    /// (<see cref="ChannelTableCovered"/>); returns at once on a covered one.
    /// </summary>
    internal ValueTask RequestChannelSnapshotAsync(CancellationToken cancellationToken = default) =>
        ChannelTableCovered ? ValueTask.CompletedTask : ReconcileChannelsAsync(cancellationToken);

    private async void ReloadNewSession(CancellationToken cancellationToken)
#pragma warning restore VSTHRD100
    {
        // The gate the disposal takes once it has cancelled: a reconnect either sees that cancellation and does nothing, or
        // is in what the disposal waits for, so the disposal reads the subscription only after this swap has ended. The
        // connection reads its handlers at delivery, so unhooking alone cannot keep a reconnect out of a disposed server.
        var reload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_deferredLoadsGate)
        {
            if (_disposing.IsCancellationRequested)
                return;
            _deferredLoads.Add(reload.Task);
            ReconnectReload = reload.Task;
        }

        // First, before anything is reloaded or delivered: every event the outage swallowed lies before it.
        Interlocked.Increment(ref _reconnects);
        Volatile.Write(ref _channelTableVerified, 0);
        // The new session's first dialplan step is the session engine's evidence that steps arrive on it.
        Channels.ArmDialplanStepNotice();

        // A new AMI session: the channel reconciliation's first refusal on it is a Warning again.
        Volatile.Write(ref _statusRefusalWarned, 0);
        Volatile.Write(ref _conferenceRefusalWarned, 0);
        LoadConnectionStates? states = null;
        try
        {
            VerbaraServerLog.Reconnected(_logger);

            // The channel table is deliberately NOT cleared here. Clearing it raises no
            // ChannelRemoved, so every consumer holding call state — CallSessionManager first —
            // was never told the channels went away, and a call that ended during the outage
            // stayed "in progress" for the life of the process. RequestInitialStateAsync now
            // buffers Asterisk's snapshot to completion and reconciles the table against it
            // instead, which announces the difference on the event consumers already subscribe to.
            // The queue table is not cleared either: the load's completed QueueStatus reconciles it,
            // keeping each caller still waiting with its join time, and counting left each one gone.
            // Nor are the bridge and conference tables: the load's completed bridge and conference
            // listings reconcile them. Nor is the agents table: the load replaces it, in one step, with its
            // completed Agents list, so that a reload cut short leaves it as it was.

            // The subscription is replaced only when its stream ended (its observer was completed or failed): that stream
            // has nothing left to deliver, so nothing falls between it and the new one. A stream that did not end is still
            // delivering the new session's events, as AmiConnection's does: it keeps its observers across sessions and
            // never ends them. Releasing it there and subscribing again left a window in which an event the pump
            // dispatched reached no observer, and a Hangup lost in it let an older snapshot bring the channel back.
            var current = Volatile.Read(ref _observer);
            if (current is null || current.StreamEnded)
            {
                _subscription?.Dispose();
                var observer = new EventObserver(this);
                _subscription = _connection.Subscribe(observer);
                Volatile.Write(ref _observer, observer);
            }

            // Reload fresh state from Asterisk
            states = new LoadConnectionStates(_connection);
            // What the load raises runs in this flow: a handler there that disposes the server must not wait for this
            // reload, which waits for that handler.
            _ownReload.Value = reload.Task;
            await LoadAsync(states, cancellationToken, replaceAgents: true).ConfigureAwait(false);
        }
        catch (AmiNotConnectedException ex)
        {
            // The reconnected session ended too before the reload completed. That is the connection ending again, not
            // a defect of the reload: a reconnect that follows reloads once more.
            VerbaraServerLog.ReloadInterrupted(_logger, states?.AtStop ?? _connection.State, ex.Message);
        }
        catch (OperationCanceledException) when (_disposing.IsCancellationRequested)
        {
            // The server was disposed while the reload waited for the event pump: nothing is reloaded into it.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            VerbaraServerLog.ReconnectReloadFailed(_logger, ex);
        }
        catch (OutOfMemoryException ex)
        {
            // Caught here, unlike in the catches that have a caller above them: this method is async void, so
            // nothing is above this frame and an exception that leaves it ends the process. The reload is abandoned
            // as any failed one is, and the next reconnect reloads again.
            VerbaraServerLog.ReconnectReloadFailed(_logger, ex);
        }
        finally
        {
            lock (_deferredLoadsGate)
                _deferredLoads.Remove(reload.Task);
            reload.SetResult();
        }
    }

    /// <summary>
    /// Request initial state snapshots from Asterisk.
    /// Sends StatusAction, QueueStatusAction, AgentsAction to populate managers.
    /// <para>
    /// The channel leg is read into a buffer first and reconciled only once that read completed —
    /// see <see cref="ReadChannelSnapshotAsync"/>. On a first load the table is empty and the
    /// reconciliation degenerates to "everything is added", which is exactly what this method did
    /// before; on a post-reconnect reload the difference is what drives the events.
    /// </para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// While Asterisk refuses the queues' or the agents' request because it is still loading its modules, the load
    /// asks again, as <see cref="StartAsync"/> describes.
    /// </para>
    /// <para>
    /// When the AMI session ends before the load completes, the load stops and throws, whether or not the connection
    /// is reconnecting. It reads its session before each request and each list it applies, so from there it sends
    /// nothing more, even when the connection is already on a newer session, and it applies no further list, so it ends
    /// no call on what it read last. What it had applied while the session was up stays until the next load, and it
    /// never returns as if the state it holds were complete. <see cref="StartAsync"/>, by contrast, returns when the
    /// reconnect loop's reload will follow.
    /// </para>
    /// <para>
    /// The agents are applied last, from a completed <c>Agents</c> list, behind the same wait as the other lists. This
    /// load adds what the list reports and leaves an agent the list omits; only the reload after a reconnect replaces
    /// the table, in one step, so that until then it reads what it held. Over an <see cref="AmiConnection"/> a list cut
    /// short or refused changes nothing; over any other connection, a wrapper included, the list counts as delivered. No
    /// load raises <see cref="AgentManager.AgentLoggedOff"/> for an agent it finds gone. An agent an event named after the
    /// list was asked for stays as that event left it: its row is older.
    /// </para>
    /// <para>
    /// When Asterisk refuses the <c>Status</c> request, as it does for an AMI user whose write classes allow none of
    /// <c>system</c>, <c>call</c> or <c>reporting</c>, the load does not throw and removes no channel: it logs the refusal
    /// at <c>Warning</c> and goes on to the queues and the agents. A channel that ended unseen stays in the table until
    /// a load whose <c>Status</c> is answered. Only an <see cref="AmiConnection"/> reports the refusal; over any other
    /// <see cref="IAmiConnection"/> it reads as a snapshot with no channels.
    /// </para>
    /// <para>
    /// Over an <see cref="AmiConnection"/>, before a completed listing removes anything, the load waits until the
    /// connection has delivered to its handlers every event it received before that listing ended, so that a
    /// <c>Hangup</c> or a leave still queued behind a slow handler is applied first, as what it is. It waits for at most
    /// 10 s in all. When that runs out, the listings apply only what they add, a <c>Warning</c> is logged, and once the
    /// load has completed it schedules one full reload. Called from inside an event handler, the load does not wait: the
    /// handler holds the delivery it would wait for. A conference listing Asterisk answers <c>No active conferences.</c>
    /// waits the same way, for every event received before that answer. Disposing the server during the wait ends it: the
    /// load then throws <see cref="OperationCanceledException"/> and reconciles nothing more.
    /// </para>
    /// </remarks>
    /// <exception cref="AmiNotConnectedException">
    /// The connection is not established, or its AMI session ended before the load completed.
    /// </exception>
    public ValueTask RequestInitialStateAsync(CancellationToken cancellationToken = default) =>
        LoadAsync(new LoadConnectionStates(_connection), cancellationToken);

    /// <summary>
    /// Asks Asterisk for its channel snapshot (<c>Status</c>), reads it to completion and reconciles the channel table
    /// against it: the channel part of <see cref="RequestInitialStateAsync"/>, and nothing else. It requests neither the
    /// queues nor the agents, and clears no manager.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The reconciliation holds to the rules of a load's channels. A channel the completed snapshot omits is removed, as
    /// a reload removes it: <see cref="ChannelManager.ChannelRemoved"/> is raised for it and its hangup cause is left as
    /// it was, since no hangup was observed, so a session manager attached to this server ends its call with no cause.
    /// A channel the snapshot lists and the table does not hold is admitted as the snapshot reports it, not as a new
    /// channel. A channel admitted after the snapshot was requested is not removed, since the snapshot could not list
    /// it, and a channel seen to hang up after the request is not brought back.
    /// </para>
    /// <para>
    /// A snapshot that did not complete reconciles nothing: one the token cancelled throws
    /// <see cref="OperationCanceledException"/>, and one whose AMI session ended throws
    /// <see cref="AmiNotConnectedException"/>. A <c>Status</c> Asterisk refused, as it does for an AMI user whose write
    /// classes allow none of <c>system</c>, <c>call</c> or <c>reporting</c>, reconciles nothing and does not throw. The
    /// refusal is logged at <c>Warning</c> the first time in an AMI session and at <c>Debug</c> after that, so a caller
    /// that runs this periodically is warned once per session. Only a connection that reports how an action ended (an
    /// <see cref="AmiConnection"/>, or a wrapper that forwards <see cref="IAmiConnection.ReportsEventActionOutcome"/> and
    /// the outcome overload) tells a refusal or an ended session from an empty answer; over any other
    /// <see cref="IAmiConnection"/> both read as a snapshot with the channels listed so far.
    /// </para>
    /// <para>
    /// It checks nothing about the server's own life, exactly as <see cref="RequestInitialStateAsync"/> does: before
    /// <see cref="StartAsync"/> and after <see cref="DisposeAsync"/> it reconciles the table over the connection as
    /// it would at any other time. It is not serialized with a load, the reload after a reconnect, or another call of
    /// itself: each read keeps its own window, so neither removes a channel the other's snapshot could not list, nor
    /// brings back one the other saw leave.
    /// </para>
    /// <para>
    /// Over an <see cref="AmiConnection"/>, before the completed snapshot removes anything, it waits until the connection
    /// has delivered to its handlers every event it received before <c>StatusComplete</c>, so that a <c>Hangup</c> still
    /// queued behind a slow handler ends its call with its own cause. It waits for at most 10 s; when that runs out it
    /// only admits what the snapshot lists, removes nothing and logs a <c>Warning</c>. Called from inside an event
    /// handler it does not wait, since that handler holds the delivery it would wait for, and says so at <c>Debug</c>.
    /// </para>
    /// <para>
    /// It is traced as a <c>live channel-reconcile</c> activity, tagged with the channels held once it has reconciled
    /// (<c>live.channels</c>) and, for a refused <c>Status</c>, with Asterisk's message (<c>live.status.refused</c>); its
    /// result is logged at <c>Debug</c>. It is never reported as a state load.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Cancels the read; a cancelled read reconciles nothing.</param>
    /// <exception cref="AmiNotConnectedException">
    /// The connection is not established, or its AMI session ended before the snapshot could be reconciled: while it was
    /// being read, or while the reconciliation waited for the delivery of a snapshot read to its end. A session replaced
    /// during that wait counts, although the connection is up by then.
    /// </exception>
    public async ValueTask ReconcileChannelsAsync(CancellationToken cancellationToken = default)
    {
        using var activity = LiveActivitySource.StartChannelReconcile(PoolId);

        var states = new LoadConnectionStates(_connection);
        var session = _connection is AmiConnection ami ? new LoadSession(ami, TimeProvider) : null;
        bool reconciled;
        try
        {
            reconciled = await ReconcileChannelTableAsync(
                    session, states, activity, ChannelReader.Reconciliation, new Barriers(), cancellationToken)
                .ConfigureAwait(false) is not null;
        }
        catch (AmiNotConnectedException) when (states.AtStop is null && states.BeganOnASession)
        {
            // The connection refused the send because the session had ended: the reconciliation stops, as a load does,
            // in the same words. One that began on no session keeps the connection's own exception.
            throw states.Stop("the live channel reconciliation could not send Status, because its AMI session had ended");
        }

        VerbaraServerLog.ChannelsReconciled(_logger, Channels.ChannelCount, statusRefused: !reconciled);
        LiveActivitySource.SetChannelReconcileResult(activity, Channels.ChannelCount);
    }

    /// <summary>
    /// Asks Asterisk for its queue snapshot (<c>QueueStatus</c>), reads it to completion and reconciles the queue table
    /// against it: the queue part of <see cref="RequestInitialStateAsync"/>, and nothing else. It requests neither the
    /// channels, the bridges, the conference rooms nor the agents, does not reconnect, and clears no manager.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asterisk sends no event when a queue is created after Live's load, by a reload of its static configuration or a
    /// realtime insert, so Live does not hold such a queue until it lists the queues again. This is the explicit way to
    /// do that without reconnecting: a queue the completed snapshot lists and the table does not hold is admitted with
    /// its parameters, its members and its waiting callers, the callers as snapshot entries
    /// (<see cref="Queues.AsteriskQueueEntry.FromSnapshot"/>, with the <c>Wait</c> Asterisk reported). Nothing here
    /// discovers a queue Asterisk never lists, and no caller's earlier wait is invented.
    /// </para>
    /// <para>
    /// Over an <see cref="AmiConnection"/> Live also asks on its own, for one queue: when a queue event (a caller's join,
    /// leave or abandonment, a member's addition, removal, pause or device state) names a queue the table holds no listing
    /// of, it sends <c>QueueStatus</c> for that queue alone, outside the event's handler, and admits what the answer lists
    /// of that queue, as this call admits it, removing nothing. It asks once per queue name, in any letter case, while one
    /// such request is in flight on an AMI session; a request that did not complete is asked again at the next event, and
    /// one Asterisk answered with no row of the queue is not asked again on that session. A queue that sends no event is
    /// found only by this call, or by the reload after the next reconnect: nothing polls.
    /// </para>
    /// <para>
    /// It asks for a queue alone only once a listing of every queue on that AMI session (the start's load, a reconnect's
    /// reload, or this call) has ended, and never while one is read. A listing ends however it ends: applied, refused by
    /// Asterisk, or cut short by its token or by a failure while it was applied. A load on that session that
    /// ended before its listing (an earlier step threw, or its token was cancelled) counts as one that ended. Only a
    /// listing or a load whose AMI session ended first leaves that session asking for no queue alone; the next
    /// session's reload lists the queues. An event that names a queue before or during that listing waits for it to end,
    /// and its queue is then asked for alone only if the table still holds no listing of it. So a start or a reconnect
    /// whose listing was applied in full sends one <c>QueueStatus</c> for every queue, not one per queue its events name;
    /// one whose listing was not sends one more <c>QueueStatus</c> for each named queue the table does not hold listed.
    /// A queue whose own <c>QueueStatus</c> was already on its way when a listing of every queue began may still be asked
    /// once after that listing listed it; that answer only admits what the table already holds.
    /// A refused targeted listing marks nothing: Asterisk registers <c>QueueStatus</c> with no permission class, so it
    /// refuses it only while <c>app_queue</c> is not loaded or Asterisk is shutting down, and the next event naming the
    /// queue asks again. A queue taken out of the table by <see cref="QueueManager.RemoveQueue"/> or
    /// <see cref="QueueManager.Clear"/> is asked for again, with its members and waiting callers, at the next event that
    /// names it.
    /// </para>
    /// <para>
    /// The agents of the <c>Agent/</c> memberships it adds, removes or changes are settled as a live member event settles
    /// them: <see cref="AgentManager.AgentStateChanged"/> is raised once for an agent whose state changed, and not for an
    /// agent logged off or on a call; no agents listing is asked. A handler of the queue table or of
    /// <see cref="AgentManager.AgentStateChanged"/> that throws stops neither: its failure is counted on
    /// <c>live.queues.subscriber_faults</c> or <c>live.agents.subscriber_faults</c> and logged at Warning, the other
    /// agents are still settled, and nothing is thrown from this call. They are settled also when applying the snapshot fails, for what was applied before it; that failure
    /// then leaves this call.
    /// </para>
    /// <para>
    /// The reconciliation holds to the rules of a load's queues. A held caller the snapshot still lists keeps its entry
    /// and its <see cref="Queues.AsteriskQueueEntry.JoinedAt"/>, and no join is counted for it again. A held caller the
    /// completed snapshot omits, and whose join was handled before the snapshot was asked for, leaves the table counted
    /// left with no wait sample (<see cref="Queues.AsteriskQueueEntry.LeaveNotObserved"/>); a queue the snapshot omits is
    /// removed once it holds no caller; a member a listed queue holds and the snapshot omits is removed. A caller who
    /// joined, or a member added, after the request is kept, and one seen leaving after the request is not brought back.
    /// A session manager attached to this server is told of the completed snapshot, as after a load, once the snapshot
    /// was applied in full.
    /// </para>
    /// <para>
    /// A snapshot that did not complete reconciles nothing: one the token cancelled before it was applied throws
    /// <see cref="OperationCanceledException"/>, and one whose AMI session ended throws
    /// <see cref="AmiNotConnectedException"/>. A token cancelled once the snapshot was applied changes nothing: the call
    /// returns, and the callers it admitted are announced as below. A <c>QueueStatus</c> Asterisk refused reconciles
    /// nothing and does not throw.
    /// Over an <see cref="AmiConnection"/>, before the completed snapshot removes anything, it waits, for at most 10 s,
    /// until the connection has delivered to its handlers every event it received before <c>QueueStatusComplete</c>; when
    /// that runs out it only admits what the snapshot lists, removes nothing, logs a <c>Warning</c>, and announces the
    /// callers it admitted once the delivery has caught up. Called from inside an event handler it does not wait. It is
    /// not serialized with a load or another call of itself: each read keeps its own window. Its result is logged at
    /// <c>Debug</c>; it is never reported as a state load.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">
    /// Cancels the read; a read cancelled before its snapshot was applied reconciles nothing.
    /// </param>
    /// <exception cref="AmiNotConnectedException">
    /// The connection is not established, or its AMI session ended before the snapshot could be reconciled.
    /// </exception>
    public async ValueTask ReconcileQueuesAsync(CancellationToken cancellationToken = default)
    {
        var states = new LoadConnectionStates(_connection);
        var session = _connection is AmiConnection ami ? new LoadSession(ami, TimeProvider) : null;
        var barriers = new Barriers { Session = session };
        var transferred = false;
        bool applied;
        // The member interfaces the read applied or removed, collected as each write commits: a load settles its agents
        // in its own agents step, this refresh has none, so it settles them itself once the table writes are done.
        var touched = new HashSet<string>(StringComparer.Ordinal);
        Exception? settleFailure;
        try
        {
            // A cancellation after the snapshot was applied is not reported: the table is reconciled, and the callers a
            // wait that ran out admitted are still to be announced.
            applied = await LoadQueuesAsync(session, states, activity: null, barriers, QueueReconcileReader,
                cancellationToken, touched).ConfigureAwait(false);
            transferred = true;
        }
        catch (AmiNotConnectedException) when (states.AtStop is null && states.BeganOnASession)
        {
            throw states.Stop($"the {QueueReconcileReader} could not send QueueStatus, because its AMI session had ended");
        }
        finally
        {
            if (!transferred)
                barriers.QueueReports?.Dispose();

            // Also when a row or the completion threw: what was committed before is settled. Outside
            // every queue lock and the window gate, as the live member routes settle.
            settleFailure = SettleAgentMembers(touched);
            if (settleFailure is not null && !transferred)
            {
                // The read's own failure leaves the call; a failure settling the agents is not lost.
                VerbaraServerLog.AgentSettleFailedAfterListingFailure(_logger, settleFailure);
                settleFailure = null;
            }
        }

        // A wait that ran out leaves the callers it admitted to be announced once the pump has caught up; no full reload
        // is scheduled, since this refresh asks for the queues alone.
        if (barriers.QueueReports is not null)
            ScheduleDeferredOwner(barriers, reload: false);

        VerbaraServerLog.QueuesReconciled(_logger, Queues.QueueCount, refused: !applied);
        if (settleFailure is not null)
            ExceptionDispatchInfo.Capture(settleFailure).Throw();
    }

    /// <summary>What a <see cref="ReconcileQueuesAsync"/> is called in the exceptions and logs of its read.</summary>
    private const string QueueReconcileReader = "live queue reconciliation";

    /// <summary>What a targeted discovery is called in the exceptions and logs of its read.</summary>
    private const string QueueDiscoveryReader = "live queue discovery";

    /// <summary>The discovery in flight for <paramref name="queueName"/>; a completed task when none is. For tests.</summary>
    internal Task PendingQueueDiscovery(string queueName)
    {
        lock (_discoveryGate)
            return _discoveries.TryGetValue(queueName, out var discovery) ? discovery.Run : Task.CompletedTask;
    }

    /// <summary>The relief listing in flight for <paramref name="roomNumber"/>; a completed task when none is. For tests.</summary>
    internal Task PendingReliefListing(string roomNumber)
    {
        lock (_reliefGate)
            return _reliefListings.TryGetValue(roomNumber, out var listing) ? listing.Run : Task.CompletedTask;
    }

    /// <summary>How many deferred loads, discoveries and relief listings the server still tracks. For tests.</summary>
    internal int DeferredLoadCount
    {
        get
        {
            lock (_deferredLoadsGate)
                return _deferredLoads.Count;
        }
    }

    /// <summary>How many discoveries are in flight. For tests.</summary>
    internal int PendingQueueDiscoveryCount
    {
        get
        {
            lock (_discoveryGate)
                return _discoveries.Count;
        }
    }

    /// <summary>One targeted listing of one queue on one AMI session.</summary>
    private sealed class QueueDiscovery(string name, LoadSession session)
    {
        public string Name { get; } = name;

        public LoadSession Session { get; } = session;

        // Whether the completed answer carried a row of the queue: read once the listing returned.
        public bool ListedTarget { get; set; }

        public Task Run { get; set; } = Task.CompletedTask;
    }

    /// <summary>
    /// Called on the event dispatch, after an event naming <paramref name="queueName"/> was applied. When the table holds no
    /// listing of that queue, asks for that queue's listing alone, once per name and AMI session, outside the dispatch;
    /// see <see cref="DiscoverQueueAsync"/>. Only over the SDK's own <see cref="AmiConnection"/>, whose session it scopes
    /// the request to. Almost every call is one lookup that finds the queue listed.
    /// </summary>
    private void NoteQueueNamed(string queueName)
    {
        if (queueName.Length == 0 || Queues.HoldsListingOf(queueName) || _connection is not AmiConnection ami)
            return;

        lock (_discoveryGate)
        {
            EnterDiscoverySessionLocked(ami.FullyBooted);
            if (_unlistedQueues.Contains(queueName) || _discoveries.ContainsKey(queueName))
                return;

            // Before the session's first listing of every queue has ended, and while one is read, that listing is what
            // finds the queue: the name waits for it to end.
            if (!_sessionQueuesListed || _fullQueueListingsOpen > 0)
            {
                _namedDuringListing.Add(queueName);
                return;
            }

            StartDiscoveryLocked(ami, queueName);
        }
    }

    /// <summary>
    /// Moves the discovery state to <paramref name="session"/> when it is not the one held: what the old session asked,
    /// learned or was waiting for does not apply, and its discoveries in flight end with it.
    /// </summary>
    private void EnterDiscoverySessionLocked(Task session)
    {
        if (ReferenceEquals(session, _discoverySession))
            return;

        _discoverySession = session;
        _discoveries.Clear();
        _unlistedQueues.Clear();
        _namedDuringListing.Clear();
        _sessionQueuesListed = false;
        _fullQueueListingsOpen = 0;
    }

    /// <summary>Registers and starts the targeted listing of <paramref name="queueName"/>; under the discovery gate.</summary>
    private void StartDiscoveryLocked(AmiConnection ami, string queueName)
    {
        lock (_deferredLoadsGate)
        {
            if (_disposing.IsCancellationRequested)
                return;

            var discovery = new QueueDiscovery(queueName, new LoadSession(ami, TimeProvider));
            _discoveries[queueName] = discovery;
            // Outside the dispatch, with no execution context of this handler: the listing waits for the dispatch
            // to pass its last row, so it must never run on, or as part of, the handler that asked for it.
            var flow = ExecutionContext.SuppressFlow();
            try
            {
                discovery.Run = Task.Run(() => DiscoverQueueAsync(discovery), CancellationToken.None);
            }
            finally
            {
                flow.Undo();
            }
            _deferredLoads.Add(discovery.Run);
            _ = discovery.Run.ContinueWith(completed =>
            {
                lock (_deferredLoadsGate)
                    _deferredLoads.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// A listing of every queue begins on <paramref name="session"/>: until it ends, no queue is asked for alone on it.
    /// Returns whether it was counted, which it is only on the connection's current session.
    /// </summary>
    private bool BeginFullQueueListing(LoadSession session)
    {
        lock (_discoveryGate)
        {
            if (!ReferenceEquals(session.FullyBooted, session.Connection.FullyBooted))
                return false;

            EnterDiscoverySessionLocked(session.FullyBooted);
            _fullQueueListingsOpen++;
            return true;
        }
    }

    /// <summary>
    /// A listing of every queue counted by <see cref="BeginFullQueueListing"/> ended, however it ended: applied, refused,
    /// or cut short by its token or by a failure while it was applied. See <see cref="OpenDiscoveryLocked"/>.
    /// </summary>
    private void EndFullQueueListing(LoadSession session)
    {
        lock (_discoveryGate)
        {
            if (!ReferenceEquals(session.FullyBooted, _discoverySession))
                return;

            _fullQueueListingsOpen--;
            OpenDiscoveryLocked(session);
        }
    }

    /// <summary>
    /// A load on <paramref name="session"/> ended, whichever step it reached. One that ended before its listing of every
    /// queue (a step before it threw, or its token was cancelled) has no listing to open the session, and none follows on
    /// that session but a <see cref="ReconcileQueuesAsync"/>: it opens the session as an ended listing does, unless the
    /// session ended. For a load whose listing ended, the session is already open and this changes nothing.
    /// </summary>
    private void EndLoadOnSession(LoadSession session)
    {
        lock (_discoveryGate)
        {
            if (!session.IsCurrent)
                return;

            EnterDiscoverySessionLocked(session.FullyBooted);
            OpenDiscoveryLocked(session);
        }
    }

    /// <summary>
    /// Opens <paramref name="session"/> to targeted discovery, unless it has ended: a session that ended stays shut, and
    /// the next one's reload lists the queues. Once no listing of every queue is read, each name an event gave meanwhile is
    /// asked for, if the table still holds no listing of it. Under the discovery gate.
    /// </summary>
    private void OpenDiscoveryLocked(LoadSession session)
    {
        if (session.IsCurrent)
            _sessionQueuesListed = true;
        if (!_sessionQueuesListed || _fullQueueListingsOpen > 0 || _namedDuringListing.Count == 0)
            return;

        string[] named = [.. _namedDuringListing];
        _namedDuringListing.Clear();
        foreach (var queueName in named.Where(name => !Queues.HoldsListingOf(name) && !_unlistedQueues.Contains(name)
            && !_discoveries.ContainsKey(name)))
        {
            StartDiscoveryLocked(session.Connection, queueName);
        }
    }

    /// <summary>
    /// The targeted listing of one queue an event named: <c>QueueStatus</c> with its <c>Queue</c>, read in a queue read
    /// window as a load's is, behind the same wait for the dispatch. It only admits: the queue's parameters, members and
    /// waiting callers, never a row of another queue; it removes nothing and completes no snapshot. It then settles the
    /// agents of the memberships it admitted. It never throws: a session that ends or a server disposed during it applies
    /// nothing more, and any other failure is logged. A completed answer with no row of the queue marks the name as
    /// unlisted on the session; any other end releases the name, so the next event naming it asks again.
    /// </summary>
    private async Task DiscoverQueueAsync(QueueDiscovery discovery)
    {
        var completed = false;
        try
        {
            if (!discovery.Session.IsCurrent)
                return;

            VerbaraServerLog.QueueDiscoveryAsked(_logger, discovery.Name);
            var states = new LoadConnectionStates(_connection);
            var barriers = new Barriers { Session = discovery.Session };
            var touched = new HashSet<string>(StringComparer.Ordinal);
            var transferred = false;
            var applied = false;
            try
            {
                applied = await LoadQueuesAsync(discovery.Session, states, activity: null, barriers, QueueDiscoveryReader,
                    _disposing.Token, touched, discovery).ConfigureAwait(false);
                transferred = true;
            }
            catch (OperationCanceledException) when (_disposing.IsCancellationRequested)
            {
                VerbaraServerLog.QueueDiscoveryEnded(_logger, discovery.Name);
            }
            catch (AmiNotConnectedException)
            {
                VerbaraServerLog.QueueDiscoveryEnded(_logger, discovery.Name);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                VerbaraServerLog.QueueDiscoveryFailed(_logger, discovery.Name, ex);
            }
            finally
            {
                if (!transferred)
                    barriers.QueueReports?.Dispose();

                // What was committed is settled, also when applying the listing threw: in this task, never on the dispatch.
                if (SettleAgentMembers(touched) is { } settleFailure)
                    VerbaraServerLog.QueueDiscoveryFailed(_logger, discovery.Name, settleFailure);
            }

            if (!transferred)
                return;

            // A wait that ran out leaves the callers it admitted to be announced once the pump has caught up.
            if (barriers.QueueReports is not null)
                ScheduleDeferredOwner(barriers, reload: false);
            completed = applied;
            VerbaraServerLog.QueueDiscoveryFinished(_logger, discovery.Name, discovery.ListedTarget, refused: !applied);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            VerbaraServerLog.QueueDiscoveryFailed(_logger, discovery.Name, ex);
        }
        finally
        {
            // Only the discovery the table still holds for the name releases it or marks it: a new session cleared the
            // old session's, and may hold a discovery of its own for the same name.
            lock (_discoveryGate)
            {
                if (_discoveries.TryGetValue(discovery.Name, out var held) && ReferenceEquals(held, discovery))
                {
                    _discoveries.Remove(discovery.Name);
                    if (completed && !discovery.ListedTarget)
                        _unlistedQueues.Add(discovery.Name);
                }
            }
        }
    }

    /// <summary>The relief listing of one conference, over the connection it was asked on.</summary>
    private sealed class ReliefListing(string conference, AmiConnection connection)
    {
        public string Conference { get; } = conference;

        public AmiConnection Connection { get; } = connection;

        public Task Run { get; set; } = Task.CompletedTask;
    }

    /// <summary>What a relief listing is called in the exceptions and logs of its read.</summary>
    private const string ReliefListingReader = "live conference relief listing";

    /// <summary>
    /// Called on the event dispatch for a <c>Hangup</c> whose <c>Cause</c> is present and reads <c>0</c>. When it names
    /// a held conference participant, the participant leaves its room (<see cref="ConferenceManager.OnReliefSignature"/>)
    /// and the room's listing is asked for, outside the dispatch; over a connection that cannot carry that listing, the
    /// relief resolves at once as a listing that did not complete.
    /// </summary>
    private void NoteReliefSignature(string? channel, string? uniqueId)
    {
        if (Conferences.OnReliefSignature(channel, uniqueId) is not { } conference)
            return;

        if (_connection is not AmiConnection ami)
        {
            Conferences.FailReliefs(conference);
            return;
        }

        bool started;
        lock (_reliefGate)
        {
            // The listing in flight lists the room again for as long as a relief is pending there when one resolves.
            if (_reliefListings.ContainsKey(conference))
                return;

            started = StartReliefListingLocked(new ReliefListing(conference, ami));
        }

        // A server being disposed lists nothing more; the relief resolves here, outside every gate of this server.
        if (!started)
            Conferences.FailReliefs(conference);
    }

    /// <summary>Registers and starts a relief listing; under the relief gate. False on a server being disposed.</summary>
    private bool StartReliefListingLocked(ReliefListing listing)
    {
        lock (_deferredLoadsGate)
        {
            if (_disposing.IsCancellationRequested)
                return false;

            _reliefListings[listing.Conference] = listing;
            // Outside the dispatch, with no execution context of the handler: the listing waits for the dispatch to pass
            // its last row, so it must never run on, or as part of, the dispatch that asked for it.
            var flow = ExecutionContext.SuppressFlow();
            try
            {
                listing.Run = Task.Run(() => ListReliefsAsync(listing), CancellationToken.None);
            }
            finally
            {
                flow.Undo();
            }

            _deferredLoads.Add(listing.Run);
            _ = listing.Run.ContinueWith(completed =>
            {
                lock (_deferredLoadsGate)
                    _deferredLoads.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return true;
        }
    }

    /// <summary>
    /// Lists the room until its reliefs resolve: again, as a first listing, when a relief of the room was signed while a
    /// listing was in flight; once more, as the last listing, when a first listing showed no new channel; and again when
    /// a relief is still pending in the room once a listing resolved, because it was signed after that listing resolved.
    /// The count of listings follows from the answers and from whether each signature was handled before the listing in
    /// flight resolved. Two reliefs whose signatures are both handled before one listing resolves take two listings when
    /// the second shows a new channel. A signature handled only after that listing resolved is not its to resolve: its
    /// relief takes listings of its own, as a relief signed alone does, and when the resolved listing already admitted
    /// its successor the first of them admits and announces nothing.
    /// </summary>
    private async Task ListReliefsAsync(ReliefListing listing)
    {
        var lastListing = false;
        while (true)
        {
            switch (await ListReliefOnceAsync(listing, lastListing).ConfigureAwait(false))
            {
                case ReliefOutcome.SignedDuringListing:
                    lastListing = false;
                    continue;
                case ReliefOutcome.NoNewChannel:
                    lastListing = true;
                    continue;
            }

            if (ReliefListingResolved is { } resolved)
                await resolved(listing.Conference).ConfigureAwait(false);

            // Under the relief gate, so a signature either finds this listing still registered (and its relief pending
            // here) or registers a listing of its own.
            lock (_reliefGate)
            {
                if (Conferences.PendingReliefCount(listing.Conference) == 0)
                {
                    _reliefListings.Remove(listing.Conference);
                    return;
                }
            }

            lastListing = false;
        }
    }

    /// <summary>
    /// One relief listing: <c>ConfbridgeList</c> for that conference alone, read in a window opened before it is sent and
    /// applied once the dispatch has passed its last row, as a reload's listing is. It only admits, and resolves every
    /// relief pending in the room (<see cref="ConferenceManager.ResolveReliefs"/>), unless another relief of the room was
    /// signed while it was in flight or, short of the <paramref name="lastListing"/>, it shows no new channel. A listing
    /// that is refused, fails, is cancelled or is cut short by its session's end resolves every pending relief of the
    /// room as a leave not observed (<see cref="ConferenceManager.FailReliefs"/>) and reads as resolved. It never throws.
    /// </summary>
    private async Task<ReliefOutcome> ListReliefOnceAsync(ReliefListing listing, bool lastListing)
    {
        var conference = listing.Conference;
        var resolved = false;
        var outcome = ReliefOutcome.Resolved;
        Exception? failure = null;
        using var window = Conferences.OpenReliefWindow(conference);
        try
        {
            var session = new LoadSession(listing.Connection, TimeProvider);
            if (session.IsCurrent && !_disposing.IsCancellationRequested)
            {
                VerbaraServerLog.ReliefListingAsked(_logger, conference);
                var states = new LoadConnectionStates(_connection);
                var mark = new ListSnapshotMark();
                var answer = await ReadListingAsync(new ConfbridgeListAction { Conference = conference }, "ConfbridgeList",
                    session, states, mark, _disposing.Token).ConfigureAwait(false);
                if (TryReadConferenceListing("ConfbridgeList", answer, out var complete) && complete)
                {
                    // Nothing is removed: a barrier that runs out still admits, as a reload's listing does.
                    await AwaitBarrierAsync(session, mark is { CompleteOrdinal: > 0 } ? mark : null, "ConfbridgeList",
                        states, ReliefListingReader, activity: null, new Barriers { Session = session }, _disposing.Token)
                        .ConfigureAwait(false);
                    var rows = answer.Events
                        .OfType<ConfbridgeListEvent>()
                        .Where(row => !string.IsNullOrEmpty(row.Channel)
                            && (row.Conference is null || string.Equals(row.Conference, conference, StringComparison.Ordinal)))
                        .Select(static row => new ConferenceSnapshotParticipant(
                            row.Channel!, row.Uniqueid ?? row.UniqueId, AmiBoolean.Parse(row.Muted), AmiBoolean.Parse(row.Talking)))
                        .ToList();
                    outcome = Conferences.ResolveReliefs(window, conference, rows, lastListing);
                    resolved = true;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failure = ex;
        }
        finally
        {
            if (!resolved)
            {
                VerbaraServerLog.ReliefListingNotCompleted(_logger, conference, failure);
                Conferences.FailReliefs(conference);
            }
        }

        return outcome;
    }

    /// <summary>A completed listing of every queue: every name it did not list is worth asking for again.</summary>
    private void ForgetUnlistedQueues()
    {
        lock (_discoveryGate)
            _unlistedQueues.Clear();
    }

    /// <summary>Who reads a channel snapshot: a load, or <see cref="ReconcileChannelsAsync"/>.</summary>
    /// <param name="Name">What the reader is called in the exception a session ending under it throws.</param>
    /// <param name="MetricName">The load or reconciliation label carried by the refusal counter.</param>
    /// <param name="WarnsOncePerSession">
    /// Whether a refused <c>Status</c> is a <c>Warning</c> only the first time in an AMI session: a load warns every time.
    /// </param>
    private sealed record ChannelReader(string Name, string MetricName, bool WarnsOncePerSession)
    {
        public static readonly ChannelReader Load = new("live state load", "load", WarnsOncePerSession: false);

        public static readonly ChannelReader Reconciliation = new("live channel reconciliation", "reconciliation", WarnsOncePerSession: true);
    }

    /// <summary>
    /// The channel half shared by a load and <see cref="ReconcileChannelsAsync"/>: open the read window, read the
    /// <c>Status</c> snapshot inside it and reconcile the table against it. Returns the completed snapshot, or
    /// <see langword="null"/> when Asterisk refused the <c>Status</c>, which reconciles nothing.
    /// </summary>
    private async ValueTask<List<ChannelSnapshotEntry>?> ReconcileChannelTableAsync(LoadSession? session, LoadConnectionStates states,
        Activity? activity, ChannelReader reader, Barriers barriers, CancellationToken cancellationToken)
    {
        // Whether the read covers the loss it samples, on its span: false until it has proven it.
        var traced = ReferenceEquals(reader, ChannelReader.Reconciliation) ? activity : null;
        LiveActivitySource.SetReconcileCovered(traced, false);

        if (ChannelReadBegun is { } begun)
            await begun().ConfigureAwait(false);

        // Counted before its window opens and until after the window has closed, so the read is counted at every instant
        // at which it can still admit a channel another read's window would keep. Its loss sample is taken in the same
        // step: a read opened later never carries an older sample.
        var (sampled, received, count) = OpenChannelRead(session);
        try
        {
            return await ReadAndApplyChannelSnapshotAsync(session, states, activity, traced, reader, barriers, sampled,
                received, count, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            LowerChannelRead();
        }
    }

    private async ValueTask<List<ChannelSnapshotEntry>?> ReadAndApplyChannelSnapshotAsync(LoadSession? session,
        LoadConnectionStates states, Activity? activity, Activity? traced, ChannelReader reader, Barriers barriers,
        EventLossEpoch sampled, (long Session, long Ordinal) received, (long Opening, bool Overlapped) count,
        CancellationToken cancellationToken)
    {
        // Buffer first, then reconcile: a snapshot that throws, is cancelled or never completes must leave every held
        // channel alone, and it can only do that if nothing was mutated while it was being read.
        // A Status Asterisk refused yields no snapshot: a refusal is no evidence that any channel is gone, so the table
        // is left as it is.
        // The read window opens before Status is sent and covers the read and the reconciliation only. While it is open,
        // every hangup the event observer delivers is recorded for it, so a channel the answer still lists after it hung
        // up is not brought back. It is closed on every way out of them — completed, refused, thrown, cancelled or ended
        // with the session — so nothing it keeps outlives this snapshot.
        var channelSession = Interlocked.Read(ref _reconnects);
        var channelConnection = (_connection as AmiConnection)?.FullyBooted;
        using var window = Channels.OpenReadWindow();
        window.ReceivedThrough = received;

        // The request mark, sampled before Status is sent, so no later than any row the snapshot reports: every channel
        // the reconciliation admits carries it. None over a connection that is not the SDK's.
        window.Origin = ReadSessionLossMark() is { } requestMark ? new ChannelSnapshotOrigin(requestMark) : null;
        var mark = session is not null ? new ListSnapshotMark() : null;
        var channelSnapshot = await ReadChannelSnapshotAsync(session, mark, states, activity, reader, cancellationToken)
            .ConfigureAwait(false);
        if (channelSnapshot is null)
        {
            Volatile.Write(ref _channelTableVerified, 0);
            return null;
        }

        // Before the snapshot removes anything, the pump dispatches every event received before StatusComplete, so a
        // Hangup still queued then removes its channel first, as the hangup it is. The window stays open while it waits.
        var full = await AwaitBarrierAsync(session, mark, "Status", states, reader.Name, activity, barriers, cancellationToken)
            .ConfigureAwait(false);

        // Overlapped when another read was in flight at this one's count, or was counted at any time before this one
        // begins to apply: a read counted after the apply began sent its Status after this read's StatusComplete.
        var overlapped = count.Overlapped || ChannelReadRaisedSince(count.Opening);
        Interlocked.Increment(ref _channelApplications);
        try
        {
            Volatile.Write(ref _channelTableVerified, 0);
            Channels.ReconcileWithSnapshot(channelSnapshot, window, removeAbsent: full);
            Volatile.Write(ref _channelVerifiedConnection, channelConnection);
            Interlocked.Exchange(ref _channelVerifiedSession, channelSession);
            Volatile.Write(ref _channelTableVerified, full && channelSession == Interlocked.Read(ref _reconnects) ? 1 : 0);
            if (ChannelApplicationWritten is { } written)
                await written(full).ConfigureAwait(false);

            // The read covers its sample only when it completed on the session it began on, its wait was reached (not
            // run out, not skipped inside a dispatch), it kept no channel received before its Status, and no other read
            // overlapped it. Published before the completion is raised, so its handlers read the table covered.
            var reached = full && !barriers.SkippedInDispatch && mark is { CompleteOrdinal: > 0 };
            var covers = reached && !overlapped && window.StaleKept == 0
                && session is { IsCurrent: true }
                && received.Session == sampled.AmiSession
                && session.Connection.CurrentEventLossMark.Session == sampled.AmiSession
                && channelSession == sampled.Reconnects
                && Interlocked.Read(ref _reconnects) == sampled.Reconnects;
            if (covers)
                PublishCoveredEpoch(count.Opening, sampled);

            LiveActivitySource.SetReconcileCoverage(traced, covers, window.StaleKept, overlapped);
        }
        catch
        {
            Volatile.Write(ref _channelTableVerified, 0);
            throw;
        }
        finally { Interlocked.Decrement(ref _channelApplications); }
        if (full && ChannelTableComplete)
            ChannelSnapshotCompleted?.Invoke(new ChannelSnapshotCompletion(this, channelSession, channelConnection));
        else if (!full)
            AnnounceSettledTable();
        return channelSnapshot;
    }

    /// <summary>What the barriers of one load or one channel reconciliation found.</summary>
    private sealed class Barriers
    {
        /// <summary>Whether one of them ran out, so its reconciliation applied only its non-destructive half.</summary>
        public bool Deferred => DeferredOn is not null;

        /// <summary>The list whose wait ran out first, or <see langword="null"/>.</summary>
        public ListSnapshotMark? DeferredOn { get; set; }

        /// <summary>Whether a wait was skipped because the reader ran inside an event dispatch, which proves nothing.</summary>
        public bool SkippedInDispatch { get; set; }

        /// <summary>Whether a completed <c>Agents</c> list replaces the table, as a reload after a reconnect's does.</summary>
        public bool ReplacesAgents { get; init; }

        public LoadSession? Session { get; set; }
        public DeferredQueueReports? QueueReports { get; set; }
    }

    /// <summary>
    /// Waits until the AMI connection's event pump has dispatched every event received up to the end of the list
    /// <paramref name="mark"/> describes, for at most <see cref="BarrierBound"/> on <see cref="BarrierClock"/> (the
    /// server's <see cref="TimeProvider"/> by default). Returns <see langword="true"/> when the reconciliation may apply
    /// its destructive half, and <see langword="false"/> when the bound ran out: it then applies only what the list adds,
    /// and logs a <c>Warning</c>. Once one wait of <paramref name="barriers"/> has run out, the later ones do not wait:
    /// they apply their destructive half only if the pump has already reached their list.
    /// </summary>
    /// <remarks>
    /// Without a mark — a connection other than <see cref="AmiConnection"/>, or a list that did not complete — there is
    /// nothing to wait for. From inside an event handler the wait is skipped and logged at <c>Debug</c>: the pump is held
    /// by that same handler, so it could never be met. A session that ends during the wait stops the reconciliation, as
    /// an ending under the read does, even when its pump went on to dispatch the list's last event: a list read on a
    /// session that is gone is never applied. A server disposed during it stops it with
    /// <see cref="OperationCanceledException"/>.
    /// A wait that begins on a server already disposed is not stopped: a load the caller asks of it still runs.
    /// </remarks>
    private async ValueTask<bool> AwaitBarrierAsync(LoadSession? session, ListSnapshotMark? mark, string list,
        LoadConnectionStates states, string readerName, Activity? activity, Barriers barriers,
        CancellationToken cancellationToken)
    {
        if (session is null || mark is null)
            return true;

        if (session.Connection.InDispatch)
        {
            StopIfRetired(session, states, readerName, list);
            VerbaraServerLog.BarrierSkippedInDispatch(_logger, list);
            barriers.SkippedInDispatch = true;
            return true;
        }

        var clock = BarrierClock ?? TimeProvider;
        if (FenceWaitObserved is { } observed)
            await observed(list, mark.CompleteOrdinal).ConfigureAwait(false);
        var started = clock.GetTimestamp();
        DispatchBarrierOutcome outcome;

        // A wait in flight when the server is disposed ends then. One that begins on a server already disposed waits as it
        // always did: a load or reconciliation the caller asks of a disposed server still runs.
        using (var wait = _disposing.IsCancellationRequested
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposing.Token))
        {
            try
            {
                outcome = await mark.WaitDispatchedThroughAsync(
                    barriers.Deferred ? TimeSpan.Zero : BarrierBound, clock, wait?.Token ?? cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (wait is not null && _disposing.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                // Nothing is reconciled into a server once it is disposed.
                throw new OperationCanceledException(
                    $"The live server was disposed while the {readerName} waited for the event pump after {list}.",
                    ex, _disposing.Token);
            }
        }

        var waitedMs = clock.GetElapsedTime(started).TotalMilliseconds;
        VerbaraServerLog.BarrierWaited(_logger, list, waitedMs, mark.CompleteOrdinal, outcome switch
        {
            DispatchBarrierOutcome.Reached => "reached",
            DispatchBarrierOutcome.TimedOut => "timed_out",
            _ => "ended",
        });

        // The lost session's pump drains its buffer, so a reached mark does not say the session is still there.
        if (outcome != DispatchBarrierOutcome.Ended)
            StopIfRetired(session, states, readerName, list);

        switch (outcome)
        {
            case DispatchBarrierOutcome.Reached:
                return true;
            case DispatchBarrierOutcome.TimedOut:
                // Warned once, for the wait that ran out; a later list of the same load did not wait.
                if (barriers.Deferred)
                {
                    VerbaraServerLog.BarrierStillDeferred(_logger, list);
                }
                else
                {
                    barriers.DeferredOn = mark;
                    VerbaraServerLog.BarrierDeferred(_logger, list, (int)BarrierBound.TotalSeconds);
                    LiveActivitySource.SetReconcileDeferred(activity, list);
                }

                return false;
            default:
                throw states.Stop($"the AMI session ended while the {readerName} waited for the event pump after {list}");
        }
    }

    /// <summary>
    /// Stops a reader whose session is no longer the connection's, before it applies the list it read: that list describes
    /// a session that is gone, and the session that replaced it loads itself.
    /// </summary>
    private static void StopIfRetired(LoadSession session, LoadConnectionStates states, string readerName, string list)
    {
        if (!session.IsCurrent)
            throw states.Stop($"the AMI session ended while the {readerName} waited for the event pump after {list}");
    }

    /// <summary>
    /// The load behind <see cref="RequestInitialStateAsync"/>, <see cref="StartAsync"/> and the reload after a
    /// reconnect. It records in <paramref name="states"/> the connection's state when it began and, when it stops
    /// because its AMI session ended, the state then: what the start reads to tell whether a reload will follow.
    /// It is counted in <see cref="IsLoadInFlight"/> from its first step to its last, however it ends.
    /// </summary>
    /// <remarks>
    /// A load one of whose lists waited out <see cref="BarrierBound"/> applied only that list's non-destructive half, and
    /// nothing else would retry it (the sweep never runs over an empty table, and there is none without Hosting): once
    /// it has completed, it schedules one full reload, which starts when the pump has dispatched every event received
    /// before that list ended, so that it does not meet the same backlog. A reload so scheduled schedules none. When the
    /// session ends first, it does not run: the reconnect's reload, if one follows, loads the state.
    /// </remarks>
    private async ValueTask LoadAsync(LoadConnectionStates states, CancellationToken cancellationToken,
        bool scheduledAfterDeferral = false, bool replaceAgents = false)
    {
        var barriers = new Barriers { ReplacesAgents = replaceAgents };
        var transferred = false;
        Interlocked.Increment(ref _loadsInFlight);
        try
        {
            await ReadStateAsync(states, barriers, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            transferred = true;
        }
        finally
        {
            Interlocked.Decrement(ref _loadsInFlight);
            // Agents is still part of the active load. A stop there cannot leave an owner for the queue batch.
            if (!transferred)
                barriers.QueueReports?.Dispose();

            // While the load ran, the public reading was false: the load owned any loss it would read. It ended — covered,
            // refused, failed or cut short — so the reading may turn true now. After the decrement, however the load ended.
            AnnounceUnreconciledLoss();
        }

        if (barriers.DeferredOn is null)
            return;
        if (scheduledAfterDeferral)
        {
            // The existing observed owner also owns this load's pending reports; only another full reload is suppressed.
            await RunDeferredReloadAsync(barriers, reload: false).ConfigureAwait(false);
            return;
        }

        ScheduleDeferredOwner(barriers, reload: true);
    }

    /// <summary>
    /// Hands a read's retained queue reports, and with <paramref name="reload"/> one full reload, to an owner the disposal
    /// waits for. On a server already being disposed the reports are released instead.
    /// </summary>
    private void ScheduleDeferredOwner(Barriers barriers, bool reload)
    {
        lock (_deferredLoadsGate)
        {
            if (_disposing.IsCancellationRequested)
            {
                barriers.QueueReports?.Dispose();
                return;
            }
            if (reload)
                VerbaraServerLog.DeferredReloadScheduled(_logger);
            var owner = Task.Run(() => RunDeferredReloadAsync(barriers, reload), CancellationToken.None);
            _deferredLoads.Add(owner);
            if (reload)
                ScheduledReload = owner;
            _ = owner.ContinueWith(completed =>
            {
                lock (_deferredLoadsGate)
                    _deferredLoads.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>One load's retained queue reports and its optional single full reload, under session/disposal lifetime.</summary>
    private async Task RunDeferredReloadAsync(Barriers barriers, bool reload)
    {
        var reports = barriers.QueueReports;
        barriers.QueueReports = null;
        // The mark owns the exact session token, not whatever session the connection may expose later. Its cleanup
        // cancels before waiting for the old pump's handlers; also use it for the scheduled load's active reads/waits.
        var mark = reports?.Mark ?? barriers.DeferredOn!;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_disposing.Token, mark.SessionEndedToken);
        var ending = lifetime.Token;
        try
        {
            using (reports)
            {
                // Queue reports always wait their own completion, even when Status exhausted this load's bound first.
                if (FenceWaitObserved is { } observed)
                    await observed("deferred", mark.CompleteOrdinal).ConfigureAwait(false);
                var outcome = await mark.WaitDispatchedThroughAsync(
                    Timeout.InfiniteTimeSpan, BarrierClock ?? TimeProvider, ending).ConfigureAwait(false);
                if (outcome != DispatchBarrierOutcome.Reached || ending.IsCancellationRequested
                    || barriers.Session is { IsCurrent: false })
                    return;

                if (reports is not null)
                {
                    foreach (var (queue, entry) in reports.Entries)
                    {
                        if (ending.IsCancellationRequested || barriers.Session is { IsCurrent: false })
                            return;
                        Queues.NotifySnapshotEntry(reports.Window, queue, entry);
                    }
                }
            }
            if (reload && !ending.IsCancellationRequested && barriers.Session is not { IsCurrent: false })
                await LoadAsync(new LoadConnectionStates(_connection), ending, scheduledAfterDeferral: true,
                    replaceAgents: barriers.ReplacesAgents).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested)
        {
            // Session cleanup or server disposal cancels both pending reports and the reload.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            VerbaraServerLog.DeferredReloadFailed(_logger, ex);
        }
    }

    private sealed class DeferredQueueReports(QueueSnapshotWindow window, ListSnapshotMark mark,
        List<(string Queue, AsteriskQueueEntry Entry)> entries) : IDisposable
    {
        public QueueSnapshotWindow Window { get; } = window;
        public ListSnapshotMark Mark { get; } = mark;
        public List<(string Queue, AsteriskQueueEntry Entry)> Entries { get; } = entries;
        public void Dispose()
        {
            Entries.Clear();
            Window.Dispose();
        }
    }

    /// <summary>Owns a queue read window until the load closes it or hands it to its deferred reports.</summary>
    private struct QueueSnapshotOwner(QueueSnapshotWindow window) : IDisposable
    {
        private QueueSnapshotWindow? _window = window;

        public readonly QueueSnapshotWindow Window => _window!;

        public void TransferTo(Barriers barriers, ListSnapshotMark mark,
            List<(string Queue, AsteriskQueueEntry Entry)> reports)
        {
            barriers.QueueReports = new DeferredQueueReports(Window, mark, reports);
            _window = null;
        }

        public readonly void Dispose() => _window?.Dispose();
    }

    /// <summary>
    /// The steps of <see cref="LoadAsync"/>: the channels, then — only after a completed <c>Status</c> — the bridges and
    /// the conference rooms, then the queues, then the agents.
    /// </summary>
    private async ValueTask ReadStateAsync(LoadConnectionStates states, Barriers barriers,
        CancellationToken cancellationToken)
    {
        using var activity = LiveActivitySource.StartStateLoad(PoolId);

        // Bound once, here: every decision this load takes about a starting Asterisk is about the session it began on.
        var session = _connection is AmiConnection ami ? new LoadSession(ami, TimeProvider) : null;
        barriers.Session = session;

        // The request being sent, for the one ending the connection reports itself: a send it refuses.
        var request = "Status";
        try
        {
            // The channels first, then the bridges and rooms, the queues and the agents. A Status Asterisk refused
            // leaves the channel table as it is, and the bridge and conference tables too, unasked: a bridge table
            // reconciled over stale channels is worse than none. The load goes on to the queues and the agents.
            // The bridge window opens before Status, because the bridges' membership comes from Status's BridgeID.
            using (var bridgeWindow = Bridges.OpenSnapshotWindow())
            {
                var channelSnapshot = await ReconcileChannelTableAsync(
                    session, states, activity, ChannelReader.Load, barriers, cancellationToken).ConfigureAwait(false);
                if (channelSnapshot is not null)
                {
                    request = "BridgeList";
                    await LoadBridgesAsync(session, states, activity, barriers, bridgeWindow, channelSnapshot,
                        cancellationToken).ConfigureAwait(false);

                    request = "ConfbridgeListRooms";
                    await LoadConferencesAsync(session, states, activity, barriers, name => request = name,
                        cancellationToken).ConfigureAwait(false);
                }
            }

            request = "QueueStatus";
            await LoadQueuesAsync(session, states, activity, barriers, ChannelReader.Load.Name, cancellationToken)
                .ConfigureAwait(false);

            request = "Agents";
            await PopulateAgentsAsync(session, states, activity, barriers, cancellationToken).ConfigureAwait(false);
        }
        catch (AmiNotConnectedException) when (states.AtStop is null && states.BeganOnASession)
        {
            // The connection refused a send because the session had ended: the third way a load learns of it, after
            // an action abandoned by its session and a FullyBooted cancelled by it. The load stops there, as it does
            // at the other two, and says so in the same words. A load that began on no session keeps today's
            // exception untouched, since it was started before the connection was established.
            throw states.Stop($"the live state load could not send {request}, because its AMI session had ended");
        }
        finally
        {
            // However the load ended: one that ended before its queue step has no listing of every queue to open its
            // session to targeted discovery, and nothing else lists the queues on it.
            if (session is not null)
                EndLoadOnSession(session);
        }

        VerbaraServerLog.InitialStateLoaded(_logger, Channels.ChannelCount, Queues.QueueCount, Agents.AgentCount);
        LiveActivitySource.SetStateLoadResult(activity, Channels.ChannelCount, Queues.QueueCount, Agents.AgentCount);
    }

    // Copied scalars only: AMI event objects and their RawFields never outlive collection of a row.
    private abstract record QueueRow;
    private sealed record QueueParamsRow(string Queue, int Max, string? Strategy, int Calls, int HoldTime,
        int TalkTime, int Completed, int Abandoned) : QueueRow;
    private static string? QueueOf(ManagerEvent evt) => evt switch
    {
        QueueParamsEvent qp => qp.Queue,
        QueueMemberEvent qm => qm.Queue,
        QueueEntryEvent qe => qe.Queue,
        _ => null,
    };

    private sealed record QueueMemberRow(string Queue, string Interface, string? Name, int Penalty, bool Paused,
        int Status) : QueueRow;
    private sealed record QueueEntryRow(string Queue, string Channel, string? UniqueId, string? CallerId,
        int Position, long? Wait, DateTimeOffset ReadAt, EventLossEpoch LossEpoch) : QueueRow;

    /// <summary>
    /// The queue half shared by a load and <see cref="ReconcileQueuesAsync"/>: open the queue read window, read the
    /// <c>QueueStatus</c> snapshot inside it and reconcile the table against it. Returns <see langword="false"/> when
    /// Asterisk refused the <c>QueueStatus</c>, which reconciles nothing.
    /// </summary>
    /// <remarks>
    /// <c>touched</c> is null for a load, whose agents step settles every agent. Otherwise it collects every member
    /// interface a listed row applied, added before the row is applied, and every one the completion removed, added under
    /// the window gate before its notifications are raised: a handler that throws leaves it complete for what was
    /// committed. A listing of every queue on an <see cref="AmiConnection"/> holds the session's targeted discovery back
    /// while it is read (<see cref="BeginFullQueueListing"/>), and lets it go once it ends, however it ends.
    /// </remarks>
    private async ValueTask<bool> LoadQueuesAsync(LoadSession? session, LoadConnectionStates states, Activity? activity,
        Barriers barriers, string readerName, CancellationToken cancellationToken, HashSet<string>? touched = null,
        QueueDiscovery? target = null)
    {
        if (target is not null || session is null || !BeginFullQueueListing(session))
        {
            return await ReadQueuesAsync(session, states, activity, barriers, readerName, touched, target,
                cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await ReadQueuesAsync(session, states, activity, barriers, readerName, touched, target: null,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndFullQueueListing(session);
        }
    }

    /// <summary>The read and the reconciliation of <see cref="LoadQueuesAsync"/>.</summary>
    private async ValueTask<bool> ReadQueuesAsync(LoadSession? session, LoadConnectionStates states, Activity? activity,
        Barriers barriers, string readerName, HashSet<string>? touched, QueueDiscovery? target,
        CancellationToken cancellationToken)
    {
        using (var owner = new QueueSnapshotOwner(Queues.OpenSnapshotWindow()))
        {
            var window = owner.Window;
            var rows = new List<QueueRow>();
            var asked = new AskOutcome();
            var mark = session is not null ? new ListSnapshotMark() : null;
            Func<ManagerAction> newAction = target is null
                ? static () => new QueueStatusAction()
                : () => new QueueStatusAction { Queue = target.Name };
            await foreach (var evt in AskWhileAsteriskStartsAsync(
                "QueueStatus", newAction, session, states, cancellationToken, asked, mark,
                onAttempt: rows.Clear).ConfigureAwait(false))
            {
                // A targeted listing admits the rows of its queue only: a row of another queue says nothing it asked.
                if (target is not null && evt is QueueParamsEvent or QueueMemberEvent or QueueEntryEvent
                    && !string.Equals(QueueOf(evt), target.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                switch (evt)
                {
                    case QueueParamsEvent qp:
                        rows.Add(new QueueParamsRow(qp.Queue ?? "", qp.Max ?? 0, qp.Strategy, qp.Calls ?? 0,
                            qp.HoldTime ?? 0, qp.TalkTime ?? 0, qp.Completed ?? 0, qp.Abandoned ?? 0));
                        break;
                    case QueueMemberEvent qm:
                        rows.Add(new QueueMemberRow(qm.Queue ?? "", qm.Location ?? qm.Interface ?? "", qm.MemberName,
                            qm.Penalty ?? 0, qm.Paused ?? false, qm.Status ?? 0));
                        break;
                    case QueueEntryEvent qe:
                        rows.Add(new QueueEntryRow(qe.Queue ?? "", qe.Channel ?? "", qe.Uniqueid,
                            qe.CallerIDNum ?? qe.CallerId, qe.Position ?? 0, qe.Wait, TimeProvider.GetUtcNow(),
                            ReadEventLossEpoch()));
                        break;
                }
                if (QueueRowBuffered is { } buffered)
                    await buffered().ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (asked.Refused)
                return false;
            var full = await AwaitBarrierAsync(session, mark, "QueueStatus", states, readerName, activity,
                barriers, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (target is not null)
                target.ListedTarget = rows.Count > 0;
            var reports = new List<(string Queue, AsteriskQueueEntry Entry)>();
            foreach (var row in rows)
            {
                switch (row)
                {
                    case QueueParamsRow qp:
                        Queues.OnSnapshotQueueParams(window, qp.Queue, qp.Max, qp.Strategy, qp.Calls,
                            qp.HoldTime, qp.TalkTime, qp.Completed, qp.Abandoned);
                        break;
                    case QueueMemberRow qm:
                        touched?.Add(qm.Interface);
                        Queues.OnSnapshotMember(window, qm.Queue, qm.Interface, qm.Name, qm.Penalty, qm.Paused, qm.Status);
                        break;
                    case QueueEntryRow qe:
                        var report = Queues.AdmitSnapshotEntry(window, qe.Queue, qe.Channel, qe.UniqueId, qe.CallerId,
                            qe.Position, qe.Wait, qe.LossEpoch, qe.ReadAt, announce: full);
                        if (!full && report is not null)
                            reports.Add((qe.Queue, report));
                        break;
                }
            }
            // A targeted listing only admits: no removal and no completion, whose session consumer would close the open
            // visits of every queue it does not list.
            if (full && target is null)
            {
                Queues.CompleteSnapshot(window, touched);
                ForgetUnlistedQueues();
            }
            else if (!full)
            {
                owner.TransferTo(barriers, mark!, reports);
            }
        }

        return true;
    }

    /// <summary>
    /// Reads Asterisk's bridge listing (<c>BridgeList</c>) to completion and reconciles the bridge table against it, each
    /// bridge's channels taken from the completed channel snapshot's <c>BridgeID</c>. A listing that did not complete,
    /// or that Asterisk answered with an error, changes nothing; over a connection that cannot tell, only the
    /// non-destructive half applies.
    /// </summary>
    private async ValueTask LoadBridgesAsync(LoadSession? session, LoadConnectionStates states, Activity? activity,
        Barriers barriers, BridgeSnapshotWindow window, List<ChannelSnapshotEntry> channelSnapshot,
        CancellationToken cancellationToken)
    {
        var mark = session is not null ? new ListSnapshotMark() : null;
        var listing = await ReadListingAsync(new BridgeListAction(), "BridgeList", session, states, mark, cancellationToken)
            .ConfigureAwait(false);
        if (listing.Rejection is { } rejection)
        {
            VerbaraServerLog.ListingNotApplied(_logger, "BridgeList", rejection);
            return;
        }

        var bridges = listing.Events
            .OfType<BridgeListItemEvent>()
            .Where(static item => !string.IsNullOrEmpty(item.BridgeUniqueid))
            .Select(static item => new BridgeSnapshotEntry(item.BridgeUniqueid!, item.BridgeType, item.BridgeTechnology,
                item.BridgeCreator, item.BridgeName))
            .ToList();

        var members = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);
        foreach (var group in channelSnapshot
            .Where(static c => c.BridgeId is not null && c.UniqueId.Length > 0)
            .GroupBy(static c => c.BridgeId!, StringComparer.Ordinal))
        {
            members[group.Key] = group.Select(static c => c.UniqueId).ToHashSet(StringComparer.Ordinal);
        }

        // Before the listing removes anything, the pump dispatches every event received before BridgeListComplete.
        var removeOmitted = listing.Complete
            && await AwaitBarrierAsync(session, mark, "BridgeList", states, ChannelReader.Load.Name, activity, barriers,
                cancellationToken).ConfigureAwait(false);
        Bridges.ReconcileWithSnapshot(window, bridges, members, removeOmitted);
    }

    /// <summary>
    /// Reads Asterisk's conference listings — <c>ConfbridgeListRooms</c>, then one <c>ConfbridgeList</c> per room it
    /// reports — and reconciles the conference table against them. <c>No active conferences.</c> is a complete, empty
    /// listing; <c>Permission denied</c> is a refusal, which changes nothing and is logged at <c>Warning</c> once per AMI
    /// session and at <c>Debug</c> after that; any other error, or a listing that did not complete, changes nothing for
    /// what it lists.
    /// </summary>
    private async ValueTask LoadConferencesAsync(LoadSession? session, LoadConnectionStates states, Activity? activity,
        Barriers barriers, Action<string> sending, CancellationToken cancellationToken)
    {
        using var window = Conferences.OpenSnapshotWindow();

        // The listings are read one after the other on one session, so the last one that ended — completed, or answered
        // with an error such as 'No active conferences.', which marks where the error arrived — ends furthest into the
        // event stream: the barrier waits on it.
        ListSnapshotMark? lastCompleted = null;
        var roomsMark = session is not null ? new ListSnapshotMark() : null;
        var roomListing = await ReadListingAsync(
            new ConfbridgeListRoomsAction(), "ConfbridgeListRooms", session, states, roomsMark, cancellationToken)
            .ConfigureAwait(false);
        if (roomsMark is { CompleteOrdinal: > 0 })
            lastCompleted = roomsMark;
        if (!TryReadConferenceListing("ConfbridgeListRooms", roomListing, out var roomsComplete))
            return;

        var rooms = roomListing.Events
            .OfType<ConfbridgeListRoomsEvent>()
            .Select(static room => room.Conference)
            .Where(static conference => !string.IsNullOrEmpty(conference))
            .Select(static conference => conference!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var participants = new Dictionary<string, IReadOnlyList<ConferenceSnapshotParticipant>>(StringComparer.Ordinal);
        var allComplete = roomsComplete;
        foreach (var room in rooms)
        {
            sending("ConfbridgeList");
            var mark = session is not null ? new ListSnapshotMark() : null;
            var listing = await ReadListingAsync(
                new ConfbridgeListAction { Conference = room }, "ConfbridgeList", session, states, mark, cancellationToken)
                .ConfigureAwait(false);
            if (mark is { CompleteOrdinal: > 0 })
                lastCompleted = mark;
            if (!TryReadConferenceListing("ConfbridgeList", listing, out var complete))
                continue;

            allComplete &= complete;
            participants[room] = listing.Events
                .OfType<ConfbridgeListEvent>()
                .Where(row => !string.IsNullOrEmpty(row.Channel)
                    && (row.Conference is null || string.Equals(row.Conference, room, StringComparison.Ordinal)))
                .Select(static row => new ConferenceSnapshotParticipant(
                    row.Channel!, row.Uniqueid ?? row.UniqueId, AmiBoolean.Parse(row.Muted), AmiBoolean.Parse(row.Talking)))
                .ToList();
        }

        // Before the listings remove anyone, the pump dispatches every event received before the last of them ended.
        var removeOmitted = allComplete
            && await AwaitBarrierAsync(session, lastCompleted, "ConfbridgeList", states, ChannelReader.Load.Name, activity,
                barriers, cancellationToken).ConfigureAwait(false);
        Conferences.ReconcileWithSnapshot(window, rooms, participants, removeOmitted);
    }

    /// <summary>
    /// Whether a conference listing can be read: <see langword="true"/> for one that completed (<paramref name="complete"/>
    /// set), for <c>No active conferences.</c> (complete and empty), and for one over a connection that cannot tell
    /// (<paramref name="complete"/> clear). <see langword="false"/> for a refusal, logged once per AMI session at
    /// <c>Warning</c>, and for any other error.
    /// </summary>
    private bool TryReadConferenceListing(string action, Listing listing, out bool complete)
    {
        complete = listing.Complete;
        if (listing.Rejection is not { } rejection)
            return true;

        if (string.Equals(rejection.Trim(), NoActiveConferences, StringComparison.OrdinalIgnoreCase))
        {
            complete = true;
            return true;
        }

        if (string.Equals(rejection.Trim(), PermissionDenied, StringComparison.OrdinalIgnoreCase))
        {
            if (Interlocked.Exchange(ref _conferenceRefusalWarned, 1) == 0)
                VerbaraServerLog.ConferenceListingRefused(_logger, action, rejection);
            else
                VerbaraServerLog.ConferenceListingRefusedAgain(_logger, action, rejection);
            return false;
        }

        VerbaraServerLog.ListingNotApplied(_logger, action, rejection.Length == 0 ? "(Asterisk sent no message)" : rejection);
        return false;
    }

    /// <summary>
    /// The message with which Asterisk answers a conference listing when no conference is up: <c>Response: Error</c>,
    /// not an empty list. Measured for <c>ConfbridgeListRooms</c> and <c>ConfbridgeList</c> on 22.10.1, 23.4.1 and
    /// 22.12, 23.6 and 24.0 rc2.
    /// </summary>
    internal const string NoActiveConferences = "No active conferences.";

    /// <summary>
    /// The message with which Asterisk refuses an action the AMI user's write classes do not allow; the conference
    /// listings need <c>reporting</c>.
    /// </summary>
    internal const string PermissionDenied = "Permission denied";

    /// <summary>One listing a load read, and how it ended.</summary>
    /// <param name="Events">Every event the listing delivered.</param>
    /// <param name="Complete">Whether Asterisk answered it to the end; never set over a connection that cannot tell.</param>
    /// <param name="Rejection">Asterisk's message when it answered with an error, or <see langword="null"/>.</param>
    private sealed record Listing(List<ManagerEvent> Events, bool Complete, string? Rejection);

    /// <summary>
    /// Sends one listing request and reads it to the end. A cancelled read throws; a read whose AMI session ended throws
    /// as the other steps of a load do. Over a connection that does not report how an action ended, the listing is read
    /// as the events it delivered, neither complete nor refused.
    /// </summary>
    private async ValueTask<Listing> ReadListingAsync(ManagerAction action, string actionName, LoadSession? session,
        LoadConnectionStates states, ListSnapshotMark? mark, CancellationToken cancellationToken)
    {
        if (ListingRequested is { } requested)
            await requested(actionName).ConfigureAwait(false);

        // Not on the session that replaced the one this load began on: that one loads itself.
        if (session is { IsCurrent: false })
            throw states.Stop($"the live state load could not send {actionName}, because its AMI session had ended");

        var outcome = session is not null || _connection.ReportsEventActionOutcome ? new EventActionOutcome() : null;
        var source = session is not null
            ? mark is not null
                ? session.Connection.SendEventGeneratingActionAsync(action, outcome, mark, cancellationToken)
                : session.Connection.SendEventGeneratingActionAsync(action, outcome, cancellationToken)
            : outcome is not null
                ? _connection.SendEventGeneratingActionAsync(action, outcome, cancellationToken)
                : _connection.SendEventGeneratingActionAsync(action, cancellationToken);

        var events = new List<ManagerEvent>();
        await foreach (var evt in source.ConfigureAwait(false))
            events.Add(evt);

        cancellationToken.ThrowIfCancellationRequested();
        if (outcome is { Reported: true, SessionEnded: true })
            throw states.Stop($"the AMI session ended while the live state load was reading {actionName}");

        if (outcome is { Reported: true, Rejection: { } rejection })
            return new Listing(events, Complete: false, rejection);

        return new Listing(events, Complete: outcome is { Reported: true }, Rejection: null);
    }

    /// <summary>How a request asked through <see cref="AskWhileAsteriskStartsAsync"/> ended, read once it has.</summary>
    private sealed class AskOutcome
    {
        /// <summary>Whether Asterisk's last answer to it was a refusal; never set over a connection that cannot tell.</summary>
        public bool Refused { get; set; }
    }

    /// <summary>
    /// Read every channel Asterisk reports on a <c>Status</c> snapshot into a buffer, and return it
    /// only once the enumeration ran to completion.
    /// <para>
    /// Nothing is mutated while the snapshot is being read. That is the whole point: absence from an
    /// unfinished snapshot is not evidence that a channel is gone, and
    /// <see cref="ChannelManager.ReconcileWithSnapshot"/> removes exactly what the snapshot omits.
    /// A snapshot that throws or is cancelled therefore leaves the channel table — and every call
    /// session derived from it — untouched, because the buffer is discarded with the exception and
    /// the reconciliation never runs. <c>OnReconnected</c> is <c>async void</c> and swallows every
    /// exception into a log line, so a failure path that mutates nothing is the only one that stays
    /// safe underneath it.
    /// </para>
    /// <para>
    /// The caller opens the channel table's read window <c>before</c> calling this, so the window's
    /// admission mark is read before the <c>Status</c> action is sent and says how much of the
    /// channel table this snapshot could possibly describe. <c>OnReconnected</c> has its event
    /// observer subscribed before it awaits this read (the start's, or a new one when that stream
    /// ended), so a call that starts during the read is admitted live and is legitimately absent
    /// from the older snapshot; on a large estate that is a full <c>Status</c> round trip. The mark is what keeps the reconciliation from reading that absence
    /// as a hangup and ending a call that is up.
    /// </para>
    /// <para>
    /// A snapshot whose AMI session ended before <c>StatusComplete</c> is as unfinished as a cancelled one, and the
    /// connection ends it quietly, with the channels listed so far. Over a connection that reports how the action ended
    /// (an <see cref="AmiConnection"/>, or a wrapper that forwards
    /// <see cref="IAmiConnection.ReportsEventActionOutcome"/> and the outcome overload), it throws instead of returning
    /// that partial list; any other <see cref="IAmiConnection"/> is read as before.
    /// </para>
    /// <para>
    /// A <c>Status</c> Asterisk refused (<c>Response: Error</c>, such as <c>Permission denied</c> for an AMI user whose
    /// write classes allow none of <c>system</c>, <c>call</c> or <c>reporting</c>) lists no channel, and that is no
    /// evidence that any channel is gone. Over a connection that reports how the action ended, as above, it returns no
    /// snapshot (<see langword="null"/>), logs the refusal and tags the reader's activity with it; the caller then
    /// reconciles nothing. A load logs it at <c>Warning</c>; the channel reconciliation at <c>Warning</c> the first time
    /// in an AMI session and at <c>Debug</c> after that. Any other <see cref="IAmiConnection"/> cannot tell a refusal from an empty
    /// answer and is read as before.
    /// </para>
    /// </summary>
    private async ValueTask<List<ChannelSnapshotEntry>?> ReadChannelSnapshotAsync(LoadSession? session,
        ListSnapshotMark? mark, LoadConnectionStates states, Activity? activity, ChannelReader reader,
        CancellationToken cancellationToken)
    {
        var snapshot = new List<ChannelSnapshotEntry>();

        // Any other connection is asked for the outcome only when it says it reports one: a mock, or a wrapper that does
        // not forward it, answers the outcome overload with nothing (a mock does not run the interface's default body),
        // and its configured Status comes through the plain overload as before.
        var outcome = session is not null || _connection.ReportsEventActionOutcome ? new EventActionOutcome() : null;
        var events = session is not null
            ? mark is not null
                ? session.Connection.SendEventGeneratingActionAsync(new StatusAction(), outcome, mark, cancellationToken)
                : session.Connection.SendEventGeneratingActionAsync(new StatusAction(), outcome, cancellationToken)
            : outcome is not null
                ? _connection.SendEventGeneratingActionAsync(new StatusAction(), outcome, cancellationToken)
                : _connection.SendEventGeneratingActionAsync(new StatusAction(), cancellationToken);

        await foreach (var evt in events.ConfigureAwait(false))
        {
            if (evt is not StatusEvent se)
                continue;

            // Every field below that Asterisk really sends is read from RawFields, on purpose: one route for
            // every header. No supported version sends a State, CallerID, Account, BridgedChannel, Link or
            // BridgedUniqueId header (StatusEvent dropped those members in 2.11.0), and the
            // typed ChannelState, CallerIdNum and Extension are not read here either: they carry the same
            // headers, but a StatusEvent built by hand can set them to something its RawFields contradict.
            var rawFields = se.RawFields;
            snapshot.Add(new ChannelSnapshotEntry(
                se.UniqueId ?? "",
                se.Channel ?? "",
                ReadChannelState(rawFields),
                // CallerIDNum / CallerIDName are the header names every channel-bearing event uses;
                // Status carries them too, and StatusEvent.CallerId — which is what this read
                // before — is not among the headers any measured version sends.
                CallerIdNum: rawFields?.GetValueOrDefault("CallerIDNum"),
                CallerIdName: rawFields?.GetValueOrDefault("CallerIDName"),
                // Context reaches the manager only through RawFields — StatusEvent has no typed
                // property for it — and CallSessionManager infers a call's direction from it.
                Context: rawFields?.GetValueOrDefault("Context"),
                // The dialplan position as every supported version sends it: Exten and Priority, never a header
                // named Extension. The rule matches live admission (NewChannel's Exten and Priority ?? 1): an empty
                // Exten stays empty, and an absent or unparsable priority is 1.
                Extension: rawFields?.GetValueOrDefault("Exten"),
                Priority: ReadPriority(rawFields),
                // The correlation Asterisk already put on the wire. Dropping it is what turned one
                // call into several: a channel admitted with no LinkedId falls back to its own
                // UniqueId in CallSessionManager, so the two legs of a call that started during the
                // outage — neither of which the SDK ever saw — open two sessions instead of one.
                // Measured present, non-empty and identical across every leg of one call on 18.26.4,
                // 20.20.1, 22.9.0 and 23.4.1, so no mapping is needed: pass it.
                // An absent or empty header still degrades to linkedId = uniqueId downstream, which
                // is exactly today's behaviour for an uncorrelated channel.
                LinkedId: se.LinkedId,
                // The bridge the channel is in, which the bridge reconciliation reads as the bridge's membership.
                // Measured equal to BridgeList's BridgeUniqueid for every bridged channel on 22.12, 23.6 and 24.0 rc2;
                // an absent or empty header is a channel in no bridge.
                BridgeId: rawFields?.GetValueOrDefault("BridgeID") is { Length: > 0 } bridgeId ? bridgeId : null));
        }

        // An enumeration that honoured the token by stopping quietly rather than by throwing would
        // hand back a truncated snapshot that reads as complete, and reconciling that would remove
        // every channel the snapshot had not reached yet. Cancellation is not completion.
        cancellationToken.ThrowIfCancellationRequested();

        // Nor is the end of the session: reconciling what it cut short would end every call it had not listed yet.
        if (outcome is { Reported: true, SessionEnded: true })
            throw states.Stop($"the AMI session ended while the {reader.Name} was reading Status");

        // Nor is a refusal: Asterisk listed nothing because it would not answer, not because nothing is up.
        if (outcome is { Reported: true, Rejection: { } rejection })
        {
            var message = rejection.Length == 0 ? "(Asterisk sent no message)" : rejection;
            Volatile.Write(ref _lastStatusRefusal, new StatusRefusal(rejection, TimeProvider.GetUtcNow()));
            var readerTag = new KeyValuePair<string, object?>("live.status.reader", reader.MetricName);
            if (PoolId is { } serverId)
                LiveMetrics.StatusRefused.Add(1, readerTag, new KeyValuePair<string, object?>(LiveActivitySource.ServerIdTag, serverId));
            else
                LiveMetrics.StatusRefused.Add(1, readerTag);
            if (!reader.WarnsOncePerSession || Interlocked.Exchange(ref _statusRefusalWarned, 1) == 0)
                VerbaraServerLog.StatusRefused(_logger, message);
            else
                VerbaraServerLog.StatusRefusedAgain(_logger, message);
            LiveActivitySource.SetStatusRefused(activity, message);
            return null;
        }

        Volatile.Write(ref _lastStatusRefusal, null);
        return snapshot;
    }

    /// <summary>
    /// Read a <c>Status</c> frame's channel state from the header Asterisk actually sends.
    /// <para>
    /// The <b>numeric</b> <c>ChannelState</c> is the one read, not the text <c>ChannelStateDesc</c>,
    /// even though both are on the wire on every measured version. <see cref="ChannelState"/>'s
    /// members map 1:1 onto Asterisk's numeric values, so the numeric header round-trips for all
    /// eleven states; the text spellings do not — Asterisk writes <c>Rsrvd</c>,
    /// <c>Dialing Offhook</c> and <c>Pre-ring</c> where this enum names
    /// <c>Reserved</c>, <c>DialingOffHook</c> and <c>PreRing</c>, and each of those three would
    /// silently land as <c>Unknown</c>. Reading the numeric header is therefore lossless where
    /// reading the text one would re-introduce a quieter version of the defect D5 removes.
    /// </para>
    /// <para>
    /// A channel whose frame carries no state header at all still defaults to
    /// <see cref="ChannelState.Unknown"/> and is still admitted: defaulting is correct when the
    /// value is genuinely absent. What was wrong was defaulting a value that could never arrive.
    /// </para>
    /// </summary>
    private static ChannelState ReadChannelState(IReadOnlyDictionary<string, string>? rawFields)
    {
        if (rawFields is null || !rawFields.TryGetValue("ChannelState", out var numeric))
            return ChannelState.Unknown;

        // The enum's values are contiguous from Down = 0 to Unknown = 10, so a value inside those
        // bounds is a named member. Anything else — a state a future Asterisk adds, or a header
        // that is not a number — is genuinely unknown to this SDK and says so.
        return int.TryParse(numeric, CultureInfo.InvariantCulture, out var value)
            && value is >= (int)ChannelState.Down and <= (int)ChannelState.Unknown
                ? (ChannelState)value
                : ChannelState.Unknown;
    }

    /// <summary>
    /// Read a <c>Status</c> frame's dialplan priority from its <c>Priority</c> header, as an invariant integer.
    /// An absent header, or one that is not an integer, gives 1, which is what live admission uses for a
    /// <c>NewChannel</c> that carries no priority.
    /// </summary>
    private static int ReadPriority(IReadOnlyDictionary<string, string>? rawFields) =>
        rawFields is not null
        && rawFields.TryGetValue("Priority", out var text)
        && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var priority)
            ? priority
            : 1;

    /// <summary>
    /// Reads the <c>Agents</c> list to completion and applies it behind the same fence as the other lists. Over an
    /// <see cref="AmiConnection"/> a list cut short or refused changes nothing; over any other connection there is no
    /// session to ask, so the list counts as delivered. A completed one replaces the table on a reload after a reconnect,
    /// in one step; on any other load, and on a reload whose fence ran out, it only adds, and the reload that wait
    /// scheduled replaces.
    /// Each logged-in row is announced as it is applied, and the session is read before the replacement and before each
    /// announce, since a handler can outlive it: a load stops announcing once its session is gone, and an adding load stops
    /// adding. A replaced agent a live logoff has reached since the replacement is not announced.
    /// The fence delivers every event received up to the list's end before the list is applied, and more can follow, so
    /// neither path applies a row over an event that named its agent after the ask: the row is the older of the two.
    /// </summary>
    private async ValueTask PopulateAgentsAsync(LoadSession? session, LoadConnectionStates states, Activity? activity,
        Barriers barriers, CancellationToken cancellationToken)
    {
        var rows = new List<AgentSnapshotRow>();
        var asked = new AskOutcome();
        var mark = session is not null ? new ListSnapshotMark() : null;
        var listedFrom = 0L;
        await foreach (var evt in AskWhileAsteriskStartsAsync(
            "Agents", static () => new AgentsAction(), session, states, cancellationToken, asked, mark,
            onAttempt: () =>
            {
                rows.Clear();
                listedFrom = Agents.LiveEventMark();
            }).ConfigureAwait(false))
        {
            if (evt is AgentsEvent { Agent: { } agent } row)
            {
                rows.Add(new AgentSnapshotRow(agent, row.Name, row.LoggedInChan,
                    LoggedIn: !string.Equals(row.Status, "AGENT_LOGGEDOFF", StringComparison.OrdinalIgnoreCase)));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (asked.Refused)
            return;

        var full = await AwaitBarrierAsync(session, mark, "Agents", states, ChannelReader.Load.Name, activity, barriers,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (AgentsListFenced is { } fenced)
            await fenced().ConfigureAwait(false);
        if (full && barriers.ReplacesAgents)
        {
            StopIfSessionIsGone(session, states);
            foreach (var agent in Agents.ReplaceWithSnapshot(rows, listedFrom))
            {
                StopIfSessionIsGone(session, states);
                // The queues loaded first: a paused agent is announced paused, with no separate state change.
                Agents.SettleReplaced(agent);
                Agents.AnnounceLogin(agent);
            }

            return;
        }

        foreach (var row in rows)
        {
            StopIfSessionIsGone(session, states);
            if (Agents.HasLiveEventSince(row.AgentId, listedFrom))
                continue;

            if (!row.LoggedIn)
            {
                Agents.RegisterAgent(row.AgentId, row.Name);
                continue;
            }

            Agents.OnAgentLogin(row.AgentId, row.Channel);
            if (row.Name is not null)
                Agents.GetById(row.AgentId)?.SetName(row.Name);
        }

        static void StopIfSessionIsGone(LoadSession? session, LoadConnectionStates states)
        {
            if (session is { IsCurrent: false })
                throw states.Stop("the AMI session ended while the live state load was applying Agents");
        }
    }

    /// <summary>
    /// Sends one of a load's requests and yields its events, asking again while Asterisk refuses it because it is
    /// still starting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asterisk accepts an AMI login before its modules have loaded. Until app_queue and app_agent_pool have registered
    /// <c>QueueStatus</c> and <c>Agents</c>, it refuses them as an unknown command, which is also what it answers for
    /// good when the module is not loaded at all. A refusal carries no events, so taken as it comes it reads like an
    /// empty table: a load in that window would record no queues and no agents, and nothing would bring them back
    /// before the next reconnect. The decision uses only the two signals Asterisk gives, the refusal and
    /// <c>FullyBooted</c> on the load's session:
    /// </para>
    /// <list type="bullet">
    /// <item><description>an answer that is not a refusal as an unknown command ends the request, as it always
    /// did;</description></item>
    /// <item><description>a refusal as an unknown command when <c>FullyBooted</c> had arrived before the ask is final: the
    /// module is not loaded, and the empty answer is true;</description></item>
    /// <item><description>one before it is asked again once <c>FullyBooted</c> arrives, or after
    /// <see cref="NotRegisteredRetryInterval"/> for a user who never receives it;</description></item>
    /// <item><description>once <see cref="NotRegisteredRetryBudget"/> has passed since the load's first such refusal,
    /// the request ends without the refused state, and a warning names it.</description></item>
    /// </list>
    /// <para>
    /// When the session ends, while the request is pending or while the load waits between two asks, it throws and
    /// asks nothing more on it.
    /// </para>
    /// <para>
    /// Only an <see cref="AmiConnection"/> says how an action ended and when its session reported <c>FullyBooted</c>;
    /// any other <see cref="IAmiConnection"/> is asked once, as before.
    /// </para>
    /// </remarks>
    /// <param name="actionName">The request's AMI action name, for the log.</param>
    /// <param name="newAction">Creates the request. Each ask sends a new one, because an action keeps the
    /// <c>ActionID</c> it was first sent with.</param>
    /// <param name="session">The session the load began on, or <see langword="null"/> for a connection that cannot
    /// tell a refusal from an empty answer.</param>
    /// <param name="states">The load's record of the connection's state, which an ending of the session completes.</param>
    /// <param name="cancellationToken">Cancels the request and any wait between two asks.</param>
    /// <param name="asked">Optional. Told, once the request has ended, whether Asterisk's last answer was a refusal.</param>
    /// <param name="mark">Optional. Receives where the answer's list completed in the session's event stream.</param>
    /// <param name="onAttempt">Optional. Clears attempt-local buffered rows before each send.</param>
    private async IAsyncEnumerable<ManagerEvent> AskWhileAsteriskStartsAsync(
        string actionName, Func<ManagerAction> newAction, LoadSession? session, LoadConnectionStates states,
        [EnumeratorCancellation] CancellationToken cancellationToken, AskOutcome? asked = null,
        ListSnapshotMark? mark = null, Action? onAttempt = null)
    {
        if (session is null)
        {
            onAttempt?.Invoke();
            await foreach (var evt in _connection.SendEventGeneratingActionAsync(newAction(), cancellationToken)
                .ConfigureAwait(false))
                yield return evt;

            yield break;
        }

        var toldWaiting = false;
        while (true)
        {
            // Not on the session that replaced the one this load began on: that one loads itself.
            if (!session.IsCurrent)
                throw states.Stop($"the live state load could not send {actionName}, because its AMI session had ended");

            // Read before the ask, never once its answer is in: a report that lands between the two says nothing about
            // the module at the moment it was asked, and taking that refusal as final would drop a module still loading.
            var reportedBeforeAsk = session.FullyBooted.IsCompletedSuccessfully;

            onAttempt?.Invoke();
            var outcome = new EventActionOutcome();
            var events = mark is not null
                ? session.Connection.SendEventGeneratingActionAsync(newAction(), outcome, mark, cancellationToken)
                : session.Connection.SendEventGeneratingActionAsync(newAction(), outcome, cancellationToken);
            await foreach (var evt in events.ConfigureAwait(false))
                yield return evt;

            if (outcome.SessionEnded)
                throw states.Stop($"the AMI session ended while the live state load was reading {actionName}");

            if (outcome.Rejection is not { } rejection
                || reportedBeforeAsk
                || !rejection.StartsWith(UnknownCommandPrefix, StringComparison.OrdinalIgnoreCase))
            {
                asked?.Refused = outcome.Rejection is not null;
                yield break;
            }

            if (session.BudgetSpent())
            {
                asked?.Refused = true;
                VerbaraServerLog.ActionNeverRegistered(
                    _logger, actionName, (int)NotRegisteredRetryBudget.TotalSeconds, rejection);
                yield break;
            }

            if (!toldWaiting)
            {
                VerbaraServerLog.ActionNotRegisteredYet(
                    _logger, actionName, (int)NotRegisteredRetryInterval.TotalMilliseconds);
                toldWaiting = true;
            }

            // The session ended while the load waited for it: nothing more is asked on it.
            if (!await session.WaitForFullyBootedAsync(cancellationToken).ConfigureAwait(false))
            {
                throw states.Stop(
                    $"the AMI session ended while the live state load waited for FullyBooted to ask {actionName} again");
            }
        }
    }

    /// <summary>
    /// The AMI session a load began on, as that load sees it: the session's <c>FullyBooted</c>, and the load's one budget
    /// for asking a starting Asterisk again.
    /// </summary>
    private sealed class LoadSession(AmiConnection connection, TimeProvider clock)
    {
        // The timestamp of the load's first refusal from a starting Asterisk, on the clock's monotonic timestamp.
        private long? _firstRefusalAt;

        public AmiConnection Connection { get; } = connection;

        /// <summary>
        /// The session's report, read once, when the load begins. A reconnect gives the connection a new task, and a
        /// report made on another session says nothing about the requests this load makes on its own.
        /// </summary>
        public Task FullyBooted { get; } = connection.FullyBooted;

        // ConnectAsync renews this task on every attempt. A reached old pump is not proof its session still exists.
        public bool IsCurrent => Connection.State == AmiConnectionState.Connected
            && ReferenceEquals(FullyBooted, Connection.FullyBooted);

        /// <summary>
        /// Whether the load's budget is spent. The first call starts it, at the load's first refusal from a starting
        /// Asterisk, whichever request that was; every later refusal of the same load reads the same budget.
        /// </summary>
        public bool BudgetSpent()
        {
            _firstRefusalAt ??= clock.GetTimestamp();
            return clock.GetElapsedTime(_firstRefusalAt.Value) >= NotRegisteredRetryBudget;
        }

        /// <summary>
        /// Waits for the session's <c>FullyBooted</c> or for <see cref="NotRegisteredRetryInterval"/>, whichever comes
        /// first. Returns <see langword="false"/> when the session ended during the wait. The interval's timer is
        /// cancelled when the report wins, so no timer outlives the wait.
        /// </summary>
        public async Task<bool> WaitForFullyBootedAsync(CancellationToken cancellationToken)
        {
            using var intervalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var interval = Task.Delay(NotRegisteredRetryInterval, clock, intervalCts.Token);
            if (await Task.WhenAny(FullyBooted, interval).ConfigureAwait(false) != interval)
                await intervalCts.CancelAsync().ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            return !FullyBooted.IsCanceled;
        }
    }

    /// <summary>
    /// The connection's state as one load read it: when the load began, and when the load stopped because its AMI
    /// session ended. The second read is the one that tells whether the connection will come back, because the
    /// connection writes the state its ending chose before it wakes anything waiting on the session.
    /// </summary>
    private sealed class LoadConnectionStates(IAmiConnection connection)
    {
        /// <summary>The state when the load began.</summary>
        public AmiConnectionState AtStart { get; } = connection.State;

        /// <summary>The state when the load stopped because its session ended; <see langword="null"/> until then.</summary>
        public AmiConnectionState? AtStop { get; private set; }

        /// <summary>
        /// Whether the caller's own <c>ConnectAsync</c>, <c>DisconnectAsync</c> or <c>DisposeAsync</c> wrote
        /// <see cref="AtStop"/>, read with it. Known only over an <see cref="AmiConnection"/>; <see langword="false"/> over
        /// any other connection.
        /// </summary>
        public bool AtStopWrittenByCaller { get; private set; }

        /// <summary>
        /// Whether the load began on a session, or while the reconnect loop was replacing one that had ended. From any
        /// other state the connection was not established, and the load's first request fails as it always did.
        /// </summary>
        public bool BeganOnASession => AtStart is AmiConnectionState.Connected or AmiConnectionState.Reconnecting;

        /// <summary>
        /// Whether the reconnect loop will bring back a load that stopped because its session ended, and reload it: the
        /// connection was reconnecting when the load began, or it was connected then and the loop owned it when the load
        /// stopped. <c>Disconnecting</c> and <c>Disconnected</c> mean that automatic reconnection is off, that the reconnect
        /// gave up, or that the caller ended the connection. A load that began in any other state reads as never connected,
        /// including one that began in <c>Connecting</c>: the state cannot tell a caller's first connect still running
        /// from the reconnect loop's attempt, and a first connect reloads nothing. A <c>Connecting</c> or <c>Connected</c>
        /// the caller's own connect wrote when the load stopped reads as false too, because nothing retries that connect
        /// and the start does not vouch for it, although a session it logs in does reload: over an
        /// <see cref="AmiConnection"/> the stop reads who wrote the state with it; over any other connection it cannot tell.
        /// </summary>
        public bool ReconnectWillReload => AtStop is { } stop && !CallerConnectStopped(stop) && LoopOwnedTheStop(stop);

        // The caller's own connect wrote the state the load stopped in: nothing retries that connect.
        private bool CallerConnectStopped(AmiConnectionState stop) =>
            AtStopWrittenByCaller && stop is AmiConnectionState.Connecting or AmiConnectionState.Connected;

        // The load began while the loop was reconnecting, or on a session the loop owned when the load stopped.
        private bool LoopOwnedTheStop(AmiConnectionState stop) =>
            AtStart == AmiConnectionState.Reconnecting
            || (AtStart == AmiConnectionState.Connected
                && stop is AmiConnectionState.Reconnecting or AmiConnectionState.Connecting or AmiConnectionState.Connected);

        /// <summary>
        /// Records the state now, as the one the load stopped in, and returns the exception the load stops with: the
        /// connection's own not-connected exception, whose message says what the load was doing and the state.
        /// </summary>
        public AmiNotConnectedException Stop(string what)
        {
            // Read in one step with who wrote it, at this moment: StateChanged's handlers run on a queue, and one may not
            // have seen a change the load reads 0.1 ms after it was written.
            var (state, byCaller) = connection is AmiConnection ami ? ami.StateAndWriter : (connection.State, false);
            AtStop = state;
            AtStopWrittenByCaller = byCaller;
            return new AmiNotConnectedException($"Not connected: {what}. Current state: {state}");
        }
    }

    /// <summary>
    /// Originate an outbound call asynchronously.
    /// </summary>
    /// <remarks>
    /// Returns the outcome Asterisk reports in its <c>OriginateResponse</c>, once the destination answers or
    /// <paramref name="timeout"/> (30 s when not given) runs out. Over an <see cref="AmiConnection"/> the wait for it is
    /// bounded by <paramref name="timeout"/> plus the connection's <c>DefaultResponseTimeout</c>, not by its
    /// <c>DefaultEventTimeout</c>, so a destination that rings longer than the event timeout still returns its outcome;
    /// past that bound the call throws <see cref="OperationCanceledException"/>. Over any other
    /// <see cref="IAmiConnection"/> the wait is that connection's own.
    /// </remarks>
    public async ValueTask<OriginateResult> OriginateAsync(
        string channel, string context, string extension, int priority = 1,
        string? callerId = null, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        using var activity = LiveActivitySource.StartOriginate(channel, context, extension, PoolId);

        var ringFor = timeout ?? TimeSpan.FromMilliseconds(30000);
        var action = new OriginateAction
        {
            Channel = channel,
            Context = context,
            Exten = extension,
            Priority = priority,
            CallerId = callerId,
            Timeout = (long)ringFor.TotalMilliseconds,
            IsAsync = true
        };

        // Asterisk reports the outcome once the destination answers or the originate's Timeout runs out, which can be
        // long after DefaultEventTimeout (5 s by default): over an AmiConnection the wait is bounded by that Timeout
        // plus DefaultResponseTimeout instead. Any other IAmiConnection keeps the public overload and its own bound.
        var events = _connection is AmiConnection amiConnection
            ? amiConnection.SendEventGeneratingActionAsync(
                action, outcome: null, ringFor, cancellationToken)
            : _connection.SendEventGeneratingActionAsync(action, cancellationToken);

        await foreach (var evt in events.ConfigureAwait(false))
        {
            if (evt is OriginateResponseEvent ore)
            {
                var success = string.Equals(ore.Response, "Success", StringComparison.OrdinalIgnoreCase);
                LiveActivitySource.SetOriginateResult(activity, success, ore.Response);
                return new OriginateResult
                {
                    Success = success,
                    Message = ore.Response,
                    ChannelId = ore.Channel
                };
            }
        }

        LiveActivitySource.SetOriginateResult(activity, false, "No OriginateResponse received");
        return new OriginateResult { Success = false, Message = "No OriginateResponse received" };
    }

    /// <summary>
    /// Stops listening to the AMI connection and releases what the server holds. The connection itself is not
    /// disposed: it stays its owner's.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The server is disposed once. The first call runs the releases; a second or concurrent call releases nothing again,
    /// waits for the first to finish and returns normally, so a release's failure reaches only the call that ran it.
    /// </para>
    /// <para>
    /// The first call ends what is in flight before it releases anything: a full reload a load scheduled, and the reload
    /// of a reconnected session, whose reads end with the disposal. A reconnect delivered once the disposal has begun
    /// does nothing, so a disposed server neither subscribes to the connection again nor takes any further state. It
    /// then stops listening to the connection and releases, in this order and each in its own attempt, the server's
    /// subscription to the AMI connection, the ARI client attached with <see cref="SetAriClient"/>, and the
    /// instruments the server published for its live state. An attempt that throws does not stop the ones after it.
    /// Once all of them have run, a failure is thrown to the caller. The ARI client's disposal is started off the caller's
    /// <see cref="SynchronizationContext"/>, so a caller that blocks on this call from a single-threaded context is not
    /// needed by that client's own awaits either.
    /// </para>
    /// <para>
    /// No call returns while a reconnect's reload is running, with one exception: a call from inside that reload, such as
    /// a handler of an event it raises, does not wait for it, since the reload waits for that handler. Such a call
    /// returns once the releases have ended, or at once if a disposal has already begun; a call that joins it from
    /// anywhere else returns only after the reload has ended too. A handler of the reload that never returns therefore
    /// holds every other call, and a release that calls back into this method and waits for it never returns.
    /// </para>
    /// </remarks>
    /// <exception cref="Exception">
    /// One attempt threw: its own exception, unchanged. Only foreign code throws here, such as the remove accessor of a
    /// consumer's AMI connection, a consumer's ARI client, the subscription of a consumer's AMI connection, or a
    /// <see cref="MeterListener"/> whose completion callback throws when the instruments are released.
    /// </exception>
    /// <exception cref="AggregateException">
    /// More than one attempt threw: their exceptions, in release order.
    /// </exception>
    public ValueTask DisposeAsync()
    {
        // Read once, here, in the synchronous part: the reconnect's reload this call runs inside, if it has not ended.
        var own = _ownReload.Value is { IsCompleted: false } running ? running : null;
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlier = Interlocked.CompareExchange(ref _disposal, mine, null);
        if (earlier is null)
            return ReleaseAsync(mine, excludedReload: own);

        // From inside a reload that has not ended, joining would wait for that reload, which waits for this caller.
        return own is not null ? ValueTask.CompletedTask : new ValueTask(earlier.Task);
    }

    /// <summary>
    /// The first disposal's run of the releases. <paramref name="finished"/> is completed once they have ended and so has
    /// <paramref name="excludedReload"/>, the reload this call runs inside and so does not wait for.
    /// </summary>
    private async ValueTask ReleaseAsync(TaskCompletionSource finished, Task? excludedReload)
    {
        try
        {
            await ReleaseCoreAsync(excludedReload).ConfigureAwait(false);
        }
        finally
        {
            // Always with success: a failure reaches only the call that ran the releases. A caller that joins returns only
            // once the reload left out of this call's wait has ended too.
            if (excludedReload is null)
            {
                finished.SetResult();
            }
            else
            {
                _ = excludedReload.ContinueWith(static (_, state) => ((TaskCompletionSource)state!).SetResult(), finished,
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private async ValueTask ReleaseCoreAsync(Task? excludedReload)
    {
        await _disposing.CancelAsync().ConfigureAwait(false);
        Task[] deferred;
        lock (_deferredLoadsGate)
            deferred = [.. _deferredLoads.Where(t => t != excludedReload)];
        await Task.WhenAll(deferred).ConfigureAwait(false);

        // A remove accessor of a consumer's connection is foreign code: an attempt like the releases after it.
        List<Exception>? failures = null;
        try
        {
            _connection.Reconnected -= OnReconnected;
            if (_connection is AmiConnection amiConnection)
            {
                amiConnection.Lost -= OnConnectionLost;
                amiConnection.CallerReconnected -= OnCallerReconnected;
                amiConnection.ReconnectSettled -= OnReconnectSettled;
                amiConnection.LossDeliveredThrough -= OnLossDeliveredThrough;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            (failures ??= []).Add(ex);
        }

        try
        {
            _subscription?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            (failures ??= []).Add(ex);
        }

        try
        {
            // Foreign code, started off the caller's context: when nothing before it went asynchronous this still runs on
            // the caller's thread, and a client whose own awaits resume on the current context, as the ARI client's do,
            // would post them to a caller that blocks on this disposal from a single-threaded context.
            var ariClient = _ariClient;
            if (ariClient is not null)
                await Task.Run(() => ariClient.DisposeAsync().AsTask(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            (failures ??= []).Add(ex);
        }

        // Last, so the gauges stop once nothing feeds the state they read. A listener's completion callback runs
        // inside this call, so it throws when that callback does.
        try
        {
            _instanceMeter.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            (failures ??= []).Add(ex);
        }

        if (failures is [var single])
            ExceptionDispatchInfo.Capture(single).Throw();
        if (failures is not null)
            throw new AggregateException(failures);
    }

    private void OnConnectionLost(Exception? cause)
    {
        try
        {
            VerbaraServerLog.AmiConnectionLost(_logger, cause);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The host's logger failed on the line: it is lost, and the subscribers are still told of the loss.
        }

        RaiseConnectionLost(cause);
    }

    /// <summary>Raises <see cref="ConnectionLost"/> handler by handler, so that one that throws does not starve the rest.</summary>
    private void RaiseConnectionLost(Exception? cause)
    {
        var handlers = ConnectionLost;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<Exception?>)handler).Invoke(cause);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A subscriber's handler is foreign code: whatever it throws is logged, so that the handlers after it
                // are still told of the loss. Running out of memory is the process's failure, not the handler's, so it
                // is not swallowed here.
                ReportConnectionLostHandlerFailure(ex);
            }
        }
    }

    private void ReportConnectionLostHandlerFailure(Exception failure)
    {
        try
        {
            VerbaraServerLog.ConnectionLostHandlerError(_logger, failure);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The host's logger failed on the report: the line is lost, and the handlers after this one are still told.
        }
    }

    /// <summary>Internal observer that dispatches typed AMI events to the appropriate manager.</summary>
    private sealed class EventObserver(VerbaraServer server) : IObserver<ManagerEvent>
    {
        private int _streamEnded;

        /// <summary>Whether the connection completed or failed this observer's stream: it delivers nothing more.</summary>
        public bool StreamEnded => Volatile.Read(ref _streamEnded) != 0;

        public void OnNext(ManagerEvent value)
        {
            switch (value)
            {
                // Channel events — typed via source-generated deserializer
                case NewChannelEvent nce:
                    server.Channels.OnNewChannel(
                        nce.UniqueId ?? "",
                        nce.Channel ?? "",
                        Enum.TryParse<ChannelState>(nce.ChannelState, out var cs) ? cs : ChannelState.Unknown,
                        nce.CallerIdNum,
                        nce.CallerIdName,
                        nce.Context,
                        nce.Exten,
                        nce.Priority ?? 1,
                        nce.Linkedid);
                    break;

                case NewStateEvent nse:
                    server.Channels.OnNewState(
                        nse.UniqueId ?? "",
                        Enum.TryParse<ChannelState>(nse.ChannelState, out var ns) ? ns : ChannelState.Unknown);
                    break;

                // The queue hears of the Hangup by its Uniqueid, whatever the channel table holds: a caller that left its
                // queue with no QueueCallerLeave (relieved by a transfer, or taken out by a bridge) leaves the table here.
                // A conference participant leaves at a Hangup only when its Cause is present and reads 0, the signature of
                // a relief by an INVITE with Replaces: on any other cause Asterisk can still send the ConfbridgeLeave
                // after the Hangup. The cause is tested before any conference work.
                case HangupEvent he:
                    try
                    {
                        server.Channels.OnHangup(
                            he.UniqueId ?? "",
                            he.Cause is not null && Enum.IsDefined(typeof(HangupCause), he.Cause.Value)
                                ? (HangupCause)he.Cause.Value
                                : HangupCause.NormalClearing);
                    }
                    finally
                    {
                        try
                        {
                            server.Queues.OnChannelHungUp(he.UniqueId ?? "");
                        }
                        finally
                        {
                            if (he.Cause == 0)
                                server.NoteReliefSignature(he.Channel, he.UniqueId);
                        }
                    }
                    break;

                // dialplan class: the channel moves to the step Asterisk reports. Absent on a connection that does not read
                // that class or whose filter excludes Newexten; the channel then keeps the location it was admitted with.
                case NewExtenEvent nee:
                    server.Channels.OnNewExten(nee.UniqueId ?? "", nee.Context, nee.Exten, nee.Priority);
                    break;

                // The channel's hang-up has begun: a requested hang-up (class call) or its hang-up handler running (class
                // dialplan). Passed on only while Verbara.Sdk.Sessions listens; it costs nothing otherwise.
                case SoftHangupRequestEvent shr:
                    server.Channels.OnHangupBegun(shr.UniqueId);
                    break;

                case HangupRequestEvent hr:
                    server.Channels.OnHangupBegun(hr.UniqueId);
                    break;

                case HangupHandlerRunEvent hhr:
                    server.Channels.OnHangupBegun(hhr.UniqueId);
                    break;

                case NewCallerIdEvent nci:
                    server.Channels.OnNewCallerId(nci.UniqueId ?? "", nci.CallerIdNum, nci.CallerIdName);
                    break;

                case RenameEvent re:
                    server.Channels.OnRename(
                        re.UniqueId ?? "",
                        re.RawFields?.GetValueOrDefault("Newname") ?? "");
                    break;

                // Queue events
                // An Agent/<id> member's add, removal or pause re-derives that agent's state from the queue table, in a
                // finally: the queue call raises its own notification first. A queue handler's failure stays inside the
                // call (QueueManager reports it per subscriber), and the finally keeps the agent from being skipped by
                // anything else the call throws.
                // Every queue event, once applied, also names its queue to NoteQueueNamed, in a finally too: a queue the
                // table holds no listing of (Asterisk announces no queue it creates) is asked for, outside the dispatch.
                case QueueMemberAddedEvent qma:
                {
                    var iface = qma.Location ?? qma.Interface ?? "";
                    var queue = qma.Queue ?? "";
                    try
                    {
                        server.Queues.OnMemberAdded(
                            queue,
                            iface,
                            qma.MemberName,
                            qma.Penalty ?? 0,
                            qma.Paused ?? false,
                            qma.Status ?? 0);
                    }
                    finally
                    {
                        try
                        {
                            server.SettleAgentMember(iface);
                        }
                        finally
                        {
                            server.NoteQueueNamed(queue);
                        }
                    }

                    break;
                }

                case QueueMemberRemovedEvent qmr:
                {
                    var iface = qmr.Location ?? qmr.Interface ?? "";
                    var queue = qmr.Queue ?? "";
                    try
                    {
                        server.Queues.OnMemberRemoved(queue, iface);
                    }
                    finally
                    {
                        try
                        {
                            server.SettleAgentMember(iface);
                        }
                        finally
                        {
                            server.NoteQueueNamed(queue);
                        }
                    }

                    break;
                }

                // The most frequent queue event: whether its queue is listed comes from the lookup the status applies
                // through, so a listed queue pays no second lookup (the hot-path measurement of this check).
                case QueueMemberStatusEvent qms:
                {
                    var queue = qms.Queue ?? "";
                    var listed = false;
                    try
                    {
                        listed = server.Queues.ApplyMemberStatus(
                            queue,
                            qms.Location ?? qms.Interface ?? "",
                            qms.Status ?? 0);
                    }
                    finally
                    {
                        if (!listed)
                            server.NoteQueueNamed(queue);
                    }

                    break;
                }

                case QueueMemberPauseEvent qmpe:
                {
                    var iface = qmpe.RawFields?.GetValueOrDefault("Location") ?? qmpe.RawFields?.GetValueOrDefault("Interface") ?? "";
                    var queue = qmpe.RawFields?.GetValueOrDefault("Queue") ?? "";
                    try
                    {
                        server.Queues.OnMemberPaused(
                            queue,
                            iface,
                            qmpe.Paused ?? false,
                            qmpe.Pausedreason);
                    }
                    finally
                    {
                        try
                        {
                            server.SettleAgentMember(iface);
                        }
                        finally
                        {
                            server.NoteQueueNamed(queue);
                        }
                    }

                    break;
                }

                case QueueCallerJoinEvent qcj:
                {
                    var queue = qcj.RawFields?.GetValueOrDefault("Queue") ?? "";
                    try
                    {
                        server.Queues.OnCallerJoined(
                            queue,
                            qcj.RawFields?.GetValueOrDefault("Channel") ?? "",
                            qcj.RawFields?.GetValueOrDefault("CallerIDNum"),
                            qcj.Position ?? 0,
                            qcj.UniqueId,
                            server.ReadEventLossEpoch(),
                            QueueDialplanLocation.From(qcj.RawFields));
                    }
                    finally
                    {
                        server.NoteQueueNamed(queue);
                    }

                    break;
                }

                // agent class. The table's leave (CallerLeft, raised only for a caller the table holds), then Asterisk's
                // own report, raised whatever the table holds: the open reload windows and the session layer count on
                // every report, so the finally keeps it from being skipped by anything the table's leave throws.
                case QueueCallerLeaveEvent qcl:
                {
                    var queue = qcl.RawFields?.GetValueOrDefault("Queue") ?? "";
                    try
                    {
                        server.Queues.OnCallerLeft(
                            queue,
                            qcl.RawFields?.GetValueOrDefault("Channel") ?? "");
                    }
                    finally
                    {
                        try
                        {
                            server.Queues.OnCallerLeaveReported(
                                qcl.UniqueId ?? "",
                                queue,
                                qcl.RawFields?.GetValueOrDefault("Channel") ?? "",
                                server.ReadEventLossEpoch(),
                                QueueDialplanLocation.From(qcl.RawFields));
                        }
                        finally
                        {
                            server.NoteQueueNamed(queue);
                        }
                    }

                    break;
                }

                // agent class. app_queue counted the caller's visit abandoned; sent just before its leave.
                case QueueCallerAbandonEvent qca:
                {
                    var queue = qca.RawFields?.GetValueOrDefault("Queue") ?? "";
                    try
                    {
                        server.Queues.OnCallerAbandonReported(qca.UniqueId ?? "", queue);
                    }
                    finally
                    {
                        server.NoteQueueNamed(queue);
                    }

                    break;
                }

                // dialplan class. app_queue's account of why Queue() returned, set on the caller's channel right after
                // its leave. Only QUEUESTATUS is read, by its exact name; every other VarSet is dropped here, as before.
                case VarSetEvent vs when string.Equals(vs.Variable, "QUEUESTATUS", StringComparison.Ordinal):
                    server.Queues.OnCallerQueueStatus(vs.UniqueId ?? "", vs.Channel ?? "", vs.Value ?? "");
                    break;

                // Agent events
                case AgentLoginEvent ale:
                    server.Agents.NoteLiveEvent(ale.Agent ?? "");
                    server.Agents.OnAgentLogin(ale.Agent ?? "", ale.Channel);
                    break;

                case AgentLogoffEvent alo:
                    server.Agents.NoteLiveEvent(alo.Agent ?? "");
                    server.Agents.OnAgentLogoff(alo.Agent ?? "");
                    break;

                case AgentConnectEvent ace:
                    server.Agents.NoteLiveEvent(ace.Agent ?? "");
                    server.Agents.OnAgentConnect(ace.Agent ?? "", ace.Channel,
                        ace.LinkedId, ace.Interface);
                    // app_queue's own report that it connected the caller, agent or not. Raised
                    // after OnAgentConnect so a known agent's handlers run first, and keyed by the
                    // caller's Uniqueid, which a Linkedid rewrite does not move.
                    server.Agents.OnQueueCallerConnected(ace.UniqueId,
                        ace.RawFields?.GetValueOrDefault("MemberName"), ace.Interface);
                    break;

                case AgentCompleteEvent acoe:
                    server.Agents.NoteLiveEvent(acoe.Agent ?? "");
                    server.Agents.OnAgentComplete(
                        acoe.Agent ?? "",
                        acoe.TalkTime ?? 0,
                        acoe.HoldTime ?? 0);
                    // app_queue's own report that the member left the caller, agent or not: where the
                    // member's after-call work starts. Raised after OnAgentComplete so a known agent's
                    // handlers run first, and keyed by the caller's Uniqueid, as the connect report is. The
                    // queue comes from the frame's Queue header: AgentCompleteEvent has no typed member for it.
                    server.Agents.OnQueueCallerCompleted(new QueueCallerCompletion(
                        acoe.UniqueId, acoe.LinkedId, acoe.Interface, acoe.TalkTime ?? 0,
                        acoe.RawFields?.GetValueOrDefault("Queue")));
                    break;

                // app_queue rang a member for a waiting caller and the member did not answer. It changes no agent's
                // state; it is reported, keyed by the caller's Uniqueid as the connect and complete reports are. The
                // queue comes from the frame's Queue header: AgentRingNoAnswerEvent has no typed member for it.
                case AgentRingNoAnswerEvent arna:
                    server.Agents.OnQueueMemberRingNoAnswer(new QueueMemberRingNoAnswer(
                        arna.UniqueId, arna.LinkedId, arna.Interface, arna.Agent,
                        arna.RawFields?.GetValueOrDefault("Queue")));
                    break;

                // Device state events
                case DeviceStateChangeEvent dsc:
                    if (dsc.Device is not null && dsc.State is not null)
                        server.Queues.OnDeviceStateChanged(dsc.Device, dsc.State);
                    break;

                // ConfBridge events
                case ConfbridgeJoinEvent cbj:
                    server.Conferences.OnUserJoined(cbj.Conference ?? "", 0, cbj.Channel ?? "", cbj.UniqueId,
                        AmiBoolean.Parse(cbj.Muted) ?? false);
                    break;

                case ConfbridgeMuteEvent cbm:
                    server.Conferences.OnUserMuted(cbm.Conference ?? "", cbm.Channel ?? "", true);
                    break;

                case ConfbridgeUnmuteEvent cbu:
                    server.Conferences.OnUserMuted(cbu.Conference ?? "", cbu.Channel ?? "", false);
                    break;

                // TalkingStatus is null when absent or unreadable: the participant's talking state is left as it was.
                case ConfbridgeTalkingEvent cbt:
                    if (cbt.TalkingStatus is { } talking)
                        server.Conferences.OnUserTalking(cbt.Conference ?? "", cbt.Channel ?? "", talking);
                    else
                        ConferenceManagerLog.TalkingStatusUnreadable(server._logger, cbt.Conference, cbt.Channel);
                    break;

                case ConfbridgeLeaveEvent cbl:
                    server.Conferences.OnUserLeft(cbl.Conference ?? "", cbl.Channel ?? "");
                    break;

                case ConfbridgeEndEvent cbe:
                    server.Conferences.OnConferenceEnded(cbe.Conference ?? "");
                    break;

                // Bridge events
                case BridgeCreateEvent bce:
                    server.Bridges.OnBridgeCreated(
                        bce.BridgeUniqueid!,
                        bce.BridgeType,
                        bce.BridgeTechnology,
                        bce.BridgeCreator,
                        bce.BridgeName);
                    break;

                case BridgeEnterEvent bee:
                    server.Bridges.OnChannelEntered(bee.BridgeUniqueid!, bee.UniqueId!);
                    var enterBridge = server.Bridges.GetById(bee.BridgeUniqueid!);
                    if (enterBridge is not null && enterBridge.NumChannels == 2)
                    {
                        var otherUid = enterBridge.Channels.Keys.FirstOrDefault(k => k != bee.UniqueId);
                        if (otherUid is not null)
                            server.Channels.OnLink(bee.UniqueId!, otherUid);
                    }
                    break;

                case BridgeLeaveEvent ble:
                    var leaveBridge = server.Bridges.GetById(ble.BridgeUniqueid!);
                    if (leaveBridge is not null)
                    {
                        var otherUid2 = leaveBridge.Channels.Keys.FirstOrDefault(k => k != ble.UniqueId);
                        if (otherUid2 is not null)
                            server.Channels.OnUnlink(ble.UniqueId!, otherUid2);
                    }
                    server.Bridges.OnChannelLeft(ble.BridgeUniqueid!, ble.UniqueId!);
                    break;

                case BridgeDestroyEvent bde:
                    server.Bridges.OnBridgeDestroyed(bde.BridgeUniqueid!);
                    break;

                // Dial events. For an AMI Originate, Asterisk's DialBegin and DialEnd name only the dialed side
                // (DestChannel/DestUniqueid) and carry no Uniqueid: there is no calling channel to attribute the dial
                // to, so it raises no ChannelDialBegin or ChannelDialEnd. It is the ordinary shape of every originate,
                // not an anomaly, so it is neither logged nor counted. Every dial that names a destination, that one
                // included, is passed on with both ids as reported (DialBegan, DialEnded).
                // A dial with no calling channel that no one would hear ends here, as it did before it was passed on:
                // no subscriber to DialBegan, and the session engine's notice with no channel armed. It is the shape of
                // every originate, so it costs no call into the table.
                case DialBeginEvent dbe:
                    if (dbe.UniqueId is not null || server.Channels.ForwardsDialWithoutCaller)
                        server.Channels.OnDialBeginReported(dbe.UniqueId, dbe.DestUniqueid, dbe.DestChannel);
                    break;

                case DialEndEvent dee:
                    if (dee.UniqueId is not null || server.Channels.HasDialEndedSubscriber)
                        server.Channels.OnDialEndReported(dee.UniqueId, dee.DestUniqueid, dee.DialStatus);
                    break;

                // Hold events
                case HoldEvent hoe:
                    server.Channels.OnHold(hoe.UniqueId!, hoe.MusicClass);
                    break;

                case UnholdEvent uhe:
                    server.Channels.OnUnhold(uhe.UniqueId!);
                    break;

                // Transfer events
                case BlindTransferEvent bte:
                    server.Bridges.OnBlindTransfer(
                        bte.BridgeUniqueid!,
                        bte.TransfereeChannel,
                        bte.Extension,
                        bte.TransfereeContext,
                        bte.TransfererUniqueId,
                        bte.TransfereeUniqueId);
                    break;

                case AttendedTransferEvent ate:
                    server.Bridges.OnAttendedTransfer(
                        ate.OrigBridgeUniqueid!,
                        ate.SecondBridgeUniqueid,
                        ate.DestType,
                        ate.Result,
                        ate.OrigTransfererUniqueid,
                        ate.SecondTransfererUniqueid,
                        ate.TransfereeUniqueid,
                        ate.DestBridgeUniqueid);
                    break;
            }
        }

        public void OnError(Exception error)
        {
            // Before the loss is raised: a handler that reconnects at once finds the stream already ended.
            Volatile.Write(ref _streamEnded, 1);
            VerbaraServerLog.ConnectionError(server._logger, error);
            server.RaiseConnectionLost(error);
        }

        public void OnCompleted()
        {
            Volatile.Write(ref _streamEnded, 1);
            VerbaraServerLog.ConnectionClosed(server._logger);
            server.RaiseConnectionLost(null);
        }
    }
}

/// <summary>Result of an originate operation.</summary>
public sealed class OriginateResult
{
    public bool Success { get; init; }
    public string? Message { get; init; }
    public string? ChannelId { get; init; }
}

/// <summary>A fully applied channel reconciliation of the emitting instance's AMI session.</summary>
internal readonly record struct ChannelSnapshotCompletion(VerbaraServer Server, long SessionGeneration, Task? SessionIdentity);
