using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Verbara.Sdk;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.Live.Channels;

internal static partial class ChannelManagerLog
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "[CHANNEL] New: unique_id={UniqueId} name={ChannelName} state={State}")]
    public static partial void NewChannel(ILogger logger, string uniqueId, string channelName, ChannelState state);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CHANNEL] State changed: unique_id={UniqueId} state={NewState}")]
    public static partial void StateChanged(ILogger logger, string uniqueId, ChannelState newState);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CHANNEL] Hangup: unique_id={UniqueId} cause={Cause}")]
    public static partial void Hangup(ILogger logger, string uniqueId, HangupCause cause);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CHANNEL] Renamed: unique_id={UniqueId} new_name={NewName}")]
    public static partial void Renamed(ILogger logger, string uniqueId, string newName);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CHANNEL] Linked: unique_id_1={UniqueId1} unique_id_2={UniqueId2}")]
    public static partial void Linked(ILogger logger, string uniqueId1, string uniqueId2);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CHANNEL] Unlinked: unique_id_1={UniqueId1} unique_id_2={UniqueId2}")]
    public static partial void Unlinked(ILogger logger, string uniqueId1, string uniqueId2);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CHANNEL] Removed by reload: unique_id={UniqueId} name={ChannelName}")]
    public static partial void RemovedByReload(ILogger logger, string uniqueId, string channelName);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CHANNEL] Reconciled: snapshot={SnapshotCount} added={Added} removed={Removed} newer_than_snapshot={NewerThanSnapshot} departed_during_read={DepartedDuringRead}")]
    public static partial void Reconciled(ILogger logger, int snapshotCount, int added, int removed, int newerThanSnapshot, int departedDuringRead);

    // What a notification throws past the per-subscriber guard reaches the outbox's report: never a subscriber's failure.
    [LoggerMessage(Level = LogLevel.Error, Message = "[CHANNEL] Event notification failed outside its subscribers; nothing was thrown from the call")]
    public static partial void NotificationFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[CHANNEL] Subscriber failed: event={EventName} unique_id={UniqueId}; the other subscribers still receive it")]
    public static partial void SubscriberFailed(ILogger logger, Exception exception, string eventName, string uniqueId);
}

/// <summary>
/// Tracks all active Asterisk channels in real-time from AMI events.
/// Uses dual indices (UniqueId + Name) for O(1) lookups.
/// All state mutations are protected by per-entity locks for atomic updates.
/// </summary>
public sealed class ChannelManager
{
    private readonly ConcurrentDictionary<string, AsteriskChannel> _channelsByUniqueId = new();
    private readonly ConcurrentDictionary<string, AsteriskChannel> _channelsByName = new();
    private readonly ILogger _logger;

    // Post under the channel lock that orders the transition; drain after every manager lock is released. A post is
    // made only when the event has a subscriber at the change, through a static lambda that reads the event again when
    // it is raised, so a change nobody hears allocates nothing. The drains stay unconditional: an empty one is free, and
    // one may still owe entries an earlier call left behind.
    private readonly LiveEventOutbox _events;

    /// <summary>The outbox of this manager's events, exposed for deterministic tests.</summary>
    internal LiveEventOutbox Events => _events;

    /// <summary>
    /// Orders admissions and departures on one scale. Every admission takes the next value, and so
    /// does every departure recorded while a read window is open, so "admitted after a window's
    /// mark" and "departed after it" are the same comparison. Monotonic and never reset — not even
    /// by <see cref="Clear"/> — because its only job is ordering.
    /// </summary>
    private long _admissions;

    /// <summary>
    /// The manager lock. It guards every change to the unique-id table — each admission's check,
    /// stamp and insert into both indices, and each removal from both indices, by <c>Hangup</c> or
    /// by a reload — together with the read windows and the departures recorded for them: a
    /// window's opening and closing, and each departure's stamp and record. So a departure that
    /// found no window open is ordered before any window opened after it, and no admission can
    /// slip between another route's check and its insert.
    /// <para>
    /// Lock order: no subscriber is ever invoked under any channel-table lock, and no thread ever waits on a channel's
    /// <c>SyncRoot</c> while holding it. An admitting thread takes the new channel's
    /// <c>SyncRoot</c> first and this lock inside it; a removing thread releases this lock before
    /// it takes the removed channel's <c>SyncRoot</c>.
    /// </para>
    /// </summary>
    private readonly Lock _readWindowGate = new();

    /// <summary>The mark of every read window still open, one entry per window. Guarded by <see cref="_readWindowGate"/>.</summary>
    private readonly List<long> _openReadMarks = [];

