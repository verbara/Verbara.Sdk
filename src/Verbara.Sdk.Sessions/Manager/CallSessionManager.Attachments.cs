using Verbara.Sdk.Live.Server;

namespace Verbara.Sdk.Sessions.Manager;

public sealed partial class CallSessionManager
{
    /// <summary>
    /// How long a release waits for the handlers of the attachment it closes that are already running. Past it the
    /// release goes on anyway and its one Error entry names the handlers still in flight: a handler blocked in a
    /// subscriber must not hold the detach without bound.
    /// </summary>
    internal static readonly TimeSpan DrainBound = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Guards subscription bookkeeping, attachment generations and latest identity, and releases in progress.
    /// Never held across a wait or a call walk. A subscriber holding a call lock can request Keep and take this
    /// lock, so the attach's deciding walk runs only after this bookkeeping lock has been released.
    /// </summary>
    private readonly Lock _attachLock = new();

    /// <summary>The releases running now, by server id. Read and written only under <c>_attachLock</c>.</summary>
    private readonly Dictionary<string, ReleaseInProgress> _releasesInProgress = new(StringComparer.Ordinal);

    /// <summary>
    /// The attach probe the current call carries, or <see langword="null"/>. An <see cref="AsyncLocal{T}"/>, so it flows
    /// with the caller's execution context: into the forward a decorator makes on the caller's thread, or on a thread it
    /// starts from the call and waits for, and into nothing that already ran before the probe was opened.
    /// </summary>
    private static readonly AsyncLocal<AttachProbe?> s_attachProbe = new();

    /// <summary>
    /// Opens a probe for an attach of <paramref name="server"/> under <paramref name="serverId"/> to this engine, made by
    /// the caller while the probe is open. The single-server hosted service opens one around its own attach to learn
    /// whether that attach reached this engine, directly or through a decorator, or went to another manager. Dispose it
    /// as soon as the attach returns.
    /// </summary>
    internal AttachProbe ProbeAttach(VerbaraServer server, string serverId) => new(this, server, serverId);

    /// <summary>
    /// Whether one attach reached one engine, set by that engine's <see cref="AttachToServer"/> on entry, whatever the
    /// attach's outcome, when the attach is the very one probed: the same engine and server by reference and the same id
    /// by ordinal comparison, made while the probe is open and inside the call that opened it. Another attach on the
    /// engine, from this thread or any other, does not set it; nor does the probed attach made later from a context the
    /// call left behind, because <see cref="Dispose"/> seals the probe. It sees only a forward made within the call: one
    /// made later, without waiting, or from a thread that was already running is not seen.
    /// </summary>
    internal sealed class AttachProbe : IDisposable
    {
        private readonly AttachProbe? _previous;
        private CallSessionManager? _engine;
        private VerbaraServer? _server;
        private string? _serverId;
        private int _sealed;
        private int _reached;

        internal AttachProbe(CallSessionManager engine, VerbaraServer server, string serverId)
        {
            _engine = engine;
            _server = server;
            _serverId = serverId;
            _previous = s_attachProbe.Value;
            s_attachProbe.Value = this;
        }

        /// <summary>Whether the probed attach reached the engine while the probe was open.</summary>
        public bool Reached => Volatile.Read(ref _reached) != 0;

        /// <summary>Marks the probe reached when this attach is the probed one and the probe is still open.</summary>
        internal void Observe(CallSessionManager engine, VerbaraServer server, string serverId)
        {
            if (Volatile.Read(ref _sealed) != 0)
                return;
            if (ReferenceEquals(_engine, engine) && ReferenceEquals(_server, server)
                && string.Equals(_serverId, serverId, StringComparison.Ordinal))
                Volatile.Write(ref _reached, 1);
        }

        /// <summary>
        /// Restores the probe the context carried before this one, seals this one and drops its references, so a context
        /// that captured it holds neither the engine nor the server.
        /// </summary>
        public void Dispose()
        {
            s_attachProbe.Value = _previous;
            Volatile.Write(ref _sealed, 1);
            _engine = null;
            _server = null;
            _serverId = null;
        }
    }

    /// <summary>
    /// The server attached under <paramref name="serverId"/> now, or <see langword="null"/>; read under the attach lock.
    /// The single-server hosted service reads it before its attach to learn whether the host installed the id first.
    /// </summary>
    internal VerbaraServer? AttachedServer(string serverId)
    {
        lock (_attachLock)
            return _serverSubs.TryGetValue(serverId, out var subs) ? subs.Server : null;
    }

