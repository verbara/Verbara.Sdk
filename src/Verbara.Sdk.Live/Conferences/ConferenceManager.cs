using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Live.Diagnostics;

namespace Verbara.Sdk.Live.Conferences;

internal static partial class ConferenceManagerLog
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] User joined: room={RoomNumber} channel={Channel} user_num={UserNum}")]
    public static partial void UserJoined(ILogger logger, string roomNumber, string channel, int userNum);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] User left: room={RoomNumber} channel={Channel} user_num={UserNum}")]
    public static partial void UserLeft(ILogger logger, string roomNumber, string channel, int userNum);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] Event not applied, missing conference or channel: event={EventName} room={RoomNumber} channel={Channel}")]
    public static partial void EventNotApplied(ILogger logger, string eventName, string? roomNumber, string? channel);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] User muted: room={RoomNumber} channel={Channel} muted={Muted} changed={Changed}")]
    public static partial void UserMuted(ILogger logger, string roomNumber, string channel, bool muted, bool changed);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] User talking: room={RoomNumber} channel={Channel} talking={Talking} changed={Changed}")]
    public static partial void UserTalking(ILogger logger, string roomNumber, string channel, bool talking, bool changed);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] Event not applied, participant not held: event={EventName} room={RoomNumber} channel={Channel}")]
    public static partial void ParticipantNotHeld(ILogger logger, string eventName, string roomNumber, string channel);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] Event not applied, no readable talking status: room={RoomNumber} channel={Channel}")]
    public static partial void TalkingStatusUnreadable(ILogger logger, string? roomNumber, string? channel);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] User removed, the completed conference listing no longer reports it: room={RoomNumber} channel={Channel}")]
    public static partial void UserRemovedBySnapshot(ILogger logger, string roomNumber, string channel);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[CONFERENCE] Rooms reconciled: rooms_listed={RoomsListed} admitted={Admitted} removed={Removed} newer_than_snapshot={NewerThanSnapshot} left_during_read={LeftDuringRead} removes_omitted={RemovesOmitted}")]
    public static partial void Reconciled(ILogger logger, int roomsListed, int admitted, int removed, int newerThanSnapshot,
        int leftDuringRead, bool removesOmitted);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] Relief signature: room={RoomNumber} channel={Channel} removed, the room's listing is to be read")]
    public static partial void ReliefSignature(ILogger logger, string roomNumber, string channel);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] Cause 0 Hangup not applied, the participant held under the channel has another unique id: room={RoomNumber} channel={Channel}")]
    public static partial void ReliefSignatureNotMatched(ILogger logger, string roomNumber, string channel);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[CONFERENCE] Relief resolved: room={RoomNumber} reliefs={Reliefs} new_channels={NewChannels} outcome={Outcome}")]
    public static partial void ReliefResolved(ILogger logger, string roomNumber, int reliefs, int newChannels, string outcome);

    // What a notification throws past the per-subscriber guard reaches the outbox's report: never a subscriber's failure.
    [LoggerMessage(Level = LogLevel.Error, Message = "[CONFERENCE] Event notification failed outside its subscribers; nothing was thrown from the call")]
    public static partial void NotificationFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[CONFERENCE] Subscriber failed: event={EventName} room={RoomNumber} channel={Channel}; the other subscribers still receive it")]
    public static partial void SubscriberFailed(ILogger logger, Exception exception, string eventName, string roomNumber, string channel);
}

/// <summary>
/// Tracks ConfBridge conference rooms in real-time (also usable for app_meetme through direct
/// calls). Each room holds one participant per channel, keyed by the channel name Asterisk sends
/// on the participant's join. <see cref="Server.VerbaraServer.Conferences"/> is the server's instance.
/// </summary>
/// <remarks>
/// Manager operations serialize conference lifetime and state changes with listing application. A
/// <see cref="ConferenceRoom"/> and a <see cref="ConferenceUser"/> are read-only to a consumer: only this manager
/// creates and changes them. The class is sealed.
/// </remarks>
public sealed class ConferenceManager
{
    private readonly ConcurrentDictionary<string, ConferenceRoom> _rooms = new();
    private readonly ILogger _logger;

    // Channel name -> the room holding a participant under it, the room of its latest join or admission when two rooms
    // hold the channel (a leave Asterisk sent and Live missed). Read and written only under _windowGate: a plain
    // dictionary reuses a removed entry's slot, so a steady join and leave allocates nothing for it, and a Cause: 0
    // Hangup takes that gate uncontended.
    private readonly Dictionary<string, ConferenceRoom> _participantRooms = new(StringComparer.Ordinal);

    // The admission ordinal, advanced under _windowGate. A listing cannot change a participant admitted after it opened.
    private long _changes;

    // Always acquire this before a room's lock, including live operations and closing a window. Each window owns
    // reports received during its read, including reports for keys that the table does not yet hold.
    private readonly Lock _windowGate = new();
    private readonly HashSet<ConferenceSnapshotWindow> _openWindows = [];

    // Every event this manager raises, posted under the room lock of its transition and raised once _windowGate is
    // released, so a handler may wait for another thread that calls into this manager. An event no handler is
    // subscribed to is not posted; the drains stay unconditional, since an earlier call of this thread that threw
    // between its post and its drain leaves notifications the next drain raises.
    private readonly LiveEventOutbox _events;

    /// <summary>The outbox of this manager's events, exposed for deterministic tests.</summary>
    internal LiveEventOutbox Events => _events;

    private void RaisePending()
    {
        if (!_windowGate.IsHeldByCurrentThread)
            _events.Drain();
    }

