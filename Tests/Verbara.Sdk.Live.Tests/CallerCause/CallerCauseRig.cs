using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Internal;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The session engine over a real <see cref="Ami.Connection.AmiConnection"/>: a <see cref="BootingAsterisk"/> peer
/// writes the frames on the AMI session, the connection parses and dispatches them, the server applies them and raises
/// its notifications, and a <see cref="CallSessionManager"/> attached to the server decides each call. Every frame is
/// written to the wire, so the event loss mark, the observers and the handlers all see what a host sees.
/// </summary>
/// <remarks>
/// Every write is fenced: <see cref="FenceAsync"/> sends a user event after it and waits until the connection has
/// dispatched it, so the frames before it have been applied. Nothing waits on the wall clock but <see cref="Bound"/>.
/// </remarks>
internal sealed class CallerCauseRig : IAsyncDisposable
{
    public const string ServerId = "a4";
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly ConcurrentQueue<SessionDomainEvent> _events = new();
    private readonly IDisposable _subscription;
    private int _fences;

    private CallerCauseRig(Run run, BootingAsterisk peer, VerbaraServer server, Verbara.Sdk.Sessions.Extensions.SessionStoreBase? store,
        Microsoft.Extensions.Logging.ILogger<CallSessionManager>? managerLog = null)
    {
        Run = run;
        Peer = peer;
        Server = server;
        Manager = new CallSessionManager(Options.Create(new SessionOptions()), managerLog ?? NullLogger<CallSessionManager>.Instance,
            store ?? new InMemorySessionStore(), TimeProvider.System);
        _subscription = Manager.Events.Subscribe(new Observer(e =>
        {
            _events.Enqueue(e);
            _delivered.Enqueue((e, Manager.GetById(e.SessionId)?.State));
        }));
    }

    public Run Run { get; }

    /// <summary>The peer that serves the current AMI session: a test moves it to the reconnect's peer.</summary>
    public BootingAsterisk Peer { get; set; }

    /// <summary>The server the manager attaches to: the run's own, or one built over a wrapper of its connection.</summary>
    public VerbaraServer Server { get; }

    public CallSessionManager Manager { get; }

    public IReadOnlyCollection<SessionDomainEvent> Events => _events;

    /// <summary>Every notification with the state its call read when it was delivered, in delivery order.</summary>
    public IReadOnlyCollection<(SessionDomainEvent Event, CallSessionState? State)> Delivered => _delivered;

    private readonly ConcurrentQueue<(SessionDomainEvent Event, CallSessionState? State)> _delivered = new();

    /// <summary>
    /// Connects, starts the server and attaches the manager (unless <paramref name="attach"/> is false). With
    /// <paramref name="wrapped"/>, the manager's server runs over a plain wrapper of the connection (a host that wraps
    /// its connection), which forwards every event but hides the connection's own readings.
    /// </summary>
    /// <param name="attach">Whether the manager attaches once the server has started.</param>
    /// <param name="wrapped">Whether the manager's server runs over a plain wrapper of the connection.</param>
    /// <param name="second">The peer of the reconnect's socket, which turns automatic reconnection on.</param>
    /// <param name="first">The peer of the first socket; <see langword="null"/>, the default, is a booted one.</param>
    /// <param name="eventPumpCapacity">The connection's event buffer; 0, the default, keeps the SDK's.</param>
    /// <param name="store">The manager's session store; <see langword="null"/>, the default, is an in-memory one.</param>
    /// <param name="managerLog">The manager's logger; <see langword="null"/>, the default, logs nothing.</param>
    public static async Task<CallerCauseRig> StartAsync(bool attach = true, bool wrapped = false,
        BootingAsterisk? second = null, BootingAsterisk? first = null, int eventPumpCapacity = 0,
        Verbara.Sdk.Sessions.Extensions.SessionStoreBase? store = null,
        Microsoft.Extensions.Logging.ILogger<CallSessionManager>? managerLog = null)
    {
        var peer = first ?? new BootingAsterisk { BootedAtLogin = true };
        var run = await Run.ConnectAsync(peer, second, autoReconnect: second is not null,
            eventPumpCapacity: eventPumpCapacity);
        try
        {
            await run.StartServerAsync();
        }
        catch
        {
            await run.DisposeAsync();
            throw;
        }

        VerbaraServer? own = null;
        try
        {
            var server = run.Server;
            if (wrapped)
            {
                own = new VerbaraServer(new PlainAmiConnectionWrapper(run.Connection),
                    NullLogger<VerbaraServer>.Instance);
                await own.StartAsync().WaitAsync(Bound);
                server = own;
            }

            var rig = new CallerCauseRig(run, peer, server, store, managerLog) { _ownServer = own };
            if (attach)
                rig.Attach();
            await rig.FenceAsync();
            return rig;
        }
        catch
        {
            if (own is not null) await own.DisposeAsync();
            await run.DisposeAsync();
            throw;
        }
    }