    /// <summary>
    /// How deep the current thread is inside the session engine's own work: entered by every handler of an
    /// attachment and by every raise of a notification (<see cref="Publish"/>). Every release and attach requested
    /// while it is above zero is refused before mutation: either can wait for a call lock this thread holds, or for
    /// the release that raised the notification. The refusal includes a same-instance attach with no release running.
    /// One count covers every manager in the process, including another manager's notifications. Keep remains allowed:
    /// it takes no call lock and changes no call's observation or attachment generation.
    /// </summary>
    [ThreadStatic]
    private static int t_notificationDepth;

    /// <summary>Counts the calling thread into the engine's work (see <see cref="t_notificationDepth"/>).</summary>
    private static void EnterEngineWork() => t_notificationDepth++;

    /// <summary>Counts the calling thread back out of the engine's work.</summary>
    private static void LeaveEngineWork() => t_notificationDepth--;

    private static InvalidOperationException ReleaseRefused(string serverId) => new(
        $"Server '{serverId}' cannot be released from inside a notification of the session engine: the release would "
        + "wait for the thread that is delivering it. Handle this exception inside the subscriber, and ask for the "
        + "release from another thread.");

    private static InvalidOperationException AttachRefused(string serverId) => new(
        $"Server '{serverId}' cannot be attached from inside a notification of the session engine: the attach takes "
        + "the locks of the calls the server left. Handle this exception inside the subscriber, and attach the server "
        + "from another thread, and do not wait for it here: that attach takes the locks of the calls the server left, "
        + "and this thread holds one. A detach this subscriber already made stands.");

    /// <summary>
    /// Subscribes <paramref name="subscriptions"/> under <paramref name="serverId"/>, after any release of that id in
    /// progress has finished, so an attach never overlaps a release of its own id: the release neither unsubscribes
    /// the new attachment nor releases its calls. The public entry point refuses every request from inside engine
    /// work before reaching this method. A real installation alone advances the generation; a no-op advances nothing.
    /// </summary>
    private bool Subscribe(string serverId, ServerSubscriptions subscriptions)
    {
        while (true)
        {
            ReleaseInProgress? inProgress;
            lock (_attachLock)
            {
                if (!_releasesInProgress.TryGetValue(serverId, out inProgress))
                {
                    if (_serverSubs.TryGetValue(serverId, out var attached))
                    {
                        if (ReferenceEquals(attached.Server, subscriptions.Server))
                            return false;
                        throw new InvalidOperationException($"Server '{serverId}' is already attached to a different instance; detach it before replacing it.");
                    }
                    var index = IndexOf(serverId);
                    // The generation orders this manager's own attachments of the server, one more at every real attach.
                    // The mark's attachment stamp is drawn apart, from a counter shared by every manager in the process,
                    // so an attach by a later manager over the same connection never repeats an earlier manager's stamp.
                    subscriptions.InitializeGeneration(++index.Generation, NextAttachStamp());
                    // Before the attachment can deliver a step: the reading takes only those of the attachment it is for.
                    RollDialplanStepReadingAtAttach(index, subscriptions);
                    subscriptions.Attach(this, serverId);
                    _serverSubs[serverId] = subscriptions;
                    subscriptions.MarkInstalled();
                    Step(HandlerStep.AttachmentPublicationStarted, serverId, string.Empty);
                    Volatile.Write(ref index.LatestAttachment, subscriptions);
                    return true;
                }
            }

            inProgress.Wait();
        }
    }

    /// <summary>
    /// The first step of a release, under the bookkeeping lock: once no other release of <paramref name="serverId"/>
    /// is in progress, marks this one in progress, unsubscribes the attachment and closes its gate. Returns the
    /// attachment closed (null when the id is not attached), the id's latest attachment read under the same lock hold
    /// (the one closed, one a previous keep left, or null), and the mark, which the caller finishes in a
    /// <c>finally</c>.
    /// </summary>
    private (ServerSubscriptions? Closed, ServerSubscriptions? Latest, ReleaseInProgress Mark) BeginRelease(string serverId)
    {
        var mark = new ReleaseInProgress();
        while (true)
        {
            ReleaseInProgress? earlier;
            lock (_attachLock)
            {
                if (!_releasesInProgress.TryGetValue(serverId, out earlier))
                {
                    _releasesInProgress[serverId] = mark;
                    var latest = _serverIndexes.TryGetValue(serverId, out var index)
                        ? Volatile.Read(ref index.LatestAttachment)
                        : null;
                    if (!_serverSubs.TryRemove(serverId, out var closed))
                        return (null, latest, mark);

                    closed.Detach();
                    closed.Gate.Close();
                    return (closed, latest, mark);
                }
            }

            earlier.Wait();
        }
    }

