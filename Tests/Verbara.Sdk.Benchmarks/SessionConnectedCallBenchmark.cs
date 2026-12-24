using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Transport;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Benchmarks;

/// <summary>
/// The session manager's paths for a connected inbound call, driven through the server's channel and bridge tables the
/// way a server delivers them, with Live surfaces that exist since 2.11.0 so the same class runs against that release.
/// Every call is admitted live, ringing, on an attachment installed before it. One operation is one call.
/// <list type="bullet">
/// <item><c>IvrUp</c>: the caller's channel arrives ringing and answers with no dial (an IVR); the arrival is timed.</item>
/// <item><c>AgentConnect</c>: the caller arrives ringing (timed too) and dials an agent's leg, admitted <c>Down</c>; the agent
/// answers, the dial ends <c>ANSWER</c>, the caller answers and both legs enter one bridge: the call connects.</item>
/// <item><c>ConnectedEnd</c>: the <c>AgentConnect</c> calls, opened in the iteration setup, end: the caller leaves the
/// bridge and hangs up with cause 16, then the agent with cause 21 (the ending of an ever-connected call).</item>
/// </list>
/// <para>
/// Each row runs over a connection that is not the SDK's (the manager reads no loss mark) and, with the suffix
/// <c>_AmiConnection</c>, over servers built on the SDK's <see cref="AmiConnection"/>, never connected, its socket never
/// opened. Every iteration starts from a fresh manager and fresh servers; the store keeps nothing. Not part of the CI
/// baseline: a before/after comparison on one machine.
/// </para>
/// </summary>
[MemoryDiagnoser]
[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The manager and servers of each iteration are disposed in [IterationCleanup].")]
[SimpleJob(launchCount: 3, warmupCount: 5, iterationCount: 30, invocationCount: 1)]
public class SessionConnectedCallBenchmark
{
    internal const int CallsPerIteration = 20_000;

    private string[] _callers = null!;
    private string[] _agents = null!;
    private string[] _callerNames = null!;
    private string[] _agentNames = null!;
    private string[] _bridges = null!;
    private CallSessionManager _manager = null!;
    private VerbaraServer[] _servers = null!;
    private AmiConnection[] _amiConnections = [];

    [Params(1, 4)]
    public int Servers { get; set; }

    internal CallSessionManager Manager => _manager;

    internal string CallerOf(int call) => _callers[call];

    [GlobalSetup]
    public void GlobalSetup()
    {
        _callers = new string[CallsPerIteration];
        _agents = new string[CallsPerIteration];
        _callerNames = new string[CallsPerIteration];
        _agentNames = new string[CallsPerIteration];
        _bridges = new string[CallsPerIteration];
        for (var i = 0; i < CallsPerIteration; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            _callers[i] = "1700000000." + n;
            _agents[i] = "1700000001." + n;
            _callerNames[i] = "PJSIP/trunk-" + i.ToString("D8", CultureInfo.InvariantCulture);
            _agentNames[i] = "PJSIP/agent-" + i.ToString("D8", CultureInfo.InvariantCulture);
            _bridges[i] = "bridge-" + n;
        }
    }

    [IterationSetup(Target = nameof(IvrUp))]
    public void SetupIvrUp() => Build(overAmiConnection: false);

    [IterationSetup(Target = nameof(IvrUp_AmiConnection))]
    public void SetupIvrUpOverAmiConnection() => Build(overAmiConnection: true);

    [IterationSetup(Target = nameof(AgentConnect))]
    public void SetupAgentConnect() => Build(overAmiConnection: false);

    [IterationSetup(Target = nameof(AgentConnect_AmiConnection))]
    public void SetupAgentConnectOverAmiConnection() => Build(overAmiConnection: true);

    [IterationSetup(Target = nameof(ConnectedEnd))]
    public void SetupConnectedEnd()
    {
        Build(overAmiConnection: false);
        ArriveAll();
        ConnectAll();
    }

    [IterationSetup(Target = nameof(ConnectedEnd_AmiConnection))]
    public void SetupConnectedEndOverAmiConnection()
    {
        Build(overAmiConnection: true);
        ArriveAll();
        ConnectAll();
    }

    [IterationCleanup]
    public void Cleanup()
    {
        _manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
        foreach (var server in _servers)
            server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        foreach (var connection in _amiConnections)
            connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _amiConnections = [];
    }

    [Benchmark(OperationsPerInvoke = CallsPerIteration)]
    public void IvrUp() => ArriveAndAnswerAll();

    [Benchmark(OperationsPerInvoke = CallsPerIteration)]
    public void IvrUp_AmiConnection() => ArriveAndAnswerAll();

    [Benchmark(OperationsPerInvoke = CallsPerIteration)]
    public void AgentConnect() => ArriveAndConnectAll();

    [Benchmark(OperationsPerInvoke = CallsPerIteration)]
    public void AgentConnect_AmiConnection() => ArriveAndConnectAll();

    [Benchmark(OperationsPerInvoke = CallsPerIteration)]
    public void ConnectedEnd() => EndAll();

    [Benchmark(OperationsPerInvoke = CallsPerIteration)]
    public void ConnectedEnd_AmiConnection() => EndAll();

    /// <summary>The iteration's setup of <paramref name="row"/>, for the positive control.</summary>
    internal void SetupFor(string row, bool overAmiConnection)
    {
        Build(overAmiConnection);
        if (row != nameof(ConnectedEnd))
            return;
        ArriveAll();
        ConnectAll();
    }

    /// <summary>The timed operation of <paramref name="row"/>, for the positive control.</summary>
    internal void Operate(string row)
    {
        switch (row)
        {
            case nameof(IvrUp): ArriveAndAnswerAll(); break;
            case nameof(AgentConnect): ArriveAndConnectAll(); break;
            default: EndAll(); break;
        }
    }

    private VerbaraServer ServerOf(int call) => _servers[call % _servers.Length];

    private void ArriveAll()
    {
        for (var i = 0; i < CallsPerIteration; i++)
        {
            ServerOf(i).Channels.OnNewChannel(_callers[i], _callerNames[i], ChannelState.Ring,
                context: "from-trunk", linkedId: _callers[i]);
        }
    }

    private void ArriveAndAnswerAll()
    {
        ArriveAll();
        for (var i = 0; i < CallsPerIteration; i++)
            ServerOf(i).Channels.OnNewState(_callers[i], ChannelState.Up);
    }

    private void ArriveAndConnectAll()
    {
        ArriveAll();
        ConnectAll();
    }

    private void ConnectAll()
    {
        for (var i = 0; i < CallsPerIteration; i++)
        {
            var server = ServerOf(i);
            server.Channels.OnNewChannel(_agents[i], _agentNames[i], ChannelState.Down, context: "agents",
                linkedId: _callers[i]);
            server.Channels.OnDialBegin(_callers[i], _agents[i], _agentNames[i], "agent");
            server.Channels.OnNewState(_agents[i], ChannelState.Up);
            server.Channels.OnDialEnd(_callers[i], "ANSWER");
            server.Channels.OnNewState(_callers[i], ChannelState.Up);
            server.Bridges.OnBridgeCreated(_bridges[i], "basic", "simple_bridge", null, null);
            server.Bridges.OnChannelEntered(_bridges[i], _agents[i]);
            server.Bridges.OnChannelEntered(_bridges[i], _callers[i]);
        }
    }

    private void EndAll()
    {
        for (var i = 0; i < CallsPerIteration; i++)
        {
            var server = ServerOf(i);
            server.Bridges.OnChannelLeft(_bridges[i], _callers[i]);
            server.Channels.OnHangup(_callers[i], HangupCause.NormalClearing);
            server.Bridges.OnChannelLeft(_bridges[i], _agents[i]);
            server.Channels.OnHangup(_agents[i], HangupCause.CallRejected);
        }
    }

    private void Build(bool overAmiConnection)
    {
        _manager = new CallSessionManager(Options.Create(new SessionOptions()),
            NullLogger<CallSessionManager>.Instance, new KeepNothingStore());
        _servers = new VerbaraServer[Servers];
        _amiConnections = overAmiConnection ? new AmiConnection[Servers] : [];
        for (var s = 0; s < Servers; s++)
        {
            IAmiConnection connection;
            if (overAmiConnection)
            {
                _amiConnections[s] = new AmiConnection(Options.Create(new AmiConnectionOptions()),
                    new NeverOpenedSocketFactory(), NullLogger<AmiConnection>.Instance);
                connection = _amiConnections[s];
            }
            else
            {
                connection = new IdleAmiConnection();
            }

            _servers[s] = new VerbaraServer(connection, NullLogger<VerbaraServer>.Instance);
            _manager.AttachToServer(_servers[s], "s" + s.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>A store that keeps nothing, so a save costs the manager's call and nothing else.</summary>
    private sealed class KeepNothingStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }

    /// <summary>
    /// The socket factory of an <see cref="AmiConnection"/> that is never connected: the rows never connect it, so a
    /// socket asked for is a fault of the benchmark.
    /// </summary>
    private sealed class NeverOpenedSocketFactory : ISocketConnectionFactory
    {
        public ISocketConnection Create() =>
            throw new NotSupportedException("The benchmark never connects its AmiConnection.");

        public ISocketConnection FromStream(Stream stream) =>
            throw new NotSupportedException("The benchmark never connects its AmiConnection.");
    }

    /// <summary>
    /// A connection that is never connected and carries nothing: the server is only a channel table here, and every
    /// leg is announced through it directly.
    /// </summary>
    private sealed class IdleAmiConnection : IAmiConnection
    {
        public AmiConnectionState State => AmiConnectionState.Disconnected;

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
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<TResponse> SendActionAsync<TResponse>(ManagerAction action,
            CancellationToken cancellationToken = default) where TResponse : ManagerResponse =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ManagerEvent> SendEventGeneratingActionAsync(ManagerAction action,
            CancellationToken cancellationToken = default) => Empty(cancellationToken);

        public IDisposable Subscribe(IObserver<ManagerEvent> observer) => NoSubscription.Instance;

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