    private VerbaraServer? _ownServer;

    public void Attach() => Manager.AttachToServer(Server, ServerId);

    public void Detach() => Manager.DetachFromServer(ServerId);

    /// <summary>Writes one frame as it is and waits until the connection has dispatched it.</summary>
    public async Task WriteAsync(string frame)
    {
        if (!await Peer.WriteRawAsync(frame))
            throw new InvalidOperationException("The session ended during the write.");
        await FenceAsync();
    }

    /// <summary>Asterisk reports one event; returns once the connection has dispatched it.</summary>
    public async Task SendAsync(string eventType, params (string Name, string Value)[] fields)
    {
        if (!await Peer.SendEventAsync(eventType, fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value))))
            throw new InvalidOperationException("The session ended during the write.");
        await FenceAsync();
    }

    /// <summary>
    /// Writes the live frames of <paramref name="step"/>, in capture order, each as <paramref name="rewrite"/> returns it
    /// (the frame's own text when it returns it unchanged, nothing when it returns <see langword="null"/>). The tap's own
    /// responses and the answers to its actions are not written.
    /// </summary>
    public async Task ReplayAsync(IReadOnlyList<CapturedFrame> frames, string step,
        Func<CapturedFrame, string?>? rewrite = null)
    {
        var texts = ConferenceReliefCapture.Of(frames, step)
            .Where(f => !f.IsResponse && f.ActionId is null)
            .Select(f => rewrite is null ? f.Text : rewrite(f))
            .OfType<string>();
        foreach (var text in texts)
        {
            if (!await Peer.WriteRawAsync(text))
                throw new InvalidOperationException("The session ended during the replay.");
        }

        await FenceAsync();
    }

    /// <summary>
    /// Writes every live frame of <paramref name="frames"/>, a whole recorded AMI session, in capture order: the tap's own
    /// responses and the answers to its actions (an <c>OriginateResponse</c> of the driving connection included) are not
    /// written.
    /// </summary>
    public async Task ReplayAllAsync(IReadOnlyList<CapturedFrame> frames)
    {
        foreach (var f in frames.Where(f => !f.IsResponse && f.ActionId is null))
        {
            if (!await Peer.WriteRawAsync(f.Text))
                throw new InvalidOperationException("The session ended during the replay.");
        }

        await FenceAsync();
    }

    /// <summary>
    /// Sends a user event after the frames written so far and waits until the connection has dispatched it. A rig with a
    /// small event buffer can refuse the fence itself while a burst it did not write (a server's start-up listings) is
    /// still being dispatched, so a fence not seen within <see cref="FenceResend"/> is sent again under a new attempt
    /// number; the buffer is first in, first out, so whichever attempt arrives first, every frame written before it has
    /// been dispatched.
    /// </summary>
    public async Task FenceAsync()
    {
        var fence = "a4-fence-" + Interlocked.Increment(ref _fences) + ".";
        var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = Run.Connection.Subscribe(new TailObserver(fence, tail));
        var deadline = DateTime.UtcNow + Bound;
        for (var attempt = 1; ; attempt++)
        {
            var marker = fence + attempt.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!await Peer.SendEventAsync("UserEvent", [new("Privilege", "user,all"), new("UserEvent", marker)]))
                throw new InvalidOperationException("The session ended before the fence.");
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
                throw new TimeoutException($"No fence {fence}* was dispatched within {Bound}.");
            // fence-allow: GUARD-TIMEOUT — bounds one attempt's wait before a resend; the order comes from the fence that arrives, never from the clock
            var reached = await Task.WhenAny(tail.Task, Task.Delay(left < FenceResend ? left : FenceResend, TestContext.Current.CancellationToken));
            if (reached == tail.Task)
                return;
        }
    }

    /// <summary>How long a fence is waited for before it is sent again.</summary>
    private static readonly TimeSpan FenceResend = TimeSpan.FromSeconds(1);

    /// <summary>The ended call of <paramref name="linkedId"/>.</summary>
    public CallSession Ended(string linkedId) =>
        Manager.GetRecentCompleted().SingleOrDefault(s => s.LinkedId == linkedId)
        ?? throw new InvalidOperationException(
            $"No ended call of {linkedId}; active: [{string.Join(", ", Manager.ActiveSessions.Select(s => $"{s.LinkedId}/{s.State}"))}]");

    /// <summary>The ending of <paramref name="linkedId"/>'s call: its final state and cause.</summary>
    public (CallSessionState State, Enums.HangupCause? Cause) EndingOf(string linkedId)
    {
        var call = Ended(linkedId);
        return (call.State, call.HangupCause);
    }

    public async ValueTask DisposeAsync()
    {
        _subscription.Dispose();
        await Manager.DisposeAsync();
        if (_ownServer is not null)
            await _ownServer.DisposeAsync();
        await Run.DisposeAsync();
    }

    private sealed class Observer(Action<SessionDomainEvent> action) : IObserver<SessionDomainEvent>
    {
        public void OnNext(SessionDomainEvent value) => action(value);

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }

    private sealed class TailObserver(string fence, TaskCompletionSource reached) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is UserEventEvent { UserEvent: { } name } && name.StartsWith(fence, StringComparison.Ordinal))
                reached.TrySetResult();
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }
}