    /// <summary>
    /// The last step of a release before its mark is cleared: when no call of <paramref name="serverId"/> that has not
    /// ended is still held, lets go of <paramref name="latest"/>, the attachment that was the id's latest when the
    /// release began, so the manager keeps no reference to a server the host has released. A call still held — one the
    /// walk skipped, or one held meanwhile — keeps it, for a later release of the id to let go of. The id's index and
    /// its generation stay, so a later attach still gets a greater generation. Only <paramref name="latest"/> itself is
    /// cleared: while the release is in progress no attach of the id installs another.
    /// </summary>
    private void LetGoOfLatestAttachment(string serverId, ServerSubscriptions? latest)
    {
        if (latest is null || !_serverIndexes.TryGetValue(serverId, out var index))
            return;

        // Outside the bookkeeping lock: it is never held across a walk of the calls.
        foreach (var held in _sessions)
        {
            if (IsHeldLiveCallOf(held.Value, serverId))
                return;
        }

        lock (_attachLock)
            Interlocked.CompareExchange(ref index.LatestAttachment, null, latest);
    }

    /// <summary>Whether <paramref name="call"/> is of <paramref name="serverId"/>, still held and not ended.</summary>
    private bool IsHeldLiveCallOf(CallSession call, string serverId) =>
        string.Equals(call.ServerId, serverId, StringComparison.Ordinal)
        && IsHeld(call) && !HasEnded(call) && !call.EndingDelivered;

    /// <summary>Clears <paramref name="mark"/> and lets every attach or release of the id waiting for it go on.</summary>
    private void EndRelease(string serverId, ReleaseInProgress mark)
    {
        lock (_attachLock)
            _releasesInProgress.Remove(serverId);

        mark.Finish();
    }

    /// <summary>
    /// Wraps a handler of one attachment in its gate: the handler runs only while the attachment is open, and is
    /// counted as in flight, and as inside the engine's work, while it runs.
    /// </summary>
    private static Action<T> Gated<T>(AttachmentGate gate, Action<T> handler) => arg =>
    {
        if (!gate.TryEnter())
            return;

        try
        {
            handler(arg);
        }
        catch (Exception) when (gate.CountHandlerFault())
        {
            // Never entered: the filter counts the fault and declines it, so the exception goes on to Live unchanged.
        }
        finally
        {
            gate.Exit();
        }
    };

    /// <inheritdoc cref="Gated{T}(AttachmentGate, Action{T})"/>
    private static Action<T1, T2> Gated<T1, T2>(AttachmentGate gate, Action<T1, T2> handler) => (arg1, arg2) =>
    {
        if (!gate.TryEnter())
            return;

        try
        {
            handler(arg1, arg2);
        }
        catch (Exception) when (gate.CountHandlerFault())
        {
            // Never entered: the filter counts the fault and declines it, so the exception goes on to Live unchanged.
        }
        finally
        {
            gate.Exit();
        }
    };

    /// <inheritdoc cref="Gated{T}(AttachmentGate, Action{T})"/>
    private static Action<T1, T2, T3> Gated<T1, T2, T3>(AttachmentGate gate, Action<T1, T2, T3> handler) =>
        (arg1, arg2, arg3) =>
        {
            if (!gate.TryEnter())
                return;

            try
            {
                handler(arg1, arg2, arg3);
            }
            catch (Exception) when (gate.CountHandlerFault())
            {
                // Never entered: the filter counts the fault and declines it.
            }
            finally
            {
                gate.Exit();
            }
        };