    /// <summary>
    /// Delivers one conference event to each of <paramref name="handlers"/> in subscription order, each in its own
    /// guard, as <c>ChannelManager</c> does: a subscriber that throws is counted on <c>live.conferences.subscriber_faults</c>
    /// and logged once at Warning with the event, the room and the participant's channel, and the later subscribers
    /// still receive the event. Nothing a subscriber throws leaves this method, so it reaches neither the outbox nor the
    /// call that made the change, and a reload's reconciliation goes on. A logger that throws while reporting is ignored:
    /// the fault is already counted. <see cref="OutOfMemoryException"/> is not caught. Only what throws on the delivering
    /// thread is caught. The invocation list is walked with a struct enumerator, so a delivery allocates nothing whatever
    /// the number of subscribers.
    /// </summary>
    private void Raise(Action<ConferenceRoom, ConferenceUser>? handlers, string eventName, ConferenceRoom room, ConferenceUser user)
    {
        if (handlers is null)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(room, user);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LiveMetrics.ConferenceSubscriberFaults.Add(1);
                ReportSubscriberFailure(ex, eventName, room.RoomNumber, user.Channel);
            }
        }
    }

    /// <summary>
    /// Delivers <see cref="UserReplaced"/> to each subscriber in its own guard, as <see cref="Raise"/> does for the other
    /// events.
    /// </summary>
    private void RaiseReplaced(ConferenceRoom room, ConferenceUser relieved, ConferenceUser? successor)
    {
        if (UserReplaced is not { } handlers)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(room, relieved, successor);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LiveMetrics.ConferenceSubscriberFaults.Add(1);
                ReportSubscriberFailure(ex, nameof(UserReplaced), room.RoomNumber, relieved.Channel);
            }
        }
    }

    private void ReportSubscriberFailure(Exception failure, string eventName, string roomNumber, string channel)
    {
        try
        {
            ConferenceManagerLog.SubscriberFailed(_logger, failure, eventName, roomNumber, channel);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The log line is the only trace a subscriber's failure leaves besides the counter; when the logger fails
            // too, the fault stays counted and the event goes on to the later subscribers.
        }
    }

    internal int ActiveSnapshotWindowCount
    {
        get
        {
            lock (_windowGate)
                return _openWindows.Count;
        }
    }

    /// <summary>
    /// Raised when a participant joins. Not raised for a participant a reload only read from Asterisk's conference
    /// listing, nor for one a relief listing admitted: a named relief announces its successor by
    /// <see cref="UserReplaced"/> instead, and a join that repeats that successor's channel and unique id raises nothing.
    /// </summary>
    public event Action<ConferenceRoom, ConferenceUser>? UserJoined;

    /// <summary>
    /// Raised once for each participant that leaves: on its leave, for each participant still held when its room ends,
    /// and for each held participant a reload's completed conference listing no longer reports, whether its room is
    /// still listed or not. Also raised once, with <see cref="ConferenceUser.LeaveNotObserved"/> <see langword="true"/>,
    /// for a participant removed by a relief signature (a <c>Hangup</c> with <c>Cause: 0</c>) whose room's listing showed
    /// no new channel twice in a row, did not complete, or was overtaken by the room's end. Not raised for a relief
    /// <see cref="UserReplaced"/> announces.
    /// </summary>
    public event Action<ConferenceRoom, ConferenceUser>? UserLeft;

    /// <summary>
    /// Raised once for a participant relieved by an <c>INVITE</c> with <c>Replaces</c>: Asterisk sends it no leave, only
    /// a <c>Hangup</c> with <c>Cause: 0</c>, at which the participant leaves the table, and its successor sends no join.
    /// The live server then reads that room's listing, and raises this event, with the room, the relieved participant
    /// and its successor, when exactly one relief was pending in the room and the listing showed exactly one channel new
    /// to it. A channel is new when the room does not hold it as the listing is applied: one the room already holds, by a
    /// join or by a reload's admission, never is, so a successor a reconnect's reload admitted first ends the relief as
    /// <see cref="UserLeft"/> instead. A listing during which another relief of the room was signed resolves nothing, and
    /// the room is listed again: reliefs whose signatures overlap one listing resolve together. With two or more reliefs
    /// pending at once and at least one new channel, or one relief and two or more new channels, no pair can be told
    /// (with no new channel, each relief ends as <see cref="UserLeft"/>): it is raised once for each relieved participant
    /// with a <see langword="null"/> successor, and the new channels are admitted with no event. A named pair is an
    /// inference, not a field Asterisk sends. A relief this event announces raises neither <see cref="UserLeft"/> for the relieved participant nor
    /// <see cref="UserJoined"/> for its successor. A consumer that counts from those two alone keeps the right count
    /// through a relief this event names a successor for; through one it announces with none, its count is off by the
    /// new channels admitted less the participants relieved, so a roster reads <see cref="ConferenceRoom.UserCount"/>
    /// or handles this event.
    /// </summary>
    /// <remarks>
    /// The relieved participant reads <see cref="ConferenceUserState.Left"/> and
    /// <see cref="ConferenceUser.LeaveNotObserved"/> <see langword="true"/>; the successor reads
    /// <see cref="ConferenceUserState.Joined"/>, <see cref="ConferenceUser.LeaveNotObserved"/> <see langword="false"/>,
    /// and the unique id, mute and talking values of its listing row. The event is raised one listing round trip after the
    /// relieved participant left the table, or more when the first listing showed no new channel, or another relief of
    /// the room was signed while it was in flight, and the room was listed again.
    /// </remarks>
    public event Action<ConferenceRoom, ConferenceUser, ConferenceUser?>? UserReplaced;

    /// <summary>
    /// Raised once, with the room and the participant, after a ConfBridge mute, unmute or talking
    /// event changes the participant's <see cref="ConferenceUser.Muted"/> or
    /// <see cref="ConferenceUser.Talking"/>. Not raised when the event leaves the value as it was, for
    /// an event naming a participant that is not held, or for a join: <see cref="UserJoined"/>
    /// already carries the state the join set.
    /// </summary>
    public event Action<ConferenceRoom, ConferenceUser>? UserStateChanged;

    /// <summary>Creates a manager with an empty conference table, for a caller that feeds it its own events.</summary>
    /// <param name="logger">Receives the manager's <c>[CONFERENCE]</c> lines.</param>
    public ConferenceManager(ILogger logger)
        : this(logger, LiveEventOutbox.DefaultTurnWait)
    {
    }

    /// <summary>A manager whose notifications wait up to <paramref name="turnWait"/> for the earlier ones, for tests that check the order itself.</summary>
    internal ConferenceManager(ILogger logger, TimeSpan turnWait)
    {
        _logger = logger;
        _events = new LiveEventOutbox(ex => ConferenceManagerLog.NotificationFailed(logger, ex), turnWait);
    }

    /// <summary>A copy of the rooms the table holds when it is read.</summary>
    public IReadOnlyCollection<ConferenceRoom> Rooms => _rooms.Values.ToList().AsReadOnly();

    /// <summary>The room held under <paramref name="roomNumber"/>, or <see langword="null"/> when none is.</summary>
    /// <param name="roomNumber">The conference name.</param>
    public ConferenceRoom? GetRoom(string roomNumber) => _rooms.GetValueOrDefault(roomNumber);

    /// <summary>
    /// Records a participant's join, keyed by <paramref name="channel"/>. The room is created if it
    /// is not held. A join for a channel already held in the room replaces that participant and
    /// raises <see cref="UserJoined"/> again. The participant's <see cref="ConferenceUser.UniqueId"/>
    /// stays <see langword="null"/>; use the overload that takes the join's unique id to set it. A
    /// join without one is taken for the participant it replaces, which keeps its
    /// <see cref="ConferenceUser.State"/> and <see cref="ConferenceUser.LeaveNotObserved"/>.
    /// </summary>
    /// <param name="roomNumber">The conference name. A missing or empty value is not applied.</param>
    /// <param name="userNum">The user number Asterisk sent, stored only; <c>0</c> for ConfBridge, which sends none.</param>
    /// <param name="channel">The participant's channel name, which is its key. A missing or empty value is not applied.</param>
    public void OnUserJoined(string roomNumber, int userNum, string channel) =>
        OnUserJoined(roomNumber, userNum, channel, null);

    /// <summary>
    /// Records a participant's join, keyed by <paramref name="channel"/>, and stores the join's
    /// unique id on <see cref="ConferenceUser.UniqueId"/> as data. The room is created if it is not
    /// held. A join for a channel already held in the room replaces that participant and raises
    /// <see cref="UserJoined"/> again, whatever the unique ids, except for a successor
    /// <see cref="UserReplaced"/> announced: a join with its channel and the same unique id, or none, keeps it and
    /// raises nothing. The ids decide no replacement and no removal here, only what the replaced
    /// instance reads: when both are present and differ, that participant has gone, so it reads
    /// <see cref="ConferenceUserState.Left"/> and <see cref="ConferenceUser.LeaveNotObserved"/>
    /// <see langword="true"/>, with no <see cref="UserLeft"/>; otherwise it is the same participant and
    /// reads as it did.
    /// </summary>
    /// <param name="roomNumber">The conference name. A missing or empty value is not applied.</param>
    /// <param name="userNum">The user number Asterisk sent, stored only; <c>0</c> for ConfBridge, which sends none.</param>
    /// <param name="channel">The participant's channel name, which is its key. A missing or empty value is not applied.</param>
    /// <param name="uniqueId">The join's <c>Uniqueid</c>, stored; it later confirms a relief signature's match.</param>
    public void OnUserJoined(string roomNumber, int userNum, string channel, string? uniqueId) =>
        OnUserJoined(roomNumber, userNum, channel, uniqueId, muted: false);

    /// <summary>
    /// Records a participant's join as the public overload does, and sets
    /// <see cref="ConferenceUser.Muted"/> to <paramref name="muted"/> before the participant is stored
    /// and before <see cref="UserJoined"/> is raised. <see cref="ConferenceUser.Talking"/> starts
    /// <see langword="false"/>, also for a join that replaces a held participant.
    /// </summary>
    /// <param name="roomNumber">The conference name. A missing or empty value is not applied.</param>
    /// <param name="userNum">The user number Asterisk sent, stored only; <c>0</c> for ConfBridge, which sends none.</param>
    /// <param name="channel">The participant's channel name, which is its key. A missing or empty value is not applied.</param>
    /// <param name="uniqueId">The join's <c>Uniqueid</c>, stored, and compared with the held participant's to tell a replacement.</param>
    /// <param name="muted">The muted value the join carried.</param>
    internal void OnUserJoined(string roomNumber, int userNum, string channel, string? uniqueId, bool muted)
    {
        if (string.IsNullOrEmpty(roomNumber) || string.IsNullOrEmpty(channel))
        {
            ConferenceManagerLog.EventNotApplied(_logger, "join", roomNumber, channel);
            return;
        }

        lock (_windowGate)
        {
            var user = new ConferenceUser
            {
                UserNum = userNum,
                Channel = channel,
                UniqueId = uniqueId,
                State = ConferenceUserState.Joined,
                Muted = muted,
                JoinMark = ++_changes,
            };
            // The join starts a new participant lifetime. Older absent-key reports cannot seed it; its JoinMark
            // protects both fields from every window that was already open. A room-end fence stays in those windows.
            foreach (var window in _openWindows)
                window.Participants.Remove((roomNumber, channel));

            var room = _rooms.GetOrAdd(roomNumber, static rn => new ConferenceRoom { RoomNumber = rn });
            lock (room.SyncRoot)
            {
                room.Table.TryGetValue(channel, out var replaced);
                // A successor UserReplaced announced is the participant this join reports: it was announced once.
                if (replaced is { AnnouncedAsSuccessor: true } && !IsAnotherParticipant(replaced, uniqueId))
                {
                    ConferenceManagerLog.EventNotApplied(_logger, "join of an announced successor", roomNumber, channel);
                }
                else
                {
                    if (replaced is not null && IsAnotherParticipant(replaced, uniqueId))
                        MarkGone(replaced);
                    room.Table[channel] = user;
                    IndexChannel(room, user);
                    ConferenceManagerLog.UserJoined(_logger, roomNumber, channel, userNum);
                    if (UserJoined is not null)
                    {
                        _events.Post(static (m, r, u) => ((ConferenceManager)m).Raise(((ConferenceManager)m).UserJoined, nameof(UserJoined), (ConferenceRoom)r!, (ConferenceUser)u!),
                            this, room, user);
                    }
                }
            }
        }
        RaisePending();
    }

    // The queue side's rule for a caller: the same Uniqueid, or a side without one, is the same participant.
    private static bool IsAnotherParticipant(ConferenceUser held, string? uniqueId) =>
        !string.IsNullOrEmpty(held.UniqueId) && !string.IsNullOrEmpty(uniqueId)
        && !string.Equals(held.UniqueId, uniqueId, StringComparison.Ordinal);

    // Under the room lock. For a participant taken out of the table with no event: nothing raises, nothing counts.
    private static void MarkGone(ConferenceUser user)
    {
        user.State = ConferenceUserState.Left;
        user.MarkLeaveNotObserved();
    }

    /// <summary>
    /// Records a participant's leave: removes the participant keyed by <paramref name="channel"/>,
    /// sets its state to <see cref="ConferenceUserState.Left"/> and raises <see cref="UserLeft"/> once.
    /// The room is removed when its last participant leaves, unless a relief is pending in it. A leave for a room or
    /// channel that is not held, including one a relief signature already removed, changes nothing and raises nothing.
    /// </summary>
    /// <param name="roomNumber">The conference name. A missing or empty value is not applied.</param>
    /// <param name="channel">The channel name the leave names, matched against the join's. A missing or empty value is not applied.</param>
    public void OnUserLeft(string roomNumber, string channel)
    {
        if (string.IsNullOrEmpty(roomNumber) || string.IsNullOrEmpty(channel))
        {
            ConferenceManagerLog.EventNotApplied(_logger, "leave", roomNumber, channel);
            return;
        }

        try
        {
            lock (_windowGate)
            {
                RecordLeave(roomNumber, channel);
                if (!_rooms.TryGetValue(roomNumber, out var room))
                    return;

                lock (room.SyncRoot)
                {
                    if (!room.Table.TryRemove(channel, out var user))
                        return;

                    ForgetChannel(room, user);
                    user.State = ConferenceUserState.Left;
                    RemoveIfEmpty(room);
                    ConferenceManagerLog.UserLeft(_logger, roomNumber, user.Channel, user.UserNum);
                    PostUserLeft(room, user);
                }
            }
        }
        finally
        {
            RaisePending();
        }
    }

    /// <summary>
    /// Records a ConfBridge mute (<paramref name="muted"/> <see langword="true"/>) or unmute
    /// (<see langword="false"/>) for the participant keyed by <paramref name="channel"/>, and raises
    /// <see cref="UserStateChanged"/> once when the value changed. A room or participant that is not
    /// held is never created and nothing is raised.
    /// </summary>
    /// <param name="roomNumber">The conference name. A missing or empty value is not applied.</param>
    /// <param name="channel">The channel name the event names. A missing or empty value is not applied.</param>
    /// <param name="muted">The participant's new mute state.</param>
    internal void OnUserMuted(string roomNumber, string channel, bool muted) =>
        ApplyLiveField("mute", roomNumber, channel, muted, isMuted: true);

    /// <summary>
    /// Records a ConfBridge talking status for the participant keyed by <paramref name="channel"/>,
    /// and raises <see cref="UserStateChanged"/> once when the value changed. A room or participant
    /// that is not held is never created and nothing is raised.
    /// </summary>
    /// <param name="roomNumber">The conference name. A missing or empty value is not applied.</param>
    /// <param name="channel">The channel name the event names. A missing or empty value is not applied.</param>
    /// <param name="talking">The participant's new talking state.</param>
    internal void OnUserTalking(string roomNumber, string channel, bool talking) =>
        ApplyLiveField("talking", roomNumber, channel, talking, isMuted: false);

    private void ApplyLiveField(string eventName, string roomNumber, string channel, bool value, bool isMuted)
    {
        if (string.IsNullOrEmpty(roomNumber) || string.IsNullOrEmpty(channel))
        {
            ConferenceManagerLog.EventNotApplied(_logger, eventName, roomNumber, channel);
            return;
        }

        try
        {
            lock (_windowGate)
            {
                // Presence in a window is the mark: even an idempotent or absent-key report is newer than that window.
                foreach (var window in _openWindows)
                    window.RecordField(roomNumber, channel, value, isMuted);

                if (!_rooms.TryGetValue(roomNumber, out var room))
                {
                    ConferenceManagerLog.ParticipantNotHeld(_logger, eventName, roomNumber, channel);
                    return;
                }

                lock (room.SyncRoot)
                {
                    if (!room.Table.TryGetValue(channel, out var user))
                    {
                        ConferenceManagerLog.ParticipantNotHeld(_logger, eventName, roomNumber, channel);
                        return;
                    }

                    ApplyField(room, user, value, isMuted);
                }
            }
        }
        finally
        {
            RaisePending();
        }
    }

    // Caller holds _windowGate and room.SyncRoot. Snapshot writes use this origin-neutral path: they are not live
    // reports against other windows. Posts one notification per field that actually changed, in the order of the
    // changes; the caller raises them once it has released the gate.
    private void ApplyField(ConferenceRoom room, ConferenceUser user, bool value, bool isMuted)
    {
        var changed = (isMuted ? user.Muted : user.Talking) != value;
        if (isMuted)
        {
            user.Muted = value;
            ConferenceManagerLog.UserMuted(_logger, room.RoomNumber, user.Channel, value, changed);
        }
        else
        {
            user.Talking = value;
            ConferenceManagerLog.UserTalking(_logger, room.RoomNumber, user.Channel, value, changed);
        }

        if (changed && UserStateChanged is not null)
        {
            _events.Post(static (m, r, u) => ((ConferenceManager)m).Raise(((ConferenceManager)m).UserStateChanged, nameof(UserStateChanged), (ConferenceRoom)r!, (ConferenceUser)u!),
                this, room, user);
        }
    }

    // Posted under the room lock of the leave. Queued only when a handler is subscribed; the raise reads the handler
    // list again, so one unsubscribed in between is not called.
    private void PostUserLeft(ConferenceRoom room, ConferenceUser user)
    {
        if (UserLeft is not null)
        {
            _events.Post(static (m, r, u) => ((ConferenceManager)m).Raise(((ConferenceManager)m).UserLeft, nameof(UserLeft), (ConferenceRoom)r!, (ConferenceUser)u!),
                this, room, user);
        }
    }

    /// <summary>
    /// Records the end of a conference: removes every participant still held in the room, sets
    /// each one's state to <see cref="ConferenceUserState.Left"/>, raises <see cref="UserLeft"/> once
    /// for each and once for each relieved participant whose relief was still pending, then removes the room. An end for a room that is not held changes nothing. A later
    /// join for the same conference creates the room anew.
    /// </summary>
    /// <param name="roomNumber">The conference name. A missing or empty value is not applied.</param>
    public void OnConferenceEnded(string roomNumber)
    {
        if (string.IsNullOrEmpty(roomNumber))
        {
            ConferenceManagerLog.EventNotApplied(_logger, "end", roomNumber, null);
            return;
        }

        try
        {
            EndConference(roomNumber);
        }
        finally
        {
            RaisePending();
        }
    }

    private void EndConference(string roomNumber)
    {
        lock (_windowGate)
        {
            foreach (var window in _openWindows)
            {
                // Permanent for this window, including keys never held. A later live join cannot reopen old rows.
                window.EndedRooms.Add(roomNumber);
                foreach (var key in window.Participants.Keys.Where(key => key.Room == roomNumber).ToArray())
                    window.Participants.Remove(key);
            }

            if (!_rooms.TryGetValue(roomNumber, out var room))
                return;

            lock (room.SyncRoot)
            {
                var departed = room.Table.Values.ToArray();
                room.Table.Clear();
                foreach (var user in departed)
                {
                    user.State = ConferenceUserState.Left;
                    ForgetChannel(room, user);
                }

                // A relief still pending ends with its room: announced as a leave not observed, its listing admits nothing.
                var relieved = room.PendingReliefs?.Select(static relief => relief.Relieved).ToArray() ?? [];
                room.PendingReliefs = null;
                if (_rooms.TryRemove(new KeyValuePair<string, ConferenceRoom>(roomNumber, room)))
                    room.RemovedFromTable = true;

                // The old lifetime is finished before any handler runs, so a handler's join creates a replacement room.
                foreach (var user in departed)
                {
                    ConferenceManagerLog.UserLeft(_logger, roomNumber, user.Channel, user.UserNum);
                    PostUserLeft(room, user);
                }

                foreach (var user in relieved)
                {
                    ConferenceManagerLog.ReliefResolved(_logger, roomNumber, relieved.Length, 0, "room-ended");
                    PostUserLeft(room, user);
                }
            }
        }
    }

    // Caller holds _windowGate. Remove the empty lifetime before callbacks can recreate the room. A room with a pending
    // relief is held, empty, until its last relief resolves: its successor is admitted into the same instance.
    private void RemoveIfEmpty(ConferenceRoom room)
    {
        lock (room.SyncRoot)
        {
            if (room.Table.IsEmpty && room.PendingReliefs is not { Count: > 0 }
                && _rooms.TryRemove(new KeyValuePair<string, ConferenceRoom>(room.RoomNumber, room)))
            {
                room.RemovedFromTable = true;
            }
        }
    }

    // Caller holds _windowGate and room.SyncRoot: room now holds user under its channel. A channel another room still
    // holds is a leave Live missed; the index then points here, and the user remembers the other room exists.
    private void IndexChannel(ConferenceRoom room, ConferenceUser user)
    {
        if (_participantRooms.TryGetValue(user.Channel, out var prior) && !ReferenceEquals(prior, room)
            && prior.Table.ContainsKey(user.Channel))
        {
            user.ChannelHeldElsewhere = true;
        }

        _participantRooms[user.Channel] = room;
    }

    // Caller holds _windowGate and room.SyncRoot: room no longer holds user. When the index named room, it names the
    // other room that still holds the channel, if the user's join found one, so that room's participant stays reachable.
    private void ForgetChannel(ConferenceRoom room, ConferenceUser user)
    {
        if (!_participantRooms.TryGetValue(user.Channel, out var indexed) || !ReferenceEquals(indexed, room))
            return;

        _participantRooms.Remove(user.Channel);
        if (!user.ChannelHeldElsewhere)
            return;

        foreach (var other in _rooms.Values)
        {
            if (!ReferenceEquals(other, room) && !other.RemovedFromTable && other.Table.ContainsKey(user.Channel))
            {
                _participantRooms[user.Channel] = other;
                return;
            }
        }
    }

    /// <summary>
    /// Opens the window a load reads Asterisk's conference listing in. The caller opens it <c>before</c> it sends the
    /// room listing, keeps it open until <see cref="ReconcileWithSnapshot"/> has returned, and disposes it on every way
    /// out. A participant that joined after it opened is newer than the listing and is not removed by it; one that left
    /// after it opened is not brought back by it.
    /// </summary>
    internal ConferenceSnapshotWindow OpenSnapshotWindow()
    {
        lock (_windowGate)
        {
            var window = new ConferenceSnapshotWindow(this, _changes);
            _openWindows.Add(window);
            return window;
        }
    }

    internal void CloseSnapshotWindow(ConferenceSnapshotWindow window)
    {
        lock (_windowGate)
        {
            if (window.IsClosed)
                return;

            window.MarkClosed();
            _openWindows.Remove(window);
            window.Participants.Clear();
            window.EndedRooms.Clear();
        }
    }

    /// <summary>
    /// Reconciles the conference table against a completed room listing read in <paramref name="window"/>, and the
    /// participant listings that completed for the rooms it reported.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>A listed participant the room does not hold is admitted silently (no
    /// <see cref="UserJoined"/>), keyed by its channel, with its unique id and the muted and talking values its row
    /// carries (an unreadable value reads <see langword="false"/>); its room is created if it is not held.</description></item>
    /// <item><description>A listed participant already held keeps its entry; a readable muted or talking value refreshes
    /// only if no live report of that field was handled during the window, raising <see cref="UserStateChanged"/> when
    /// it changed. A new participant silently merges newer field reports received while it was absent.</description></item>
    /// <item><description>When <paramref name="removeOmitted"/> is set, a held participant is removed, and
    /// <see cref="UserLeft"/> raised for it once, when its room is not listed, or when its room's participant listing
    /// completed without it. A room left with no participant is removed. A listed room whose participant listing did
    /// not complete keeps every participant.</description></item>
    /// <item><description>A participant that joined after the window's request is not removed, and one that left
    /// after it is not brought back.</description></item>
    /// </list>
    /// The participants are only ever made from the participant listing's rows, never from a bridge's channels.
    /// </remarks>
    /// <param name="window">The window opened before the room listing was sent, still open.</param>
    /// <param name="listedRooms">The rooms the completed room listing reported; empty for <c>No active conferences.</c>.</param>
    /// <param name="participants">
    /// The rows of each room whose participant listing completed, by room. A listed room absent from it is left alone.
    /// </param>
    /// <param name="removeOmitted">
    /// Whether the listing is evidence of absence: <see langword="false"/> applies only the admissions, for an answer
    /// whose completion cannot be told.
    /// </param>
    /// <exception cref="ObjectDisposedException"><paramref name="window"/> is already closed.</exception>
    internal void ReconcileWithSnapshot(ConferenceSnapshotWindow window, IReadOnlyCollection<string> listedRooms,
        IReadOnlyDictionary<string, IReadOnlyList<ConferenceSnapshotParticipant>> participants, bool removeOmitted)
    {
        ArgumentNullException.ThrowIfNull(window);
        try
        {
            ReconcileUnderGate(window, listedRooms, participants, removeOmitted);
        }
        finally
        {
            RaisePending();
        }
    }

    // The whole reconciliation is one critical section under _windowGate; its UserLeft and UserStateChanged
    // notifications are raised after it, in the order of its changes.
    private void ReconcileUnderGate(ConferenceSnapshotWindow window, IReadOnlyCollection<string> listedRooms,
        IReadOnlyDictionary<string, IReadOnlyList<ConferenceSnapshotParticipant>> participants, bool removeOmitted)
    {
        lock (_windowGate)
        {
            ObjectDisposedException.ThrowIf(window.IsClosed, window);
            var rooms = new HashSet<string>(listedRooms, StringComparer.Ordinal);
            var removed = 0;
            var newer = 0;
            if (removeOmitted)
            {
                foreach (var room in _rooms.Values)
                {
                    IReadOnlyList<ConferenceSnapshotParticipant>? rows = null;
                    if (rooms.Contains(room.RoomNumber) && !participants.TryGetValue(room.RoomNumber, out rows))
                        continue;

                    var keep = rows is null
                        ? null
                        : new HashSet<string>(rows.Select(static r => r.Channel), StringComparer.Ordinal);
                    lock (room.SyncRoot)
                    {
                        foreach (var held in room.Table.Values.Where(user => keep?.Contains(user.Channel) != true).ToArray())
                        {
                            if (window.IsClosed)
                                return;
                            if (!IsCurrentParticipant(room, held))
                                continue;
                            if (held.JoinMark > window.Mark)
                            {
                                newer++;
                                continue;
                            }

                            RecordLeave(room.RoomNumber, held.Channel);
                            room.Table.TryRemove(new KeyValuePair<string, ConferenceUser>(held.Channel, held));
                            ForgetChannel(room, held);
                            held.State = ConferenceUserState.Left;
                            held.MarkLeaveNotObserved();
                            RemoveIfEmpty(room);
                            ConferenceManagerLog.UserRemovedBySnapshot(_logger, room.RoomNumber, held.Channel);
                            removed++;
                            PostUserLeft(room, held);
                        }
                    }
                }
            }

            var admitted = 0;
            var leftDuringRead = 0;
            foreach (var (roomNumber, rows) in participants)
            {
                if (!rooms.Contains(roomNumber))
                    continue;

                foreach (var row in rows.Where(static row => !string.IsNullOrEmpty(row.Channel)))
                {
                    if (window.IsClosed)
                        return;
                    if (window.EndedRooms.Contains(roomNumber)
                        || window.Participants.TryGetValue((roomNumber, row.Channel), out var state) && state.Left)
                    {
                        leftDuringRead++;
                        continue;
                    }

                    window.Participants.TryGetValue((roomNumber, row.Channel), out state);
                    var room = _rooms.GetOrAdd(roomNumber, static rn => new ConferenceRoom { RoomNumber = rn });
                    lock (room.SyncRoot)
                    {
                        if (!room.Table.TryGetValue(row.Channel, out var held))
                        {
                            var user = new ConferenceUser
                            {
                                UserNum = 0,
                                Channel = row.Channel,
                                UniqueId = row.UniqueId,
                                State = ConferenceUserState.Joined,
                                Muted = state?.Muted ?? row.Muted ?? false,
                                Talking = state?.Talking ?? row.Talking ?? false,
                                JoinMark = ++_changes,
                            };
                            room.Table[row.Channel] = user;
                            IndexChannel(room, user);
                            admitted++;
                            continue;
                        }

                        if (row.Muted is { } muted && CanRefreshField(window, room, held, isMuted: true))
                            ApplyField(room, held, muted, isMuted: true);
                        // No handler runs inside the reconciliation; the recheck keeps each field's write conditional on
                        // identity, lifetime and its own live mark under the same locks.
                        if (row.Talking is { } talking && CanRefreshField(window, room, held, isMuted: false))
                            ApplyField(room, held, talking, isMuted: false);
                    }
                }
            }

            ConferenceManagerLog.Reconciled(_logger, rooms.Count, admitted, removed, newer, leftDuringRead, removeOmitted);
        }
    }

    private bool CanRefreshField(ConferenceSnapshotWindow window, ConferenceRoom room, ConferenceUser user, bool isMuted) =>
        !window.IsClosed && !window.EndedRooms.Contains(room.RoomNumber)
        && IsCurrentParticipant(room, user) && user.JoinMark <= window.Mark
        && (!window.Participants.TryGetValue((room.RoomNumber, user.Channel), out var state)
            || !state.Left && (isMuted ? state.Muted : state.Talking) is null);

    private bool IsCurrentParticipant(ConferenceRoom room, ConferenceUser user) =>
        !room.RemovedFromTable && ReferenceEquals(_rooms.GetValueOrDefault(room.RoomNumber), room)
        && ReferenceEquals(room.Table.GetValueOrDefault(user.Channel), user);

    // Caller holds _windowGate. A leave also invalidates an absent key's rows and resets its old-life field reports.
    private void RecordLeave(string roomNumber, string channel)
    {
        foreach (var window in _openWindows)
            window.Participants[(roomNumber, channel)] = new ConferenceWindowParticipant { Left = true };
    }

    /// <summary>
    /// Applies a relief signature: a <c>Hangup</c> whose <c>Cause</c> is present and reads <c>0</c>, which Asterisk sends
    /// for a participant relieved by an <c>INVITE</c> with <c>Replaces</c> and for no other measured way of leaving a
    /// room. The participant held under <paramref name="channel"/> is removed from its room when its unique id equals
    /// <paramref name="uniqueId"/>, or when it was held without one: it reads <see cref="ConferenceUserState.Left"/> and
    /// <see cref="ConferenceUser.LeaveNotObserved"/> <see langword="true"/>, its leave is recorded in every open window,
    /// and a relief is left pending in its room until that room's listing resolves it. Nothing is raised here.
    /// </summary>
    /// <param name="channel">The <c>Hangup</c>'s <c>Channel</c>.</param>
    /// <param name="uniqueId">The <c>Hangup</c>'s <c>Uniqueid</c>.</param>
    /// <returns>The room whose listing resolves the relief, or <see langword="null"/> when no held participant matched.</returns>
    internal string? OnReliefSignature(string? channel, string? uniqueId)
    {
        // A Cause: 0 Hangup of a channel no room holds (most of them: Local legs and far sides) is one lookup under the
        // uncontended gate.
        if (string.IsNullOrEmpty(channel))
            return null;

        try
        {
            lock (_windowGate)
            {
                if (!_participantRooms.TryGetValue(channel, out var room))
                    return null;

                lock (room.SyncRoot)
                {
                    if (!room.Table.TryGetValue(channel, out var user))
                        return null;
                    if (!string.IsNullOrEmpty(user.UniqueId) && !string.Equals(user.UniqueId, uniqueId, StringComparison.Ordinal))
                    {
                        ConferenceManagerLog.ReliefSignatureNotMatched(_logger, room.RoomNumber, channel);
                        return null;
                    }

                    room.Table.TryRemove(new KeyValuePair<string, ConferenceUser>(channel, user));
                    ForgetChannel(room, user);
                    user.State = ConferenceUserState.Left;
                    user.MarkLeaveNotObserved();
                    RecordLeave(room.RoomNumber, channel);
                    (room.PendingReliefs ??= []).Add(new ConferenceRelief(user, ++_changes));
                    ConferenceManagerLog.ReliefSignature(_logger, room.RoomNumber, channel);
                    return room.RoomNumber;
                }
            }
        }
        finally
        {
            RaisePending();
        }
    }

    /// <summary>
    /// Opens the window a relief listing of <paramref name="roomNumber"/> is read in, before its <c>ConfbridgeList</c> is
    /// sent: a relief signed after it opens makes that listing resolve nothing, and none of its rows brings back a
    /// participant a signature removed.
    /// </summary>
    internal ConferenceSnapshotWindow OpenReliefWindow(string roomNumber)
    {
        lock (_windowGate)
        {
            var window = new ConferenceSnapshotWindow(this, _changes);
            _openWindows.Add(window);
            if (_rooms.TryGetValue(roomNumber, out var room) && room.PendingReliefs is { } reliefs)
            {
                foreach (var relief in reliefs)
                    window.Participants[(roomNumber, relief.Relieved.Channel)] = new ConferenceWindowParticipant { Left = true };
            }

            return window;
        }
    }

    /// <summary>
    /// Applies a completed relief listing of <paramref name="roomNumber"/>, read in <paramref name="window"/>. With no
    /// relief pending in the room it admits nothing. When another relief of the room was signed after the window opened,
    /// the listing cannot tell whose successor a row is: it admits nothing and raises nothing, and the room is listed
    /// again. Otherwise its rows are admitted with no <see cref="UserJoined"/>, nobody is removed, and every relief
    /// pending in the room resolves to exactly one notification (see <see cref="UserReplaced"/>): a successor is named
    /// only for one relief and one new channel. A row is a new channel when the room does not hold its channel as the
    /// rows are applied; a channel the room already holds, by a join or by a reload's admission, is never new. A row of a
    /// channel that left, or of a room that ended, during the read is skipped.
    /// </summary>
    /// <param name="window">The relief window opened before the listing was sent, still open.</param>
    /// <param name="roomNumber">The listed conference.</param>
    /// <param name="rows">The listing's rows for that conference.</param>
    /// <param name="lastListing">
    /// <see langword="false"/> for a first listing that may be asked again: when it shows no new channel, its reliefs
    /// stay pending, nothing is raised, and the caller lists the room once more, in a new window.
    /// </param>
    /// <returns>Whether the reliefs resolved, or why the room is to be listed again.</returns>
    internal ReliefOutcome ResolveReliefs(ConferenceSnapshotWindow window, string roomNumber,
        IReadOnlyList<ConferenceSnapshotParticipant> rows, bool lastListing = true)
    {
        ArgumentNullException.ThrowIfNull(window);
        try
        {
            lock (_windowGate)
            {
                ObjectDisposedException.ThrowIf(window.IsClosed, window);
                if (!_rooms.TryGetValue(roomNumber, out var room) || room.PendingReliefs is not { Count: > 0 } pending)
                    return ReliefOutcome.Resolved;

                // A relief signed while this listing was in flight: its successor may or may not be among the rows, so no
                // row can be given to any relief. Only a listing asked after every pending signature resolves them.
                foreach (var relief in pending)
                {
                    if (relief.Mark > window.Mark)
                    {
                        ConferenceManagerLog.ReliefResolved(_logger, roomNumber, pending.Count, 0, "signed-during-listing");
                        return ReliefOutcome.SignedDuringListing;
                    }
                }

                var fresh = AdmitReliefRows(window, room, rows);

                // A listing that shows no new channel may have been read before Asterisk listed the successor: the
                // reliefs wait for one more listing, which nothing in this one changed (it admitted nobody).
                if (fresh.Count == 0 && !lastListing)
                {
                    ConferenceManagerLog.ReliefResolved(_logger, roomNumber, pending.Count, 0, "listed-again");
                    return ReliefOutcome.NoNewChannel;
                }

                lock (room.SyncRoot)
                {
                    var reliefs = pending.ToArray();
                    pending.Clear();

                    string outcome;
                    if (reliefs.Length == 1 && fresh.Count == 1)
                    {
                        outcome = "replaced";
                        fresh[0].AnnouncedAsSuccessor = true;
                        PostUserReplaced(room, reliefs[0].Relieved, fresh[0]);
                    }
                    else if (fresh.Count == 0)
                    {
                        outcome = "left";
                        foreach (var relief in reliefs)
                            PostUserLeft(room, relief.Relieved);
                    }
                    else
                    {
                        outcome = "replaced-unpaired";
                        foreach (var relief in reliefs)
                            PostUserReplaced(room, relief.Relieved, null);
                    }

                    ConferenceManagerLog.ReliefResolved(_logger, roomNumber, reliefs.Length, fresh.Count, outcome);
                    RemoveIfEmpty(room);
                    return ReliefOutcome.Resolved;
                }
            }
        }
        finally
        {
            RaisePending();
        }
    }

    // Caller holds _windowGate; room holds a pending relief. Admits the rows a relief listing reports and returns them:
    // each is a channel the room did not hold as it was applied. A held channel is never new, whoever admitted it.
    private List<ConferenceUser> AdmitReliefRows(ConferenceSnapshotWindow window, ConferenceRoom room,
        IReadOnlyList<ConferenceSnapshotParticipant> rows)
    {
        var fresh = new List<ConferenceUser>();
        lock (room.SyncRoot)
        {
            foreach (var row in rows)
            {
                if (string.IsNullOrEmpty(row.Channel) || window.EndedRooms.Contains(room.RoomNumber)
                    || window.Participants.TryGetValue((room.RoomNumber, row.Channel), out var state) && state.Left
                    || room.Table.ContainsKey(row.Channel))
                {
                    continue;
                }

                var user = new ConferenceUser
                {
                    UserNum = 0,
                    Channel = row.Channel,
                    UniqueId = row.UniqueId,
                    State = ConferenceUserState.Joined,
                    Muted = state?.Muted ?? row.Muted ?? false,
                    Talking = state?.Talking ?? row.Talking ?? false,
                    JoinMark = ++_changes,
                };
                room.Table[row.Channel] = user;
                IndexChannel(room, user);
                fresh.Add(user);
            }
        }

        return fresh;
    }

    /// <summary>
    /// Resolves, as leaves not observed, every relief pending in <paramref name="roomNumber"/>, whenever it was signed:
    /// its relief listing did not complete (refused, failed, cancelled, cut short by its session's end), or was never
    /// sent because the connection cannot carry it. The successor enters at the next reload.
    /// </summary>
    internal void FailReliefs(string roomNumber)
    {
        try
        {
            lock (_windowGate)
            {
                if (!_rooms.TryGetValue(roomNumber, out var room) || room.PendingReliefs is not { Count: > 0 } pending)
                    return;

                lock (room.SyncRoot)
                {
                    var failed = pending.ToArray();
                    pending.Clear();
                    foreach (var relief in failed)
                        PostUserLeft(room, relief.Relieved);

                    ConferenceManagerLog.ReliefResolved(_logger, roomNumber, failed.Length, 0, "listing-not-completed");
                    RemoveIfEmpty(room);
                }
            }
        }
        finally
        {
            RaisePending();
        }
    }

    // Posted under the room lock of the resolution, raised once the gate is released.
    private void PostUserReplaced(ConferenceRoom room, ConferenceUser relieved, ConferenceUser? successor)
    {
        if (UserReplaced is not null)
        {
            _events.Post(static (m, r, a, b) => ((ConferenceManager)m).RaiseReplaced((ConferenceRoom)r!, (ConferenceUser)a!, (ConferenceUser?)b),
                this, room, relieved, successor);
        }
    }

    /// <summary>
    /// How many reliefs are pending in <paramref name="roomNumber"/>: the relief listing of a room ends only when none is.
    /// </summary>
    internal int PendingReliefCount(string roomNumber)
    {
        lock (_windowGate)
            return _rooms.TryGetValue(roomNumber, out var room) ? room.PendingReliefs?.Count ?? 0 : 0;
    }

    /// <summary>
    /// Whether the channel index names exactly the channels the table holds, each under a room that holds it. For tests.
    /// </summary>
    internal bool IndexMatchesTable()
    {
        lock (_windowGate)
        {
            var held = _rooms.Values.SelectMany(static room => room.Table.Keys).ToHashSet(StringComparer.Ordinal);
            return held.Count == _participantRooms.Count
                && _participantRooms.All(entry => held.Contains(entry.Key) && !entry.Value.RemovedFromTable
                    && entry.Value.Table.ContainsKey(entry.Key));
        }
    }

    /// <summary>
    /// Empties the conference table without raising anything, and drops every pending relief unannounced. Each
    /// participant the table held reads
    /// <see cref="ConferenceUserState.Left"/> and <see cref="ConferenceUser.LeaveNotObserved"/> <see langword="true"/>, with no
    /// <see cref="UserLeft"/>. A reload no longer calls it: it reconciles the table against Asterisk's conference listing
    /// instead.
    /// </summary>
    public void Clear()
    {
        lock (_windowGate)
        {
            foreach (var room in _rooms.Values)
            {
                lock (room.SyncRoot)
                {
                    room.RemovedFromTable = true;
                    room.PendingReliefs = null;
                    foreach (var user in room.Table.Values)
                        MarkGone(user);
                }
            }
            _rooms.Clear();
            _participantRooms.Clear();
            foreach (var window in _openWindows)
                window.Participants.Clear();
        }
    }
}