    /// <summary>
    /// The departures some open read window may still need: each channel that hung up, or that a
    /// reload removed, while at least one window was open, with the stamp its departure took.
    /// Bounded by the departures observed during the reads in progress: closing a window drops
    /// every stamp no window still open can need, and with no window open the record is empty.
    /// Guarded by <see cref="_readWindowGate"/>.
    /// </summary>
    private readonly Dictionary<string, long> _departures = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, object> _linkedChannels = new(1, 31, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _departingChannels = new(1, 31, StringComparer.Ordinal);
    private static string CallKey(AsteriskChannel channel) => string.IsNullOrEmpty(channel.LinkedId) ? channel.UniqueId : channel.LinkedId;
    internal LinkedChannelSnapshot ChannelsOfLinkedId(string linkedId) => new(_linkedChannels.GetValueOrDefault(linkedId));
    internal bool HoldsLinkedId(string linkedId) => _linkedChannels.ContainsKey(linkedId);
    internal static bool IsDeparting(AsteriskChannel channel) => channel.IsOutsideTable;
    internal bool IsDeparting(string id) => _departingChannels.ContainsKey(id);
    internal bool IsHeldOrDeparting(string id) => _channelsByUniqueId.ContainsKey(id) || _departingChannels.ContainsKey(id);
    // A single-channel group reuses that channel object; multi-channel groups keep immutable arrays.
    // Readers retain the same lock-free snapshot semantics without allocating the common singleton array.
    private void AddLinkedLocked(AsteriskChannel channel)
    {
        var key = CallKey(channel);
        if (!_linkedChannels.TryGetValue(key, out var held))
            _linkedChannels[key] = channel;
        else if (held is AsteriskChannel single)
            _linkedChannels[key] = new[] { single, channel };
        else
        {
            var channels = (AsteriskChannel[])held;
            var added = new AsteriskChannel[channels.Length + 1];
            Array.Copy(channels, added, channels.Length);
            added[^1] = channel;
            _linkedChannels[key] = added;
        }
    }

    /// <summary>A test seam at the publication boundary; null in production.</summary>
    internal Action<AsteriskChannel>? BeforeDeparturePublished { get; set; }

    private void BeginDepartureLocked(AsteriskChannel channel)
    {
        BeforeDeparturePublished?.Invoke(channel);
        channel.MarkOutsideTable();
        DisarmNoCallerDialNotice(channel);
        {
            // All writers already hold _readWindowGate: only an existing incarnation needs a count read.
            if (!_departingChannels.TryAdd(channel.UniqueId, 1))
                _departingChannels[channel.UniqueId] = _departingChannels[channel.UniqueId] + 1;
        }
    }
    private void RemoveLinkedLocked(AsteriskChannel channel)
    {
        var key = CallKey(channel);
        if (!_linkedChannels.TryGetValue(key, out var held)) return;
        if (held is AsteriskChannel single)
        {
            if (ReferenceEquals(single, channel)) _linkedChannels.TryRemove(key, out _);
            return;
        }
        var channels = (AsteriskChannel[])held;
        var count = 0;
        AsteriskChannel? last = null;
        for (var i = 0; i < channels.Length; i++)
        {
            if (ReferenceEquals(channels[i], channel)) continue;
            count++;
            last = channels[i];
        }
        if (count == channels.Length) return;
        if (count == 0) _linkedChannels.TryRemove(key, out _);
        else if (count == 1) _linkedChannels[key] = last!;
        else
        {
            var remaining = new AsteriskChannel[count];
            var at = 0;
            for (var i = 0; i < channels.Length; i++)
                if (!ReferenceEquals(channels[i], channel)) remaining[at++] = channels[i];
            _linkedChannels[key] = remaining;
        }
    }

    private void AnnounceDeparture(AsteriskChannel channel)
    {
        try { Raise(ChannelRemoved, nameof(ChannelRemoved), channel); }
        finally { FinishDeparture(channel); }
    }

    private void FinishDeparture(AsteriskChannel channel)
    {
        lock (_readWindowGate)
        {
            if (_departingChannels.TryGetValue(channel.UniqueId, out var count))
            {
                if (count == 1) _departingChannels.TryRemove(channel.UniqueId, out _);
                else _departingChannels[channel.UniqueId] = count - 1;
            }
            RemoveLinkedLocked(channel);
        }
    }

    // Every channel event isolates each subscriber: see Raise. A subscriber's failure is logged at Warning and counted on
    // live.channels.subscriber_faults; the later subscribers still receive the event and nothing leaves the table.
    public event Action<AsteriskChannel>? ChannelAdded;
    public event Action<AsteriskChannel>? ChannelRemoved;
    public event Action<AsteriskChannel>? ChannelStateChanged;

    public ChannelManager(ILogger logger)
        : this(logger, LiveEventOutbox.DefaultTurnWait)
    {
    }

    /// <summary>A manager whose notifications wait up to <paramref name="turnWait"/> for the earlier ones, for tests that check the order itself.</summary>
    internal ChannelManager(ILogger logger, TimeSpan turnWait)
    {
        _logger = logger;
        _events = new LiveEventOutbox(ex => ChannelManagerLog.NotificationFailed(_logger, ex), turnWait);
    }

    public IEnumerable<AsteriskChannel> ActiveChannels => _channelsByUniqueId.Values;

    public int ChannelCount => _channelsByUniqueId.Count;

    public AsteriskChannel? GetByUniqueId(string uniqueId) =>
        _channelsByUniqueId.GetValueOrDefault(uniqueId);

    /// <summary>O(1) lookup by channel name via secondary index.</summary>
    public AsteriskChannel? GetByName(string name) =>
        _channelsByName.GetValueOrDefault(name);

    /// <summary>
    /// Reads the AMI session and buffer ordinal of the event being delivered, stamped on a channel a live event admits so
    /// that a reconciliation can tell whether that event was received before its snapshot was requested; (0, 0) outside a
    /// delivery. Null when the connection numbers no events.
    /// </summary>
    internal Func<(long Session, long Ordinal)>? SourceEventReader { get; set; }

    /// <summary>
    /// Open the window a reload reads its channel snapshot in. The window carries the admission
    /// mark read now: every channel admitted from now on carries a stamp greater than it, so
    /// <see cref="ReconcileWithSnapshot"/> can tell "the snapshot omits it" from "the snapshot is
    /// older than it". While it is open, every <c>Hangup</c> and every removal by a reload is
    /// recorded with a stamp greater than it as well, held channel or not, so the reconciliation
    /// can tell "the snapshot lists it" from "the snapshot is older than its departure".
    /// <para>
    /// The caller MUST open the window <c>before</c> it issues the request whose answer it will
    /// reconcile, keep it open until that reconciliation has returned, and dispose it on every
    /// exit — completed, refused, failed or cancelled. Opening it after the request would place
    /// every channel that arrived during the read at or below the mark and hand the reconciliation
    /// the power to end a call that is up.
    /// </para>
    /// <para>
    /// What an open window costs is bounded by the read it covers: the departures observed while
    /// it is open, tens of bytes each, all dropped once no open window needs them. Over an
    /// <c>AmiConnection</c> a <c>Status</c> read lasts at most the connection's
    /// <c>DefaultEventTimeout</c>, 5 seconds by default. With that option set to
    /// <see cref="TimeSpan.Zero"/>, or over another <c>IAmiConnection</c>, how long a read may last
    /// is the consumer's choice, and a <c>Status</c> that never answers keeps its window, and the
    /// departures recorded for it, until the read ends. There is no cap: a capped record would
    /// have to forget a departure and let the stale snapshot bring that call back.
    /// </para>
    /// <para>
    /// Several windows may be open at once — a public state request can overlap the reload after a
    /// reconnect — and each keeps its own mark.
    /// </para>
    /// </summary>
    internal SnapshotReadWindow OpenReadWindow()
    {
        lock (_readWindowGate)
        {
            var mark = Interlocked.Read(ref _admissions);
            _openReadMarks.Add(mark);
            return new SnapshotReadWindow(this, mark);
        }
    }

    /// <summary>
    /// Close one window: forget its mark and drop every recorded departure no window still open can
    /// need — those stamped at or below the smallest mark still open, and all of them when none is.
    /// A departure stamped at or below a window's mark happened before that window's request was
    /// sent, so its snapshot cannot list the channel on account of it.
    /// </summary>
    internal void CloseReadWindow(SnapshotReadWindow window)
    {
        lock (_readWindowGate)
        {
            _openReadMarks.Remove(window.Mark);
            if (_openReadMarks.Count == 0)
            {
                _departures.Clear();
                return;
            }

            var oldestOpenMark = _openReadMarks.Min();
            var noLongerNeeded = _departures
                .Where(departure => departure.Value <= oldestOpenMark)
                .Select(static departure => departure.Key)
                .ToList();
            foreach (var uniqueId in noLongerNeeded)
                _departures.Remove(uniqueId);
        }
    }

    /// <summary>
    /// Record a departure for the open read windows: stamp it on the admission counter and keep it
    /// until no open window can need it. Nothing is recorded while no window is open — any window
    /// opened later reads a mark at or above this point and its request postdates the departure.
    /// The caller holds <see cref="_readWindowGate"/>.
    /// </summary>
    private void RecordDepartureLocked(string uniqueId)
    {
        if (_openReadMarks.Count == 0)
            return;

        _departures[uniqueId] = Interlocked.Increment(ref _admissions);
    }

    /// <summary>
    /// Whether <paramref name="uniqueId"/> hung up, or was removed by another reload, after
    /// <paramref name="window"/>'s request was sent: the snapshot that window reads is then older
    /// than the departure, and its entry for the channel is stale. The caller holds
    /// <see cref="_readWindowGate"/>.
    /// </summary>
    private bool DepartedDuringLocked(string uniqueId, SnapshotReadWindow window) =>
        _departures.TryGetValue(uniqueId, out var stamp) && stamp > window.Mark;

    /// <summary>
    /// Handle a NewChannel event.
    /// <para>
    /// A channel is admitted once while the table holds it, whichever route admitted it. A
    /// <c>NewChannel</c> for a <c>UniqueId</c> the table already holds — admitted out of a reload's
    /// snapshot that reached it first, or by an earlier <c>NewChannel</c> — raises nothing,
    /// replaces nothing and records nothing: the held instance, and every reference a subscriber
    /// kept to it, stays the channel's one instance until its removal.
    /// </para>
    /// </summary>
    public void OnNewChannel(string uniqueId, string channelName, ChannelState state,
        string? callerIdNum = null, string? callerIdName = null,
        string? context = null, string? exten = null, int priority = 1,
        string? linkedId = null)
    {
        Admit(new ChannelSnapshotEntry(uniqueId, channelName, state, callerIdNum, callerIdName,
            context, exten, priority, linkedId), window: null);
        _events.Drain();
    }

    /// <summary>What one attempt to admit a channel did.</summary>
    private enum Admission
    {
        /// <summary>The channel entered the table and <see cref="ChannelAdded"/> was queued for it.</summary>
        Admitted,

        /// <summary>The table already held the <c>UniqueId</c>; nothing changed and nothing was raised.</summary>
        AlreadyHeld,

        /// <summary>The channel departed after the snapshot listing it was requested; it was not admitted.</summary>
        DepartedDuringRead,
    }

    /// <summary>
    /// The one place a channel enters the table, through either route: a live <c>NewChannel</c>
    /// (<paramref name="window"/> is <c>null</c>) or a reload's snapshot (the window that snapshot
    /// was read in, which becomes <see cref="AsteriskChannel.AdmittedFromSnapshot"/>).
    /// <para>
    /// Atomic per <c>UniqueId</c> against the other route, against <c>Hangup</c> and against a
    /// reload's removal: the check that the table does not hold the channel, the check that it did
    /// not depart during the snapshot's read, the admission stamp and the insert into both indices
    /// happen under the manager lock in one step. Without it two routes admitting one channel at
    /// the same time could both pass the check and announce it twice, the second instance
    /// replacing the first under every subscriber that kept it; and a departure could land between
    /// the check and the insert and leave a channel no further <c>Hangup</c> would ever remove.
    /// Contention tests reach those interleavings only some of the time, so the guarantee rests on
    /// this structure — one lock around check and insert, and every removal from the table taken
    /// under the same lock — rather than on a red rate.
    /// </para>
    /// <para>
    /// Posting order puts the announcement before the channel's later events. The admitting thread takes
    /// the new channel's <c>SyncRoot</c> — an object no other thread can see yet, so taking it never
    /// blocks — before the manager lock, publishes the channel, and posts <see cref="ChannelAdded"/>
    /// before releasing <c>SyncRoot</c>. Every later transition posts under that same channel lock,
    /// so its notification follows the admission in the outbox. The caller drains after releasing
    /// both locks; delivery waits for earlier notifications only up to the outbox's bounded turn wait.
    /// </para>
    /// <para>
    /// A subscriber runs with no channel-table lock held and may call back into this manager,
    /// including by waiting for another thread. Notifications caused from inside a handler are
    /// delivered after that handler and the notification's other subscribers return, never nested.
    /// </para>
    /// </summary>
    private Admission Admit(ChannelSnapshotEntry entry, SnapshotReadWindow? window)
    {
        var channel = new AsteriskChannel
        {
            UniqueId = entry.UniqueId,
            Name = entry.Name,
            State = entry.State,
            CallerIdNum = entry.CallerIdNum,
            CallerIdName = entry.CallerIdName,
            Context = entry.Context,
            Extension = entry.Extension,
            Priority = entry.Priority,
            LinkedId = entry.LinkedId,
            AdmittedFromSnapshot = window is not null,
            AdmittedFrom = window?.Origin,
            AdmittedState = entry.State
        };
        if (window is null && SourceEventReader is { } sourceReader)
        {
            var (sourceSession, sourceOrdinal) = sourceReader();
            channel.SourceSession = sourceSession;
            channel.SourceOrdinal = sourceOrdinal;
        }

        lock (channel.SyncRoot)
        {
            lock (_readWindowGate)
            {
                if (_channelsByUniqueId.ContainsKey(entry.UniqueId))
                    return Admission.AlreadyHeld;

                if (window is not null && DepartedDuringLocked(entry.UniqueId, window))
                    return Admission.DepartedDuringRead;

                // Stamped before the channel is published to either index, so a channel visible to
                // a concurrent reconciliation always carries the mark that ordered it.
                channel.AdmissionMark = Interlocked.Increment(ref _admissions);
                channel.MarkInsideTable();
                _channelsByUniqueId[entry.UniqueId] = channel;
                _channelsByName[entry.Name] = channel;
                AddLinkedLocked(channel);
            }

            LiveMetrics.ChannelsCreated.Add(1);
            ChannelManagerLog.NewChannel(_logger, entry.UniqueId, entry.Name, entry.State);
            if (ChannelAdded is not null)
                _events.Post(static (m, c, _) => ((ChannelManager)m).Raise(((ChannelManager)m).ChannelAdded, nameof(ChannelAdded), (AsteriskChannel)c!), this, channel, null);
        }

        return Admission.Admitted;
    }

    /// <summary>
    /// Visit each channel under its own lock, only if the table still holds that instance.
    /// A removal may leave the table during the visit, but posts its notification only after
    /// acquiring this same channel lock. The callback may take a call lock: channel precedes call.
    /// Callers must therefore enter the walk outside any call lock.
    /// </summary>
    internal void VisitHeld(Action<AsteriskChannel> visit)
    {
        foreach (var channel in _channelsByUniqueId.Values)
            VisitHeldChannel(channel, visit);
    }

    /// <summary>Visit only the held instances in one linked-id group, with the same lock order.</summary>
    internal void VisitHeld(string linkedId, Action<AsteriskChannel> visit)
    {
        var channels = ChannelsOfLinkedId(linkedId);
        for (var i = 0; i < channels.Length; i++)
            VisitHeldChannel(channels[i], visit);
    }

    private void VisitHeldChannel(AsteriskChannel channel, Action<AsteriskChannel> visit)
    {
        lock (channel.SyncRoot)
        {
            lock (_readWindowGate)
            {
                if (!_channelsByUniqueId.TryGetValue(channel.UniqueId, out var held) || !ReferenceEquals(held, channel))
                    return;
            }
            visit(channel);
        }
    }

    /// <summary>
    /// Delivers one channel event to each of <paramref name="handlers"/> in subscription order, each in its own guard: a
    /// subscriber that throws is counted on <c>live.channels.subscriber_faults</c> and logged once at Warning with the
    /// event and the channel, and the later subscribers still receive the event. Nothing a subscriber throws leaves
    /// this method, so it reaches neither the outbox nor the call that made the change, and a reconciliation in
    /// progress goes on. A logger that throws while reporting is ignored: the fault is already counted.
    /// <see cref="OutOfMemoryException"/> is not caught. Only what throws on the delivering thread is caught.
    /// <para>
    /// The invocation list is walked with <see cref="Delegate.EnumerateInvocationList{TDelegate}"/>, a struct
    /// enumerator, so a delivery allocates nothing whatever the number of subscribers.
    /// </para>
    /// </summary>
    private void Raise(Action<AsteriskChannel>? handlers, string eventName, AsteriskChannel channel)
    {
        if (handlers is null)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(channel);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LiveMetrics.ChannelSubscriberFaults.Add(1);
                ReportSubscriberFailure(ex, eventName, channel.UniqueId);
            }
        }
    }

    private void ReportSubscriberFailure(Exception failure, string eventName, string uniqueId)
    {
        try
        {
            ChannelManagerLog.SubscriberFailed(_logger, failure, eventName, uniqueId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The log line is the only trace a subscriber's failure leaves; when the logger fails too, the fault stays
            // counted and the event goes on to the later subscribers.
        }
    }

    /// <summary>
    /// Handle a <c>Newexten</c> event: the held channel moves to the reported dialplan step. <see cref="AsteriskChannel.Context"/>,
    /// <see cref="AsteriskChannel.Extension"/> and <see cref="AsteriskChannel.Priority"/> take the reported values and
    /// <see cref="AsteriskChannel.ExtensionHistory"/> records the visit, keeping the last 100. Then
    /// <see cref="ChannelDialplanStep"/> is raised, when it has a subscriber, and <see cref="DialplanStepNoticed"/>, when
    /// the step was asked for; with neither, the step queues nothing.
    /// <para>
    /// A report for a channel the table does not hold, or one missing any of the three values, changes nothing, raises
    /// nothing and allocates nothing. Asterisk sends <c>Newexten</c> only to a manager user that reads the <c>dialplan</c> class
    /// and whose filter lets it through; on any other connection the channel keeps the location it was admitted with.
    /// </para>
    /// </summary>
    public void OnNewExten(string uniqueId, string? context, string? exten, int? priority)
    {
        if (string.IsNullOrEmpty(context) || string.IsNullOrEmpty(exten) || priority is not { } step)
            return;
        if (!_channelsByUniqueId.TryGetValue(uniqueId, out var channel))
            return;

        var posted = false;
        lock (channel.SyncRoot)
        {
            // A repeated value keeps the string the channel already holds, so the history does not retain one copy per
            // frame of the same context or extension.
            var heldContext = string.Equals(channel.Context, context, StringComparison.Ordinal) ? channel.Context! : context;
            var heldExten = string.Equals(channel.Extension, exten, StringComparison.Ordinal) ? channel.Extension! : exten;
            channel.Context = heldContext;
            channel.Extension = heldExten;
            channel.Priority = step;
            channel.AddExtensionHistory(new ExtensionHistoryEntry(heldContext, heldExten, step, DateTimeOffset.UtcNow));
            // The internal notice rides on the public event's entry, raised right after it, and is queued only for a
            // step someone asked for: a channel armed by ArmDialplanStepNotice, or the first step after an arm of the
            // whole table. Any other step costs Verbara.Sdk.Sessions two reads.
            var notice = DialplanStepNoticed is not null && TakeDialplanStepNotice(channel);
            if (ChannelDialplanStep is not null || notice)
            {
                _events.Post(static (m, c, n) =>
                {
                    var manager = (ChannelManager)m;
                    var stepped = (AsteriskChannel)c!;
                    manager.Raise(manager.ChannelDialplanStep, nameof(ChannelDialplanStep), stepped);
                    if (n is not null)
                        manager.Raise(manager.DialplanStepNoticed, nameof(DialplanStepNoticed), stepped);
                }, this, channel, notice ? channel : null);
                posted = true;
            }
        }

        // Only a step someone hears drains: the most frequent AMI event pays nothing more when no one does.
        if (posted)
            _events.Drain();
    }

    /// <summary>
    /// Handle a <c>NewCallerid</c> event: the held channel takes the reported calling number and name, verbatim,
    /// <c>&lt;unknown&gt;</c> included, and nothing else moves. A header the frame does not carry leaves its member as
    /// it was. A report for a channel the table no longer holds (one that arrives after its <c>Hangup</c>) changes
    /// nothing and allocates nothing. No channel event is raised.
    /// </summary>
    public void OnNewCallerId(string uniqueId, string? callerIdNum, string? callerIdName)
    {
        if (!_channelsByUniqueId.TryGetValue(uniqueId, out var channel))
            return;

        lock (channel.SyncRoot)
        {
            if (callerIdNum is not null)
                channel.CallerIdNum = callerIdNum;
            if (callerIdName is not null)
                channel.CallerIdName = callerIdName;
        }
    }

    /// <summary>Handle a NewState event (channel state changed).</summary>
    public void OnNewState(string uniqueId, ChannelState newState, string? channelName = null)
    {
        if (_channelsByUniqueId.TryGetValue(uniqueId, out var channel))
        {
            lock (channel.SyncRoot)
            {
                channel.State = newState;
                if (channelName is not null)
                {
                    _channelsByName.TryRemove(channel.Name, out _);
                    channel.Name = channelName;
                    _channelsByName[channelName] = channel;
                }
                if (ChannelStateChanged is not null)
                    _events.Post(static (m, c, _) => ((ChannelManager)m).Raise(((ChannelManager)m).ChannelStateChanged, nameof(ChannelStateChanged), (AsteriskChannel)c!), this, channel, null);
            }
            ChannelManagerLog.StateChanged(_logger, uniqueId, newState);
        }
        _events.Drain();
    }

    /// <summary>
    /// Handle a Hangup event.
    /// <para>
    /// While a state reload is reading its channel snapshot, the hangup is also recorded for that
    /// read, whether or not the table holds the channel: the snapshot may have been answered before
    /// the hangup and still list the channel, and a channel the SDK never held — one that started
    /// while the connection was down — must not be admitted from it either, since no further
    /// <c>Hangup</c> would ever remove it.
    /// </para>
    /// </summary>
    public void OnHangup(string uniqueId, HangupCause cause = HangupCause.NormalClearing)
    {
        AsteriskChannel? channel;
        lock (_readWindowGate)
        {
            RecordDepartureLocked(uniqueId);
            if (!_channelsByUniqueId.TryGetValue(uniqueId, out channel))
                return;
            BeginDepartureLocked(channel);
            _channelsByUniqueId.TryRemove(uniqueId, out _);
            _channelsByName.TryRemove(channel.Name, out _);
        }

        // Taken after the manager lock is released. Admission posted under this same channel lock,
        // so this removal follows it in the outbox without holding a lock while subscribers run.
        lock (channel.SyncRoot)
        {
            channel.HangupCause = cause;
            channel.State = ChannelState.Down;
            if (ChannelRemoved is not null)
                _events.Post(static (m, c, _) => ((ChannelManager)m).AnnounceDeparture((AsteriskChannel)c!), this, channel, null);
            else
                FinishDeparture(channel);
        }
        LiveMetrics.ChannelsDestroyed.Add(1);
        ChannelManagerLog.Hangup(_logger, uniqueId, cause);
        _events.Drain();
    }

    /// <summary>Handle a Rename event.</summary>
    public void OnRename(string uniqueId, string newName)
    {
        if (_channelsByUniqueId.TryGetValue(uniqueId, out var channel))
        {
            lock (channel.SyncRoot)
            {
                _channelsByName.TryRemove(channel.Name, out _);
                channel.Name = newName;
                _channelsByName[newName] = channel;
            }
            ChannelManagerLog.Renamed(_logger, uniqueId, newName);
        }
    }

    /// <summary>Handle channel link (bridge).</summary>
    public void OnLink(string uniqueId1, string uniqueId2)
    {
        var ch1 = GetByUniqueId(uniqueId1);
        var ch2 = GetByUniqueId(uniqueId2);
        if (ch1 is not null && ch2 is not null)
        {
            ch1.LinkedChannel = ch2;
            ch2.LinkedChannel = ch1;
            ChannelManagerLog.Linked(_logger, uniqueId1, uniqueId2);
        }
    }

    /// <summary>Handle channel unlink.</summary>
    public void OnUnlink(string uniqueId1, string uniqueId2)
    {
        var ch1 = GetByUniqueId(uniqueId1);
        var ch2 = GetByUniqueId(uniqueId2);
        if (ch1 is not null) ch1.LinkedChannel = null;
        if (ch2 is not null) ch2.LinkedChannel = null;
        ChannelManagerLog.Unlinked(_logger, uniqueId1, uniqueId2);
    }

    public event Action<AsteriskChannel>? ChannelDialBegin;
    public event Action<AsteriskChannel>? ChannelDialEnd;
    public event Action<AsteriskChannel>? ChannelHeld;
    public event Action<AsteriskChannel>? ChannelUnheld;

    /// <summary>
    /// Fires for every <c>DialBegin</c> that names a destination channel (<c>DestUniqueid</c>), with the dialing
    /// channel's and the destination's unique ids as reported (<see cref="ChannelDialInfo"/>).
    /// <para>
    /// Unlike <see cref="ChannelDialBegin"/>, which is raised only for a dialing channel the table holds, it is raised
    /// whether or not the table holds either channel, and for a dial that names no dialing channel, the shape of every
    /// AMI <c>Originate</c> (<see cref="ChannelDialInfo.CallerUniqueId"/> is then <see langword="null"/>). A dial whose
    /// dialing channel the table holds raises <see cref="ChannelDialBegin"/> first, then this event. A <c>DialBegin</c>
    /// that names no destination raises nothing here. Like every channel event, each subscriber is isolated: one that
    /// throws is logged and counted, and the later ones still receive the dial.
    /// </para>
    /// </summary>
    public event Action<ChannelDialInfo>? DialBegan;

    /// <summary>
    /// Fires for every <c>DialEnd</c> that names a destination channel (<c>DestUniqueid</c>), with the two unique ids and
    /// the <c>DialStatus</c> as reported (<see cref="ChannelDialInfo"/>): the dial it closes is the
    /// <see cref="DialBegan"/> with the same two ids. Raised under the same rules as <see cref="DialBegan"/>, after
    /// <see cref="ChannelDialEnd"/> when that one is raised.
    /// </summary>
    public event Action<ChannelDialInfo>? DialEnded;

    /// <summary>
    /// Fires when a held channel moves to a dialplan step: once for each <c>Newexten</c> that
    /// <see cref="OnNewExten"/> applies, after the channel's <see cref="AsteriskChannel.Context"/>,
    /// <see cref="AsteriskChannel.Extension"/> and <see cref="AsteriskChannel.Priority"/> took the reported values. A
    /// report <see cref="OnNewExten"/> ignores (a channel the table does not hold, a missing value) raises nothing.
    /// Asterisk sends <c>Newexten</c> only to a manager user that reads the <c>dialplan</c> class and whose filter lets
    /// it through, so on any other connection this event never fires. The channel's location may have moved on by the
    /// time a subscriber reads it; <see cref="AsteriskChannel.ExtensionHistory"/> keeps each step.
    /// </summary>
    public event Action<AsteriskChannel>? ChannelDialplanStep;

    /// <summary>
    /// Fires for a dialplan step someone asked for: the next step of a channel armed by
    /// <see cref="ArmDialplanStepNotice(string)"/>, and the first step of any channel after
    /// <see cref="ArmDialplanStepNotice()"/>. Each arm is spent by the step it notices. Read by Verbara.Sdk.Sessions,
    /// which needs only those steps: unlike a subscriber to <see cref="ChannelDialplanStep"/>, a subscriber here queues
    /// nothing for any other step. Raised from the same queued notification as <see cref="ChannelDialplanStep"/>, right
    /// after it; each subscriber isolated as there.
    /// </summary>
    internal event Action<AsteriskChannel>? DialplanStepNoticed;

    // 1 while the next step of any channel is noticed; spent by that step. Written with Interlocked, read with Volatile.
    private int _nextStepNoticed;

    /// <summary>
    /// Asks for the next dialplan step of any channel on <see cref="DialplanStepNoticed"/>. Called by Verbara.Sdk.Sessions
    /// when it attaches and when it reads a new AMI session, and by the server before it reloads a new session.
    /// </summary>
    internal void ArmDialplanStepNotice() => Interlocked.Exchange(ref _nextStepNoticed, 1);

    /// <summary>
    /// Asks for the next dialplan step of the channel <paramref name="uniqueId"/> on <see cref="DialplanStepNoticed"/>,
    /// and for the start of its hang-up on <see cref="HangupBegunNoticed"/>, whichever comes first. Returns whether the
    /// channel was armed: a channel the table does not hold, or one whose hang-up has already begun, is not. An arm that
    /// races the report of the hang-up is refused or spent by it, never left behind. Takes no lock: Verbara.Sdk.Sessions
    /// calls it under a call's lock, which <see cref="VisitHeld(Action{AsteriskChannel})"/> orders after a channel's.
    /// </summary>
    internal bool ArmDialplanStepNotice(string uniqueId) =>
        _channelsByUniqueId.TryGetValue(uniqueId, out var channel) && channel.TryArmStepNotice();

    /// <summary>
    /// Fires when the hang-up of a channel armed by <see cref="ArmDialplanStepNotice(string)"/> begins before its next
    /// dialplan step: Asterisk reported a requested hang-up of it (<c>SoftHangupRequest</c> or <c>HangupRequest</c>) or
    /// its hang-up handler running (<c>HangupHandlerRun</c>). The notice spends the arm. Read by Verbara.Sdk.Sessions,
    /// for which the channel's later steps are its hang-up's, not its dialplan going on. Queued on the same outbox as
    /// <see cref="DialplanStepNoticed"/>, so the two keep Asterisk's order; each subscriber isolated as there.
    /// </summary>
    internal event Action<AsteriskChannel>? HangupBegunNoticed;

    /// <summary>
    /// The server's entry for a report that the hang-up of the channel <paramref name="uniqueId"/> has begun
    /// (<c>SoftHangupRequest</c>, <c>HangupRequest</c>, <c>HangupHandlerRun</c>). With a subscriber to
    /// <see cref="HangupBegunNoticed"/>, a channel the table holds keeps the fact for the rest of its life, so a later
    /// <see cref="ArmDialplanStepNotice(string)"/> refuses it whatever order the reports reach the engine in; an armed
    /// channel spends its arm and raises the notice. With no subscriber, or for a channel the table does not hold, the
    /// report changes nothing and allocates nothing; neither does it for a channel that is not armed.
    /// </summary>
    internal void OnHangupBegun(string? uniqueId)
    {
        if (HangupBegunNoticed is null || uniqueId is null || !_channelsByUniqueId.TryGetValue(uniqueId, out var channel))
            return;

        // The channel's lock orders the notice in the outbox after the steps reported before it; the fact and the arm are
        // one atomic word, which an arm or a withdrawal on another thread moves without that lock.
        lock (channel.SyncRoot)
        {
            if (!channel.BeginHangup())
                return;
            _events.Post(static (m, c, _) =>
            {
                var manager = (ChannelManager)m;
                manager.Raise(manager.HangupBegunNoticed, nameof(HangupBegunNoticed), (AsteriskChannel)c!);
            }, this, channel, null);
        }

        _events.Drain();
    }

    /// <summary>
    /// Withdraws the ask of <see cref="ArmDialplanStepNotice(string)"/> for the channel <paramref name="uniqueId"/>, so
    /// its next dialplan step queues no notice. Called by Verbara.Sdk.Sessions when the call that armed the channel no
    /// longer waits for that step. A channel the table does not hold, or one not armed, is left as it is. Takes no lock,
    /// as <see cref="ArmDialplanStepNotice(string)"/>.
    /// </summary>
    internal void DisarmDialplanStepNotice(string uniqueId)
    {
        if (_channelsByUniqueId.TryGetValue(uniqueId, out var channel))
            channel.TakeStepNotice();
    }

    /// <summary>
    /// Whether the hang-up of the channel <paramref name="uniqueId"/> has begun, as <see cref="OnHangupBegun"/> recorded
    /// it: <see langword="false"/> for a channel the table does not hold, and for every channel while no one listens on
    /// <see cref="HangupBegunNoticed"/>. Read by Verbara.Sdk.Sessions; allocates nothing and takes no lock, as
    /// <see cref="ArmDialplanStepNotice(string)"/>.
    /// </summary>
    internal bool HasHangupBegun(string uniqueId) =>
        _channelsByUniqueId.TryGetValue(uniqueId, out var channel) && channel.HangupBegun;

    // Spends the channel's arm and the table's, and says whether either was set.
    private bool TakeDialplanStepNotice(AsteriskChannel channel)
    {
        var noticed = channel.TakeStepNotice();
        if (Volatile.Read(ref _nextStepNoticed) != 0 && Interlocked.Exchange(ref _nextStepNoticed, 0) != 0)
            noticed = true;
        return noticed;
    }

    /// <summary>
    /// Fires for a <c>DialBegin</c> that names a destination channel and no dialing channel (the shape of every AMI
    /// <c>Originate</c>), with the destination's unique id as reported, when the dial was asked for: its destination is
    /// a channel armed by <see cref="ArmNoCallerDialNotice"/>, or one the table does not hold. Read by
    /// Verbara.Sdk.Sessions, which needs only those dials: unlike a subscriber to <see cref="DialBegan"/>, a subscriber
    /// here queues nothing for a dial that names a dialing channel, nor for one to a channel no one armed. Raised from the
    /// same queued notification as <see cref="DialBegan"/>, right after it; each subscriber isolated as there.
    /// </summary>
    internal event Action<string>? NoCallerDialBegan;

    // The argument that tells a queued dial with no caller to raise NoCallerDialBegan after DialBegan.
    private static readonly object NoCallerDialNoticed = new();

    // How many channels of the table are armed for a dial with no caller. Written with Interlocked, each change paired
    // with its channel's own flag; read with Volatile.
    private int _armedNoCallerDials;

    /// <summary>
    /// Asks for the next dial with no caller whose destination is <paramref name="channel"/> on
    /// <see cref="NoCallerDialBegan"/>; spent by that dial, and dropped when the channel leaves the table. Called by
    /// Verbara.Sdk.Sessions for each channel of a call whose caller's own cause may decide its ending, the only calls such
    /// a dial changes.
    /// </summary>
    internal void ArmNoCallerDialNotice(AsteriskChannel channel)
    {
        if (Interlocked.Exchange(ref channel.NextNoCallerDialNoticed, (byte)1) == 0)
            Interlocked.Increment(ref _armedNoCallerDials);
        // A channel that left the table meanwhile keeps no arm: no dial can name it any more.
        if (channel.IsOutsideTable)
            DisarmNoCallerDialNotice(channel);
    }

    // Drops the channel's arm, if any, and says whether it had one.
    private bool DisarmNoCallerDialNotice(AsteriskChannel channel)
    {
        if (Interlocked.Exchange(ref channel.NextNoCallerDialNoticed, (byte)0) == 0)
            return false;
        Interlocked.Decrement(ref _armedNoCallerDials);
        return true;
    }

    // Whether a dial with no caller to destUniqueId was asked for: its destination is armed (the arm is spent), or the
    // table does not hold it, so no one could arm it and the subscriber must hear it to count it. With no channel armed,
    // no call's caller-cause proof is left for such a dial to change, wherever it points, so it is not asked for: the
    // server's test (ForwardsDialWithoutCaller) already read that and did not call in, and this read covers a caller
    // that does not test first.
    private bool TakeNoCallerDialNotice(string destUniqueId)
    {
        if (Volatile.Read(ref _armedNoCallerDials) == 0)
            return false;
        return !_channelsByUniqueId.TryGetValue(destUniqueId, out var destination)
            || DisarmNoCallerDialNotice(destination);
    }

    /// <summary>
    /// Whether anyone would hear a dial with no caller: a subscriber to <see cref="DialBegan"/>, or one to
    /// <see cref="NoCallerDialBegan"/> while a channel is armed (with none armed that notice takes no such dial, wherever
    /// it points). The server's test before such a dial, so one no one would hear costs this test and no call into the
    /// table. Allocates nothing.
    /// </summary>
    internal bool ForwardsDialWithoutCaller =>
        DialBegan is not null || (NoCallerDialBegan is not null && Volatile.Read(ref _armedNoCallerDials) != 0);

    /// <summary>
    /// Fires for each <c>DialBegin</c> whose dialing channel the table holds and that names a destination, with that
    /// channel and the destination's unique id as reported. Read by Verbara.Sdk.Sessions, which pairs a dial with its end
    /// by both ids. Raised from the same queued notification as <see cref="ChannelDialBegin"/>, right after it, so a
    /// subscriber here queues nothing more for the dial; each subscriber isolated as there.
    /// </summary>
    internal event Action<AsteriskChannel, string>? CallerDialBegan;

    /// <summary>
    /// Fires for each <c>DialEnd</c> whose dialing channel the table holds and that names a destination, with that
    /// channel, the destination's unique id and the <c>DialStatus</c> as reported. Raised from the same queued
    /// notification as <see cref="ChannelDialEnd"/>, right after it; see <see cref="CallerDialBegan"/>.
    /// </summary>
    internal event Action<AsteriskChannel, string, string?>? CallerDialEnded;

    /// <summary>Whether anyone subscribes to <see cref="DialEnded"/>: the server's test before a dial with no caller.</summary>
    internal bool HasDialEndedSubscriber => DialEnded is not null;

    public void OnDialBegin(string uniqueId, string destUniqueId, string destChannel, string? dialString) =>
        OnDialBeginReported(uniqueId, destUniqueId, destChannel);

    public void OnDialEnd(string uniqueId, string? dialStatus) =>
        OnDialEndReported(uniqueId, destUniqueId: null, dialStatus);

    /// <summary>
    /// The server's entry for a <c>DialBegin</c>, with each value as reported: a dialing channel the table holds takes
    /// <paramref name="destChannel"/> as its <see cref="AsteriskChannel.DialedChannel"/> and raises
    /// <see cref="ChannelDialBegin"/>, as <see cref="OnDialBegin(string, string, string, string?)"/> always did; then
    /// <see cref="DialBegan"/> is raised for any dial that names a destination, a dial with no dialing channel included.
    /// </summary>
    internal void OnDialBeginReported(string? uniqueId, string? destUniqueId, string? destChannel)
    {
        // Read once: a dial no one hears is neither queued nor costs more than this test.
        var announce = destUniqueId is not null && DialBegan is not null;
        if (uniqueId is not null && _channelsByUniqueId.TryGetValue(uniqueId, out var channel))
        {
            lock (channel.SyncRoot)
            {
                channel.DialedChannel = destChannel;
                // One queued notification raises both: the public begin, then the internal one that carries the pair.
                if (ChannelDialBegin is not null || (destUniqueId is not null && CallerDialBegan is not null))
                    _events.Post(static (m, c, d) =>
                    {
                        var manager = (ChannelManager)m;
                        var dialing = (AsteriskChannel)c!;
                        manager.Raise(manager.ChannelDialBegin, nameof(ChannelDialBegin), dialing);
                        if (d is string dest)
                            manager.RaiseCallerDial(dialing, dest, null, ended: false);
                    }, this, channel, destUniqueId);
                if (announce)
                    PostDialBegan(uniqueId, destUniqueId!, noCaller: false);
            }
            _events.Drain();
            return;
        }

        // A dial with no dialing channel is also the internal notice's when it was asked for. The notice rides on the
        // public event's entry, raised right after it, so a dial queues at most one entry, and one no one asked for and no
        // one hears queues nothing.
        var noCaller = uniqueId is null && destUniqueId is not null && NoCallerDialBegan is not null
            && TakeNoCallerDialNotice(destUniqueId);
        if (!announce && !noCaller)
            return;
        PostDialBegan(uniqueId, destUniqueId!, noCaller);
        _events.Drain();
    }

    /// <summary>
    /// The server's entry for a <c>DialEnd</c>, with each value as reported: a dialing channel the table holds takes
    /// <paramref name="dialStatus"/> as its <see cref="AsteriskChannel.DialStatus"/> and raises
    /// <see cref="ChannelDialEnd"/>, as <see cref="OnDialEnd(string, string?)"/> always did; then
    /// <see cref="DialEnded"/> is raised for any dial that names a destination, a dial with no dialing channel included.
    /// </summary>
    internal void OnDialEndReported(string? uniqueId, string? destUniqueId, string? dialStatus)
    {
        var announce = destUniqueId is not null && DialEnded is not null;
        if (uniqueId is not null && _channelsByUniqueId.TryGetValue(uniqueId, out var channel))
        {
            lock (channel.SyncRoot)
            {
                channel.DialStatus = dialStatus;
                if (ChannelDialEnd is not null || (destUniqueId is not null && CallerDialEnded is not null))
                    _events.Post(static (m, c, d, status) =>
                    {
                        var manager = (ChannelManager)m;
                        var dialing = (AsteriskChannel)c!;
                        manager.Raise(manager.ChannelDialEnd, nameof(ChannelDialEnd), dialing);
                        if (d is string dest)
                            manager.RaiseCallerDial(dialing, dest, (string?)status, ended: true);
                    }, this, channel, destUniqueId, dialStatus);
                if (announce)
                    PostDialEnded(uniqueId, destUniqueId!, dialStatus);
            }
            _events.Drain();
            return;
        }

        if (!announce)
            return;
        PostDialEnded(uniqueId, destUniqueId!, dialStatus);
        _events.Drain();
    }

    // The values travel as the outbox's own arguments, so a queued dial costs the entry and nothing else. A dial with no
    // caller that was asked for raises NoCallerDialBegan from the same entry, right after DialBegan; DialBegan is
    // raised only when it has a subscriber, so an entry queued for the notice alone builds no ChannelDialInfo.
    private void PostDialBegan(string? uniqueId, string destUniqueId, bool noCaller) =>
        _events.Post(static (m, caller, dest, notice) =>
        {
            var manager = (ChannelManager)m;
            if (manager.DialBegan is { } handlers)
                manager.RaiseDial(handlers, nameof(DialBegan), new ChannelDialInfo((string?)caller, (string)dest!, null));
            if (notice is not null)
                manager.RaiseNoCallerDial(manager.NoCallerDialBegan, (string)dest!);
        }, this, uniqueId, destUniqueId, noCaller ? NoCallerDialNoticed : null);

    private void PostDialEnded(string? uniqueId, string destUniqueId, string? dialStatus) =>
        _events.Post(static (m, caller, dest, status) =>
        {
            var manager = (ChannelManager)m;
            manager.RaiseDial(manager.DialEnded, nameof(DialEnded), new ChannelDialInfo((string?)caller, (string)dest!, (string?)status));
        }, this, uniqueId, destUniqueId, dialStatus);

    /// <summary>The <see cref="ChannelDialInfo"/> shape of <see cref="Raise"/>: each subscriber in its own guard.</summary>
    private void RaiseDial(Action<ChannelDialInfo>? handlers, string eventName, ChannelDialInfo dial)
    {
        if (handlers is null)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(dial);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LiveMetrics.ChannelSubscriberFaults.Add(1);
                ReportSubscriberFailure(ex, eventName, dial.CallerUniqueId ?? dial.DestinationUniqueId);
            }
        }
    }

    /// <summary>
    /// The <see cref="CallerDialBegan"/> and <see cref="CallerDialEnded"/> shape of <see cref="Raise"/>: each subscriber
    /// in its own guard.
    /// </summary>
    private void RaiseCallerDial(AsteriskChannel dialing, string destUniqueId, string? dialStatus, bool ended)
    {
        if (ended)
        {
            if (CallerDialEnded is not { } endHandlers)
                return;
            foreach (var handler in Delegate.EnumerateInvocationList(endHandlers))
            {
                try
                {
                    handler(dialing, destUniqueId, dialStatus);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LiveMetrics.ChannelSubscriberFaults.Add(1);
                    ReportSubscriberFailure(ex, nameof(CallerDialEnded), dialing.UniqueId);
                }
            }
            return;
        }

        if (CallerDialBegan is not { } beginHandlers)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(beginHandlers))
        {
            try
            {
                handler(dialing, destUniqueId);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LiveMetrics.ChannelSubscriberFaults.Add(1);
                ReportSubscriberFailure(ex, nameof(CallerDialBegan), dialing.UniqueId);
            }
        }
    }

    /// <summary>The <see cref="NoCallerDialBegan"/> shape of <see cref="Raise"/>: each subscriber in its own guard.</summary>
    private void RaiseNoCallerDial(Action<string>? handlers, string destUniqueId)
    {
        if (handlers is null)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(destUniqueId);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LiveMetrics.ChannelSubscriberFaults.Add(1);
                ReportSubscriberFailure(ex, nameof(NoCallerDialBegan), destUniqueId);
            }
        }
    }

    public void OnHold(string uniqueId, string? musicClass)
    {
        if (!_channelsByUniqueId.TryGetValue(uniqueId, out var channel)) return;
        lock (channel.SyncRoot)
        {
            channel.IsOnHold = true;
            channel.HoldMusicClass = musicClass;
            if (ChannelHeld is not null)
                _events.Post(static (m, c, _) => ((ChannelManager)m).Raise(((ChannelManager)m).ChannelHeld, nameof(ChannelHeld), (AsteriskChannel)c!), this, channel, null);
        }
        _events.Drain();
    }

    public void OnUnhold(string uniqueId)
    {
        if (!_channelsByUniqueId.TryGetValue(uniqueId, out var channel)) return;
        lock (channel.SyncRoot)
        {
            channel.IsOnHold = false;
            channel.HoldMusicClass = null;
            if (ChannelUnheld is not null)
                _events.Post(static (m, c, _) => ((ChannelManager)m).Raise(((ChannelManager)m).ChannelUnheld, nameof(ChannelUnheld), (AsteriskChannel)c!), this, channel, null);
        }
        _events.Drain();
    }

    /// <summary>Get channels filtered by state (lazy, zero-alloc).</summary>
    public IEnumerable<AsteriskChannel> GetChannelsByState(ChannelState state) =>
        _channelsByUniqueId.Values.Where(c => c.State == state);

    /// <summary>
    /// Get channels filtered by technology prefix (lazy; no collection is materialized).
    /// Example: "WebSocket", "PJSIP", "AudioSocket".
    /// </summary>
    public IEnumerable<AsteriskChannel> GetChannelsByTechnology(string technology)
    {
        var prefix = string.Concat(technology, "/");
        return _channelsByName
            .Where(kvp => kvp.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(static kvp => kvp.Value);
    }

    /// <summary>Count channels by technology without materializing a collection.</summary>
    public int CountChannelsByTechnology(string technology)
    {
        var prefix = string.Concat(technology, "/");
        return _channelsByName.Count(kvp => kvp.Key.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Reconcile the tracked channel table against a <c>complete</c> reload snapshot: raise
    /// <see cref="ChannelAdded"/> for every snapshot entry not already held that did not depart
    /// while the snapshot was read, and <see cref="ChannelRemoved"/> for every held channel the
    /// snapshot does not contain.
    /// <para>
    /// A channel the snapshot still contains is kept exactly as it is — the same instance, so its
    /// <see cref="AsteriskChannel.LinkedId"/>, <see cref="AsteriskChannel.LinkedChannel"/>,
    /// <see cref="AsteriskChannel.IsOnHold"/>, <see cref="AsteriskChannel.DialedChannel"/>,
    /// <see cref="AsteriskChannel.ExtensionHistory"/> and <see cref="AsteriskChannel.CreatedAt"/>
    /// all survive — and no event is raised for it. An identical snapshot therefore raises nothing
    /// at all.
    /// </para>
    /// <para>
    /// A held channel's <see cref="AsteriskChannel.State"/> is <b>not</b> refreshed from the
    /// snapshot, and that is a decision rather than an omission. It was first taken because the
    /// snapshot's state was always <see cref="ChannelState.Unknown"/> — the reload read a header no
    /// Asterisk version sends — and refreshing would have overwritten a genuine <c>Up</c> with it.
    /// The header is read correctly now, and the decision still holds on other evidence: the
    /// snapshot is older than the events that arrived while it was being read, and the admission
    /// mark orders <em>admissions</em> only, so nothing here can tell a snapshot state from a
    /// <c>NewState</c> that overtook it. Refreshing would hand the reload the power to push a call
    /// that answered during the read back to <c>Ringing</c> — the defect the admission mark forbids
    /// for a channel's existence, applied to its state. The price is stated plainly: a call whose state changed while
    /// the link was down keeps the last state the SDK observed live, and the reload never corrects
    /// it. That is stale, but it is always a state Asterisk really reported, never an invented one.
    /// Refreshing safely needs a per-channel mutation mark, which is a design extension and not this
    /// method's to take.
    /// </para>
    /// <para>
    /// The parameter is an <see cref="IReadOnlyCollection{T}"/> rather than an
    /// <see cref="IEnumerable{T}"/> on purpose: only a snapshot that was read to completion may be
    /// reconciled. Absence from an unfinished snapshot is not evidence that a channel is gone, and
    /// a caller streaming a lazy sequence in here could end a live call by mistake. Buffering the
    /// snapshot is the caller's job.
    /// </para>
    /// <para>
    /// A channel removed here left because the snapshot proved Asterisk no longer has it, not
    /// because a <c>Hangup</c> was observed. It therefore carries
    /// <see cref="AsteriskChannel.RemovedByReload"/> and is given no hangup cause: a subscriber
    /// must be able to tell an ending nobody observed from one Asterisk reported.
    /// </para>
    /// <para>
    /// Absence from the snapshot is evidence only about channels the snapshot could have contained.
    /// Live events resume before a reload completes, so a call that starts while the snapshot is
    /// being read is admitted to this table and is legitimately missing from it; the snapshot is
    /// older than that channel and says nothing about it. The mark of <paramref name="window"/> is
    /// where that line is drawn — see <see cref="OpenReadWindow"/>.
    /// </para>
    /// <para>
    /// Presence in the snapshot is likewise evidence only up to the moment Asterisk answered. A
    /// channel that hung up, or that another reload removed, after the window was opened may still
    /// be listed; it is not admitted, because no further <c>Hangup</c> would ever remove it and it
    /// would hold its call open. That holds whether or not the table held the channel when the read
    /// began, and for a departure observed while this reconciliation is already running.
    /// </para>
    /// </summary>
    /// <param name="snapshot">Every channel the reload reported, already materialized.</param>
    /// <param name="window">
    /// The window opened with <see cref="OpenReadWindow"/> <c>before</c> the snapshot was
    /// requested, and still open. A held channel stamped above its mark is skipped, not removed.
    /// There is deliberately no overload without one: a caller that cannot say when its snapshot
    /// was taken cannot be allowed to end calls with it.
    /// </param>
    /// <param name="removeAbsent">
    /// <see langword="false"/> applies only the non-destructive half, for a snapshot whose wait for the event pump ran
    /// out: what it lists and the table lacks is admitted, and nothing is removed.
    /// </param>
    /// <exception cref="ObjectDisposedException">
    /// <paramref name="window"/> is already closed: the departures it recorded may be gone, so its
    /// snapshot can no longer be told from a stale one.
    /// </exception>
    internal void ReconcileWithSnapshot(
        IReadOnlyCollection<ChannelSnapshotEntry> snapshot, SnapshotReadWindow window, bool removeAbsent = true)
    {
        ObjectDisposedException.ThrowIf(window.IsClosed, window);
        var admittedThrough = window.Mark;

        var present = new HashSet<string>(snapshot.Count, StringComparer.Ordinal);
        foreach (var entry in snapshot)
            present.Add(entry.UniqueId);

        // Removals first, so the difference is computed against the table as it was held rather
        // than against a table already carrying the snapshot's admissions. The name index is
        // protected independently, by the instance-identity check in RemoveByReload: measured
        // 2026-09-25, either mechanism alone keeps a reused name pointing at the right channel, and
        // only removing both turns the two name-index tests red.
        // ConcurrentDictionary.Values hands back a snapshot, so removing inside the loop is safe.
        var removed = 0;
        var newerThanSnapshot = 0;
        foreach (var held in _channelsByUniqueId.Values.Where(channel => removeAbsent && !present.Contains(channel.UniqueId)))
        {
            // The snapshot was requested before this channel was admitted, so it could not have
            // reported it and its silence is not evidence. Removing it here would end a call that
            // is up — the worst outcome this reconciliation can produce, and worse than the ghost
            // sessions it exists to remove.
            if (held.AdmissionMark > admittedThrough)
            {
                newerThanSnapshot++;

                // Kept although its creation event was received before the snapshot was requested: the snapshot may
                // omit it because it had already hung up, with a Hangup this table never saw.
                if (window.ReceivedBeforeRequest(held))
                    window.StaleKept++;
                continue;
            }

            if (RemoveByReload(held))
                removed++;
            _events.Drain();
        }

        // Each entry is checked and admitted in one step, after every earlier entry has been
        // admitted, so an entry the snapshot repeats is admitted once and a channel held by now —
        // admitted live while the snapshot was read — is left as it is.
        var added = 0;
        var departedDuringRead = 0;
        foreach (var entry in snapshot)
        {
            // fromSnapshot: the SDK never saw this channel start. A subscriber that opens a record
            // for it must be able to tell that from a live NewChannel, because the state the
            // snapshot reports is the only history it will ever get. A channel listed but seen to
            // leave after the request was sent is not admitted: Asterisk answered before the
            // departure, and admitting it would bring back a call that ended.
            switch (Admit(entry, window))
            {
                case Admission.Admitted:
                    added++;
                    break;
                case Admission.DepartedDuringRead:
                    departedDuringRead++;
                    break;
                case Admission.AlreadyHeld:
                    break;
            }
            _events.Drain();
        }

        ChannelManagerLog.Reconciled(_logger, snapshot.Count, added, removed, newerThanSnapshot, departedDuringRead);
    }

    /// <summary>
    /// Drop one channel the reload proved gone, announcing it on <see cref="ChannelRemoved"/> with
    /// <see cref="AsteriskChannel.RemovedByReload"/> set and its hangup cause left untouched.
    /// <para>
    /// The removal is a departure like a <c>Hangup</c> and is recorded the same way for every read
    /// still open, so an older snapshot read at the same time, which may still list the channel,
    /// does not admit it again.
    /// </para>
    /// </summary>
    /// <returns><c>true</c> when this call was the one that removed the channel.</returns>
    private bool RemoveByReload(AsteriskChannel channel)
    {
        AsteriskChannel? gone;
        lock (_readWindowGate)
        {
            RecordDepartureLocked(channel.UniqueId);
            if (!_channelsByUniqueId.TryGetValue(channel.UniqueId, out gone))
                return false;
            BeginDepartureLocked(gone);
            _channelsByUniqueId.TryRemove(channel.UniqueId, out _);
        }

        string name;
        lock (gone.SyncRoot)
        {
            name = gone.Name;
            gone.MarkRemovedByReload();
            gone.State = ChannelState.Down;
            if (ChannelRemoved is not null)
                _events.Post(static (m, c, _) => ((ChannelManager)m).AnnounceDeparture((AsteriskChannel)c!), this, gone, null);
            else
                FinishDeparture(gone);
        }

        // Drop the name index only while it still points at this instance, so a reused or renamed
        // name can never evict another channel's entry.
        _channelsByName.TryRemove(new KeyValuePair<string, AsteriskChannel>(name, gone));

        LiveMetrics.ChannelsDestroyed.Add(1);
        ChannelManagerLog.RemovedByReload(_logger, gone.UniqueId, name);
        return true;
    }

    /// <summary>
    /// Empty the table without announcing anything, and forget every recorded departure with it:
    /// the table starts over, and nothing it recorded outlives the reset. A read window still open
    /// stays open with its mark.
    /// </summary>
    public void Clear()
    {
        lock (_readWindowGate)
        {
            // Capture before clearing, then invalidate only after actual removal. Lock-free readers
            // may retain an old object; they must never see it absent while the table still owns it.
            var cleared = _channelsByUniqueId.Values.ToArray();
            _channelsByUniqueId.Clear();
            foreach (var channel in cleared)
            {
                channel.MarkOutsideTable();
                DisarmNoCallerDialNotice(channel);
                RemoveLinkedLocked(channel);
            }
            // Already-posted departures belong to their notifications until their handlers return.
            // Their UID counts must also survive a Clear followed by another incarnation of that UID.
            _channelsByName.Clear();
            _departures.Clear();
        }
    }
}

internal readonly struct LinkedChannelSnapshot
{
    private readonly object? _channels;
    internal LinkedChannelSnapshot(object? channels) => _channels = channels;
    internal int Length => _channels is AsteriskChannel ? 1 : (_channels as AsteriskChannel[])?.Length ?? 0;
    internal AsteriskChannel this[int index] => _channels is AsteriskChannel single
        ? index == 0 ? single : throw new ArgumentOutOfRangeException(nameof(index))
        : ((AsteriskChannel[])_channels!)[index];
}

/// <summary>
/// The span of one channel snapshot's read: opened by <see cref="ChannelManager.OpenReadWindow"/>
/// before the request is sent, handed to <see cref="ChannelManager.ReconcileWithSnapshot"/>, and
/// disposed once the reconciliation has returned or the read has ended without one. A mark exists
/// only inside a window, so no caller can reconcile against a mark it did not take before its
/// request.
/// </summary>
internal sealed class SnapshotReadWindow : IDisposable
{
    private readonly ChannelManager _owner;
    private int _closed;

    internal SnapshotReadWindow(ChannelManager owner, long mark)
    {
        _owner = owner;
        Mark = mark;
    }

    /// <summary>
    /// The admission count when the window was opened. A channel stamped above it was admitted —
    /// or departed — after the snapshot was requested, so the snapshot could not have reported it
    /// as it now is.
    /// </summary>
    internal long Mark { get; }

    /// <summary>Whether the window has been closed.</summary>
    internal bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>
    /// The AMI session and the last buffer ordinal its reader had received when the request's position was sampled,
    /// before the request was sent; (0, 0) when unknown, which proves no channel was received before it.
    /// </summary>
    internal (long Session, long Ordinal) ReceivedThrough { get; set; }

    /// <summary>
    /// The loss mark sampled for this read before its request was sent, which every channel the reconciliation admits
    /// carries; <see langword="null"/> when no sample was taken (a window opened by anything but the server's read, or a
    /// connection that is not the SDK's).
    /// </summary>
    internal ChannelSnapshotOrigin? Origin { get; set; }

    /// <summary>
    /// How many channels the snapshot omitted that the reconciliation kept as admitted after the request, although their
    /// creation event was received before it: the snapshot may omit them because they had already hung up.
    /// </summary>
    internal int StaleKept { get; set; }

    /// <summary>Whether <paramref name="channel"/>'s creation event was received at or before <see cref="ReceivedThrough"/>.</summary>
    internal bool ReceivedBeforeRequest(AsteriskChannel channel)
    {
        var (session, ordinal) = ReceivedThrough;
        return channel.SourceOrdinal > 0 && channel.SourceSession == session && channel.SourceOrdinal <= ordinal;
    }

    /// <summary>
    /// Close the window, dropping the departures recorded for it that no other open window needs.
    /// Safe to call more than once; only the first call closes it.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
            _owner.CloseReadWindow(this);
    }
}

/// <summary>Represents a live Asterisk channel with real-time state.</summary>
public sealed class AsteriskChannel : LiveObjectBase
{
    internal readonly Lock SyncRoot = new();

    // Whether the channel's next dialplan step is noticed, and whether its hang-up has begun: one atomic word, so an arm
    // and the start of the hang-up that race on two threads are ordered by it, with no lock. The arm is set and withdrawn
    // under a call's lock, where no channel's lock may be taken. The hang-up bit is set once and never cleared, and never
    // stands with the arm.
    private const byte StepNoticeArmed = 1;
    private const byte StepNoticeHangupBegun = 2;
    private byte _stepNotice;

    /// <summary>Whether the channel's hang-up has begun (<see cref="BeginHangup"/>); never false again once true.</summary>
    internal bool HangupBegun => (Volatile.Read(ref _stepNotice) & StepNoticeHangupBegun) != 0;

    /// <summary>
    /// Arms the notice of the channel's next dialplan step (<c>ChannelManager.DialplanStepNoticed</c>);
    /// <see langword="false"/>, arming nothing, once its hang-up has begun.
    /// </summary>
    internal bool TryArmStepNotice()
    {
        var seen = Volatile.Read(ref _stepNotice);
        while ((seen & StepNoticeHangupBegun) == 0)
        {
            var before = Interlocked.CompareExchange(ref _stepNotice, StepNoticeArmed, seen);
            if (before == seen)
                return true;
            seen = before;
        }

        return false;
    }

    /// <summary>
    /// Takes the arm off, whoever asks (the step it notices, or a withdrawal), and says whether there was one to take: of
    /// two that race, one. The hang-up's fact stays. A channel not armed costs one read.
    /// </summary>
    internal bool TakeStepNotice() =>
        Volatile.Read(ref _stepNotice) == StepNoticeArmed
        && Interlocked.CompareExchange(ref _stepNotice, 0, StepNoticeArmed) == StepNoticeArmed;

    /// <summary>
    /// Records that the channel's hang-up has begun, for the rest of its life, and takes the arm off; says whether there
    /// was one to take.
    /// </summary>
    internal bool BeginHangup() => Interlocked.Exchange(ref _stepNotice, StepNoticeHangupBegun) == StepNoticeArmed;

    /// <summary>
    /// 1 while the channel's next dial with no caller is noticed (<c>ChannelManager.NoCallerDialBegan</c>); written
    /// with Interlocked. A byte, so it shares the 8-byte slot of the word above with the other small fields and the
    /// channel stays at its size (pinned by a test).
    /// </summary>
    internal byte NextNoCallerDialNoticed;

    public override string Id => UniqueId;
    public string UniqueId { get; init; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ChannelState State { get; set; }

    /// <summary>
    /// The calling number: the admission's, then the last one a <c>NewCallerid</c> reported, verbatim. A session's
    /// participant keeps the identity it was created with.
    /// </summary>
    public string? CallerIdNum { get; set; }

    /// <summary>The calling name; see <see cref="CallerIdNum"/>.</summary>
    public string? CallerIdName { get; set; }
    public string? ConnectedLineNum { get; set; }
    /// <summary>
    /// The dialplan context the channel is in now: the admission's, then the last one a <c>Newexten</c> reported (on a
    /// connection that receives the <c>dialplan</c> class). The location a session opened at stays on the session.
    /// </summary>
    public string? Context { get; set; }

    /// <summary>The extension the channel is at now; see <see cref="Context"/>.</summary>
    public string? Extension { get; set; }

    /// <summary>The priority the channel is at now; see <see cref="Context"/>.</summary>
    public int Priority { get; set; }
    public AsteriskChannel? LinkedChannel { get; set; }
    public HangupCause HangupCause { get; set; }
    public string? LinkedId { get; init; }
    public string? DialedChannel { get; set; }
    public string? DialStatus { get; set; }
    public bool IsOnHold { get; set; }
    public string? HoldMusicClass { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// True when this channel left <see cref="ChannelManager"/>'s table because a completed state
    /// reload proved Asterisk no longer has it, rather than because a <c>Hangup</c> event was
    /// observed.
    /// <para>
    /// When it is true, <c>HangupCause</c> carries no observation. A reload reports no cause, so a
    /// <see cref="ChannelManager.ChannelRemoved"/> subscriber MUST treat the cause as unknown and
    /// MUST NOT read the default <c>HangupCause.NotDefined</c> — cause zero — as an abnormal
    /// ending. Internal on purpose: this change adds no public API, and the consumer-visible
    /// marker belongs to the session the removal ends. The cause stays unset because cause zero is
    /// not neutral downstream: a classifier would read every call lost across a reconnect as an
    /// abnormal hangup.
    /// </para>
    /// </summary>
    internal bool RemovedByReload { get; private set; }

    /// <summary>
    /// Orders this channel's admission against every other one: the value
    /// <see cref="ChannelManager"/>'s admission counter reached when this channel was admitted.
    /// Monotonic and assigned once, so a stamp greater than a mark captured before a reload's
    /// snapshot was requested means the snapshot is older than the channel and says nothing about
    /// it, so a reload never ends a call that arrived after its snapshot was taken.
    /// <para>
    /// A counter and not a timestamp on purpose: <see cref="CreatedAt"/> is
    /// <c>DateTimeOffset.UtcNow</c> at construction and is not injectable, so two admissions
    /// microseconds apart can carry the same instant and the comparison would be intermittent.
    /// Zero means "admitted by something other than <see cref="ChannelManager.OnNewChannel"/>",
    /// which orders before every mark — the direction that keeps a reload able to end a call it
    /// really did prove gone.
    /// </para>
    /// </summary>
    internal long AdmissionMark { get; set; }

    /// <summary>The AMI session that delivered the event this channel was admitted by; 0 for a snapshot's or unknown.</summary>
    internal long SourceSession { get; set; }

    /// <summary>That event's ordinal in its session's buffer; 0 for a snapshot's admission or unknown.</summary>
    internal long SourceOrdinal { get; set; }

    // Cache the old reference-identity table-absence test. A removed instance never re-enters:
    // each admission constructs a new channel. Like a stale table lookup, a delayed flag write
    // can only keep a call until the departure handler (which runs after MarkOutsideTable).
    private bool _outsideTable = true;
    internal bool IsOutsideTable => Volatile.Read(ref _outsideTable);
    internal void MarkInsideTable() => Volatile.Write(ref _outsideTable, false);
    internal void MarkOutsideTable() => Volatile.Write(ref _outsideTable, true);

    // Which session engines' own ChannelRemoved handler has already run for this instance: 0 none, a positive engine
    // mark for the one engine, or -1 when more than one has, listed in MultiEngineMarks. An int, not a reference, so the
    // instance keeps its size: it fills the padding after the other 4-byte and 1-byte fields. It only grows, and it
    // lives exactly as long as the instance: a new admission of the same id is a new instance with no mark.
    private int _removalHandledBy;
    private static readonly ConditionalWeakTable<AsteriskChannel, int[]> MultiEngineMarks = new();
    private static readonly Lock MultiEngineGate = new();

    /// <summary>
    /// Records that the removal handler of the engine marked <paramref name="engine"/> (a positive number unique to that
    /// engine) has run for this instance. Every path through it ends in an interlocked operation, a full fence: a load
    /// the caller makes afterwards is not satisfied before this write is visible to other threads.
    /// </summary>
    internal void MarkRemovalHandled(int engine)
    {
        var seen = Interlocked.CompareExchange(ref _removalHandledBy, engine, 0);
        if (seen == 0 || seen == engine) return;
        // A second engine watches this table. Rare: the list is kept beside the instance, never in it.
        lock (MultiEngineGate)
        {
            var current = Volatile.Read(ref _removalHandledBy);
            int[] engines = current == -1 && MultiEngineMarks.TryGetValue(this, out var listed) ? listed : [current];
            if (Array.IndexOf(engines, engine) < 0) engines = [.. engines, engine];
            MultiEngineMarks.AddOrUpdate(this, engines);
            Interlocked.Exchange(ref _removalHandledBy, -1);
        }
    }

    /// <summary>True when the removal handler of the engine marked <paramref name="engine"/> has already run for this instance.</summary>
    internal bool IsRemovalHandled(int engine)
    {
        var marks = Volatile.Read(ref _removalHandledBy);
        if (marks == engine) return true;
        return marks == -1 && MultiEngineMarks.TryGetValue(this, out var engines) && Array.IndexOf(engines, engine) >= 0;
    }


    /// <summary>
    /// True when this channel entered <see cref="ChannelManager"/>'s table out of a <c>Status</c>
    /// snapshot — a first load or a post-reconnect reload, both of which travel
    /// <c>VerbaraServer.RequestInitialStateAsync</c> and
    /// <see cref="ChannelManager.ReconcileWithSnapshot"/> — rather than from a live
    /// <c>NewChannel</c> event through <see cref="ChannelManager.OnNewChannel"/>.
    /// <para>
    /// It is the counterpart of <see cref="RemovedByReload"/> at the other end of the channel's
    /// life, and it carries the same kind of knowledge: the SDK did <b>not</b> observe this call
    /// start, so <see cref="AdmittedState"/> is the only account of its initial state that will ever arrive and no
    /// <c>NewState</c> announcing it is coming. A subscriber opening a record for the channel reads
    /// this as positive evidence that the history behind that state was never seen, instead of
    /// inferring it from a missing event, so a call the reload reports as live is not described as
    /// newly created.
    /// </para>
    /// <para>
    /// Internal on purpose: this change adds no public API, and the consumer-visible marker belongs
    /// to the session the admission opens.
    /// </para>
    /// </summary>
    internal bool AdmittedFromSnapshot { get; init; }

    /// <summary>
    /// The loss mark sampled when the reconciliation that admitted this channel opened its read window, before
    /// <c>Status</c> was sent; <see langword="null"/> for a live arrival, and for a snapshot admission with no sample (a
    /// connection that is not the SDK's). Independent of <see cref="AdmittedFromSnapshot"/>, which says where the channel
    /// came from whether or not a mark could be read.
    /// </summary>
    internal ChannelSnapshotOrigin? AdmittedFrom { get; init; }

    /// <summary>
    /// The state reported at admission, captured before the channel is visible. Unlike the live
    /// <see cref="State"/>, it cannot be changed by an earlier event subscriber before the session
    /// consumer classifies a channel admitted from a snapshot.
    /// </summary>
    internal ChannelState AdmittedState
    {
        get => (ChannelState)_admittedState;
        init => _admittedState = (uint)value <= byte.MaxValue ? (byte)value : (byte)ChannelState.Unknown;
    }

    // AdmittedState as a byte: its values run from Down = 0 to Unknown = 10, and a byte keeps the channel at its size
    // (pinned by a test); a value a byte cannot hold is read as Unknown, as the server reads an unknown state.
    private readonly byte _admittedState;

    /// <summary>
    /// Marks this channel as removed by a state reload. One-way and idempotent: a removal is
    /// terminal, so the flag is never cleared.
    /// </summary>
    internal void MarkRemovedByReload() => RemovedByReload = true;

    /// <summary>
    /// The dialplan steps Asterisk reported for this channel (<c>Newexten</c>), oldest first, bounded to the last 100.
    /// Each read returns a copy taken under the channel's lock, so it is safe to enumerate on any thread while the
    /// table records new visits. An entry's timestamp is when the SDK received the report. Empty on a connection that
    /// does not receive <c>Newexten</c>.
    /// </summary>
    public IReadOnlyList<ExtensionHistoryEntry> ExtensionHistory
    {
        get
        {
            lock (SyncRoot)
                return _extensionHistory.Count == 0 ? [] : _extensionHistory.ToArray();
        }
    }

    private const int MaxExtensionHistorySize = 100;
    private readonly List<ExtensionHistoryEntry> _extensionHistory = [];

    internal void AddExtensionHistory(ExtensionHistoryEntry entry)
    {
        lock (SyncRoot)
        {
            if (_extensionHistory.Count >= MaxExtensionHistorySize)
                _extensionHistory.RemoveAt(0);
            _extensionHistory.Add(entry);
        }
    }
}

/// <summary>Record of an extension visited by a channel.</summary>
public sealed record ExtensionHistoryEntry(string Context, string Extension, int Priority, DateTimeOffset Timestamp);

/// <summary>
/// One channel as a completed state reload reported it, buffered for
/// <see cref="ChannelManager.ReconcileWithSnapshot"/>. Its members mirror
/// <see cref="ChannelManager.OnNewChannel"/>'s parameters, so admitting a channel out of a snapshot
/// is the same operation a live <c>NewChannel</c> event performs. The one exception is <c>BridgeId</c>, the
/// <c>BridgeID</c> header: the bridge the channel is in, equal to the bridge listing's <c>BridgeUniqueid</c>, or
/// <see langword="null"/> when the header is absent or empty. The bridge reconciliation reads it; the channel table
/// does not.
/// </summary>
internal sealed record ChannelSnapshotEntry(
    string UniqueId,
    string Name,
    ChannelState State,
    string? CallerIdNum = null,
    string? CallerIdName = null,
    string? Context = null,
    string? Extension = null,
    int Priority = 1,
    string? LinkedId = null,
    string? BridgeId = null);