    /// <summary>
    /// One attachment's gate: whether it is still open to handlers, and how many of its handlers are running. Only a
    /// release closes it; a keep or one-argument detach leaves it open, so a handler already running completes as it
    /// always has.
    /// </summary>
    private sealed class AttachmentGate
    {
        private readonly Signal _drained = new();
        private int _inFlight;
        private int _closed;
        private long _handlerFaults;
        private long _unattributedMarkers;

        /// <summary>
        /// How many of this attachment's handlers threw: each fault lost its event for the session engine while every
        /// other reading stayed unchanged.
        /// </summary>
        public long HandlerFaults => Interlocked.Read(ref _handlerFaults);

        /// <summary>
        /// How many originate dials or attended transfers this attachment received and could place on no call: a marker
        /// that cannot be placed reads like no marker.
        /// </summary>
        public long UnattributedMarkers => Interlocked.Read(ref _unattributedMarkers);

        /// <summary>Counts a handler's fault; returns <see langword="false"/>, so an exception filter declines it.</summary>
        public bool CountHandlerFault()
        {
            Interlocked.Increment(ref _handlerFaults);
            return false;
        }

        /// <summary>Counts a marker this attachment could place on no call.</summary>
        public void CountUnattributedMarker() => Interlocked.Increment(ref _unattributedMarkers);

        /// <summary>
        /// Counts a handler in; false, counting nothing, when the gate is closed. The count is raised before the
        /// closed flag is read, and <see cref="Close"/> sets the flag before it reads the count, both with a full
        /// fence, so a handler is either refused or seen by the drain.
        /// </summary>
        public bool TryEnter()
        {
            Interlocked.Increment(ref _inFlight);
            if (Volatile.Read(ref _closed) != 0)
            {
                Leave();
                return false;
            }

            t_notificationDepth++;
            return true;
        }

        /// <summary>Counts a handler <see cref="TryEnter"/> let in back out.</summary>
        public void Exit()
        {
            t_notificationDepth--;
            Leave();
        }

        /// <summary>Closes the gate to every handler not yet started.</summary>
        public void Close()
        {
            Interlocked.Exchange(ref _closed, 1);
            if (Volatile.Read(ref _inFlight) == 0)
                _drained.Set();
        }

        /// <summary>
        /// Waits, at most <paramref name="bound"/>, until no handler let in before <see cref="Close"/> is still
        /// running; returns how many still are (0 when the wait did not expire).
        /// </summary>
        public int Drain(TimeSpan bound) =>
            _drained.Wait(bound) ? 0 : Math.Max(Volatile.Read(ref _inFlight), 0);

        private void Leave()
        {
            if (Interlocked.Decrement(ref _inFlight) == 0 && Volatile.Read(ref _closed) != 0)
                _drained.Set();
        }
    }

    /// <summary>A release in progress, which an attach or a second release of the same id waits for.</summary>
    private sealed class ReleaseInProgress
    {
        private readonly Signal _done = new();

        /// <summary>
        /// Waits until the release has finished. Bounded by the release's own two limits plus the time its
        /// call-released subscribers take, which no limit of the engine bounds.
        /// </summary>
        public void Wait() => _done.Wait(Timeout.InfiniteTimeSpan);

        public void Finish() => _done.Set();
    }

    /// <summary>
    /// A one-way signal a thread can wait on, with or without a bound. Owns no handle, so it needs no disposal.
    /// </summary>
    private sealed class Signal
    {
        private readonly object _sync = new();
        private bool _set;

        /// <summary>Sets the signal and wakes every waiter; setting it again does nothing.</summary>
        public void Set()
        {
            lock (_sync)
            {
                _set = true;
                Monitor.PulseAll(_sync);
            }
        }

        /// <summary>
        /// Waits until the signal is set, at most <paramref name="bound"/> (<see cref="Timeout.InfiniteTimeSpan"/> for
        /// no bound); returns whether it was set.
        /// </summary>
        public bool Wait(TimeSpan bound)
        {
            var unbounded = bound == Timeout.InfiniteTimeSpan;
            var deadline = unbounded ? 0 : Environment.TickCount64 + (long)bound.TotalMilliseconds;
            lock (_sync)
            {
                while (!_set)
                {
                    if (unbounded)
                    {
                        Monitor.Wait(_sync);
                        continue;
                    }

                    var remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0)
                        return false;

                    Monitor.Wait(_sync, (int)Math.Min(remaining, int.MaxValue));
                }

                return true;
            }
        }
    }
}