/// <summary>
/// One inbound call written as Asterisk 22, 23 and 24 report it: the caller's channel arrives ringing, dials an agent's
/// endpoint, which answers, and the two are bridged. Its legs then leave, each with its own cause, in the order a test
/// gives. Synthetic frames, with the headers the server reads.
/// </summary>
internal static class SyntheticCall
{
    public static string Chan(string uid) => $"PJSIP/{uid}-chan";

    public static string Bridge(string linkedId) => $"br-{linkedId}";

    public static async Task ArriveAsync(CallerCauseRig rig, string caller, string state = "4", string desc = "Ring",
        string? linkedId = null)
    {
        linkedId ??= caller;
        await rig.SendAsync("Newchannel", ("Channel", Chan(caller)), ("ChannelState", state),
            ("ChannelStateDesc", desc), ("CallerIDNum", "5550100"), ("Context", "from-pstn"), ("Exten", "600"),
            ("Priority", "1"), ("Uniqueid", caller), ("Linkedid", linkedId));
    }

    /// <summary>The caller dials <paramref name="agent"/>, which answers; both are bridged.</summary>
    public static async Task ConnectAsync(CallerCauseRig rig, string caller, string agent, string? linkedId = null)
    {
        linkedId ??= caller;
        await rig.SendAsync("Newchannel", ("Channel", Chan(agent)), ("ChannelState", "0"), ("ChannelStateDesc", "Down"),
            ("CallerIDNum", "1001"), ("Context", "agents"), ("Exten", "s"), ("Priority", "1"), ("Uniqueid", agent),
            ("Linkedid", linkedId));
        await rig.SendAsync("DialBegin", ("Channel", Chan(caller)), ("Uniqueid", caller), ("Linkedid", linkedId),
            ("DestChannel", Chan(agent)), ("DestUniqueid", agent), ("DestLinkedid", linkedId), ("DialString", agent));
        await rig.SendAsync("Newstate", ("Channel", Chan(agent)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", agent), ("Linkedid", linkedId));
        await rig.SendAsync("DialEnd", ("Channel", Chan(caller)), ("Uniqueid", caller), ("Linkedid", linkedId),
            ("DestChannel", Chan(agent)), ("DestUniqueid", agent), ("DestLinkedid", linkedId), ("DialStatus", "ANSWER"));
        await rig.SendAsync("Newstate", ("Channel", Chan(caller)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", caller), ("Linkedid", linkedId));
        await rig.SendAsync("BridgeCreate", ("BridgeUniqueid", Bridge(linkedId)), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("BridgeNumChannels", "0"));
        await EnterAsync(rig, linkedId, agent);
        await EnterAsync(rig, linkedId, caller);
    }

    public static Task EnterAsync(CallerCauseRig rig, string linkedId, string uid, string? bridge = null) =>
        rig.SendAsync("BridgeEnter", ("BridgeUniqueid", bridge ?? Bridge(linkedId)), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("Channel", Chan(uid)), ("Uniqueid", uid), ("Linkedid", linkedId));

    public static Task LeaveBridgeAsync(CallerCauseRig rig, string linkedId, string uid, string? bridge = null) =>
        rig.SendAsync("BridgeLeave", ("BridgeUniqueid", bridge ?? Bridge(linkedId)), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("Channel", Chan(uid)), ("Uniqueid", uid), ("Linkedid", linkedId));

    public static Task HangupAsync(CallerCauseRig rig, string uid, int cause, string? linkedId = null) =>
        rig.SendAsync("Hangup", ("Channel", Chan(uid)), ("Uniqueid", uid), ("Linkedid", linkedId ?? uid),
            ("Cause", cause.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("Cause-txt", "x"));

    /// <summary>The caller leaves the bridge and hangs up with <paramref name="callerCause"/>, then the agent with its own.</summary>
    public static async Task EndAsync(CallerCauseRig rig, string caller, string agent, int callerCause, int agentCause,
        string? linkedId = null)
    {
        linkedId ??= caller;
        await LeaveBridgeAsync(rig, linkedId, caller);
        await HangupAsync(rig, caller, callerCause, linkedId);
        await LeaveBridgeAsync(rig, linkedId, agent);
        await HangupAsync(rig, agent, agentCause, linkedId);
    }
}