/// <summary>A participant as Asterisk's participant listing (<c>ConfbridgeList</c>) reports it.</summary>
/// <param name="Channel">The participant's channel name, its key.</param>
/// <param name="UniqueId">The row's <c>Uniqueid</c>.</param>
/// <param name="Muted">The row's <c>Muted</c>, or <see langword="null"/> when unreadable.</param>
/// <param name="Talking">The row's <c>Talking</c>, or <see langword="null"/> when unreadable.</param>
internal sealed record ConferenceSnapshotParticipant(string Channel, string? UniqueId, bool? Muted, bool? Talking);

/// <summary>
/// The span of one load's conference listing: opened by <see cref="ConferenceManager.OpenSnapshotWindow"/> before the room
/// listing is sent, handed to <see cref="ConferenceManager.ReconcileWithSnapshot"/>, and disposed once that has returned or
/// the read ended without it.
/// </summary>
internal sealed class ConferenceSnapshotWindow : IDisposable
{
    private readonly ConferenceManager _owner;
    private int _closed;

    internal ConferenceSnapshotWindow(ConferenceManager owner, long mark)
    {
        _owner = owner;
        Mark = mark;
    }

    /// <summary>The manager's change ordinal when the window opened, before the room listing was sent.</summary>
    internal long Mark { get; }

    internal bool IsClosed => Volatile.Read(ref _closed) != 0;

    // Accessed only under the owner's window gate; closed windows release both collections.
    internal Dictionary<(string Room, string Channel), ConferenceWindowParticipant> Participants { get; } = [];
    internal HashSet<string> EndedRooms { get; } = new(StringComparer.Ordinal);

    // Caller holds the owner's window gate. Reuse the retained lifetime, including any leave tombstone.
    internal void RecordField(string roomNumber, string channel, bool value, bool isMuted)
    {
        var key = (roomNumber, channel);
        if (!Participants.TryGetValue(key, out var state))
        {
            state = new ConferenceWindowParticipant();
            Participants.Add(key, state);
        }

        if (isMuted)
            state.Muted = value;
        else
            state.Talking = value;
    }

    internal void MarkClosed() => Volatile.Write(ref _closed, 1);

    public void Dispose() => _owner.CloseSnapshotWindow(this);
}

internal sealed class ConferenceWindowParticipant
{
    internal bool Left { get; init; }
    internal bool? Muted { get; set; }
    internal bool? Talking { get; set; }
}
