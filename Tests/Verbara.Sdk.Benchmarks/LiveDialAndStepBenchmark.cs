using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Benchmarks;

/// <summary>
/// The live state's cost for the two most frequent call reports it now passes on, driven through the server's own AMI
/// observer (the one <see cref="VerbaraServer.StartAsync"/> subscribes), so the dispatch switch is part of the figure:
/// <list type="bullet">
/// <item><c>DialplanStep</c>: one <c>Newexten</c> for a held channel. One operation is one step.</item>
/// <item><c>Dial_WithCaller</c>: a <c>DialBegin</c> and its <c>DialEnd ANSWER</c> from a held channel to a held
/// destination. One operation is one dial, begin and end.</item>
/// <item><c>Dial_WithoutCaller</c>: the same pair as an AMI <c>Originate</c> reports it, naming only the destination.</item>
/// <item><c>HangupBegun</c>: one <c>HangupRequest</c> for a held caller's channel, the start of its hang-up. One operation
/// is one report. With a session manager attached no channel is armed: the common path, which every hung-up channel takes
/// for each of its hang-up-start reports.</item>
/// <item><c>HangupBegun_Armed</c>: the same report for a caller whose connected call it left by an empty bridge leave
/// (its agent left the bridge first, then the caller), so the session manager armed it and the report queues the call's
/// one notice. The arming happens in the iteration setup. With no session manager nothing arms a channel, and the row
/// reads as <c>HangupBegun</c> does.</item>
/// <item><c>HarnessOnly</c>: a <c>UserEvent</c>, which the observer ignores: the loop and the switch alone, the control
/// that both sides of a comparison must read alike.</item>
/// </list>
/// <see cref="SessionsAttached"/> runs each row on a server with no subscriber, and on one a session manager is attached
/// to, with every channel's call already open and, except in <c>HangupBegun_Armed</c>, none waiting on the reported
/// event. The events are built before the
/// iteration, so the bytes column is the live state's and the session manager's own. Every iteration starts from a fresh
/// server and fresh channels. It uses only public API, so the same file builds against an earlier release for a
/// before/after comparison on one machine; not part of the CI baseline.
/// </summary>
[MemoryDiagnoser]
[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The manager and server of each iteration are disposed in [IterationCleanup].")]
[SimpleJob(launchCount: 1, warmupCount: 5, iterationCount: 20, invocationCount: 1)]
public class LiveDialAndStepBenchmark
{
    private const int Calls = 50_000;

    private NewExtenEvent[] _steps = null!;
    private DialBeginEvent[] _callerBegins = null!;
    private DialEndEvent[] _callerEnds = null!;
    private DialBeginEvent[] _originateBegins = null!;
    private DialEndEvent[] _originateEnds = null!;
    private HangupRequestEvent[] _hangupRequests = null!;
    private UserEventEvent[] _ignored = null!;
    private string[] _callers = null!;
    private string[] _destinations = null!;
    private string[] _originated = null!;

    private VerbaraServer _server = null!;
    private CallSessionManager? _manager;
    private IObserver<ManagerEvent> _observer = null!;

    [Params(false, true)]
    public bool SessionsAttached { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        _callers = new string[Calls];
        _destinations = new string[Calls];
        _originated = new string[Calls];
        _steps = new NewExtenEvent[Calls];
        _callerBegins = new DialBeginEvent[Calls];
        _callerEnds = new DialEndEvent[Calls];
        _originateBegins = new DialBeginEvent[Calls];
        _originateEnds = new DialEndEvent[Calls];
        _hangupRequests = new HangupRequestEvent[Calls];
        _ignored = new UserEventEvent[Calls];
        for (var i = 0; i < Calls; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            _callers[i] = "1700000000." + n;
            _destinations[i] = "1700000001." + n;
            _originated[i] = "1700000002." + n;
            _steps[i] = new NewExtenEvent { UniqueId = _callers[i], Context = "ivr", Exten = "s", Priority = 2 };
            _callerBegins[i] = new DialBeginEvent
            {
                UniqueId = _callers[i], DestUniqueid = _destinations[i], DestChannel = "PJSIP/agent-" + n, DialString = "agent",
            };
            _callerEnds[i] = new DialEndEvent { UniqueId = _callers[i], DestUniqueid = _destinations[i], DialStatus = "ANSWER" };
            _originateBegins[i] = new DialBeginEvent { DestUniqueid = _originated[i], DestChannel = "PJSIP/far-" + n, DialString = "far" };
            _originateEnds[i] = new DialEndEvent { DestUniqueid = _originated[i], DialStatus = "ANSWER" };
            _hangupRequests[i] = new HangupRequestEvent { UniqueId = _callers[i], Cause = 16 };
            _ignored[i] = new UserEventEvent { UniqueId = _callers[i] };
        }
    }

    [IterationSetup]
    public void Build()
    {
        var connection = new CapturingConnection();
        _server = new VerbaraServer(connection, NullLogger<VerbaraServer>.Instance);
        _manager = null;
        if (SessionsAttached)
        {
            _manager = new CallSessionManager(Options.Create(new SessionOptions()),
                NullLogger<CallSessionManager>.Instance, new KeepNothingStore());
            _manager.AttachToServer(_server, "s0");
        }

        _server.StartAsync().GetAwaiter().GetResult();
        _observer = connection.Observer ?? throw new InvalidOperationException("The server subscribed no observer.");
        for (var i = 0; i < Calls; i++)
        {
            _server.Channels.OnNewChannel(_callers[i], "PJSIP/trunk-" + i.ToString("D8", CultureInfo.InvariantCulture),
                ChannelState.Ring, context: "from-trunk", exten: "s", linkedId: _callers[i]);
            _server.Channels.OnNewChannel(_destinations[i], "PJSIP/agent-" + i.ToString("D8", CultureInfo.InvariantCulture),
                ChannelState.Down, context: "from-internal", exten: "s", linkedId: _callers[i]);
            _server.Channels.OnNewChannel(_originated[i], "PJSIP/far-" + i.ToString("D8", CultureInfo.InvariantCulture),
                ChannelState.Down, context: "from-internal", exten: "s", linkedId: _originated[i]);
        }
    }

    /// <summary>
    /// <see cref="Build"/>, then every caller's call connected to its destination through one bridge that the destination
    /// and then the caller leave: with a session manager attached, each caller's channel is armed for its next report.
    /// </summary>
    [IterationSetup(Target = nameof(HangupBegun_Armed))]
    public void BuildArmed()
    {
        Build();
        for (var i = 0; i < Calls; i++)
        {
            var bridge = "bridge-" + _callers[i];
            _server.Channels.OnDialBegin(_callers[i], _destinations[i],
                "PJSIP/agent-" + i.ToString("D8", CultureInfo.InvariantCulture), "agent");
            _server.Channels.OnNewState(_destinations[i], ChannelState.Up);
            _server.Channels.OnDialEnd(_callers[i], "ANSWER");
            _server.Channels.OnNewState(_callers[i], ChannelState.Up);
            _server.Bridges.OnBridgeCreated(bridge, "basic", "simple_bridge", null, null);
            _server.Bridges.OnChannelEntered(bridge, _destinations[i]);
            _server.Bridges.OnChannelEntered(bridge, _callers[i]);
            _server.Bridges.OnChannelLeft(bridge, _destinations[i]);
            _server.Bridges.OnChannelLeft(bridge, _callers[i]);
        }
    }

    [IterationCleanup]
    public void Cleanup()
    {
        _manager?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _server.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public void DialplanStep()
    {
        for (var i = 0; i < Calls; i++)
            _observer.OnNext(_steps[i]);
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public void Dial_WithCaller()
    {
        for (var i = 0; i < Calls; i++)
        {
            _observer.OnNext(_callerBegins[i]);
            _observer.OnNext(_callerEnds[i]);
        }
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public void Dial_WithoutCaller()
    {
        for (var i = 0; i < Calls; i++)
        {
            _observer.OnNext(_originateBegins[i]);
            _observer.OnNext(_originateEnds[i]);
        }
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public void HangupBegun()
    {
        for (var i = 0; i < Calls; i++)
            _observer.OnNext(_hangupRequests[i]);
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public void HangupBegun_Armed()
    {
        for (var i = 0; i < Calls; i++)
            _observer.OnNext(_hangupRequests[i]);
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public void HarnessOnly()
    {
        for (var i = 0; i < Calls; i++)
            _observer.OnNext(_ignored[i]);
    }

    /// <summary>A store that keeps nothing, so a save costs the manager's call and nothing else.</summary>
    private sealed class KeepNothingStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }

    /// <summary>
    /// A connection that reports itself connected, answers the server's start with nothing, and keeps the observer the
    /// server subscribes, so the benchmark can deliver events to it as the AMI pump does.
    /// </summary>
    private sealed class CapturingConnection : IAmiConnection
    {
        public IObserver<ManagerEvent>? Observer { get; private set; }

        public AmiConnectionState State => AmiConnectionState.Connected;

        public string? AsteriskVersion => "22.0.0";

        public event Func<ManagerEvent, ValueTask>? OnEvent
        {
            add { }
            remove { }
        }

        public event Action? Reconnected
        {
            add { }
            remove { }
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<ManagerResponse> SendActionAsync(ManagerAction action,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ManagerResponse { Response = "Success" });

        public ValueTask<TResponse> SendActionAsync<TResponse>(ManagerAction action,
            CancellationToken cancellationToken = default) where TResponse : ManagerResponse =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ManagerEvent> SendEventGeneratingActionAsync(ManagerAction action,
            CancellationToken cancellationToken = default) => Empty(cancellationToken);

        public IDisposable Subscribe(IObserver<ManagerEvent> observer)
        {
            Observer = observer;
            return NoSubscription.Instance;
        }

        public ValueTask DisconnectAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static async IAsyncEnumerable<ManagerEvent> Empty(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        private sealed class NoSubscription : IDisposable
        {
            public static readonly NoSubscription Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
