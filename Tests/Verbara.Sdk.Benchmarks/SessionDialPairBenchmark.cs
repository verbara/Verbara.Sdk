using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ami;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Ami.Transport;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Benchmarks;

/// <summary>
/// What the session manager pays to keep the dials a caller has open, driven by <c>DialBegin</c> and <c>DialEnd</c>
/// events that name their destination, through the server's own AMI observer. One operation is one ringing inbound call,
/// opened in the iteration setup.
/// <list type="bullet">
/// <item><c>OnePair</c>: the caller dials one destination and that dial ends unanswered.</item>
/// <item><c>TwoOpenAtOnce</c>: the caller dials two destinations at once (a ring-all queue, a <c>Dial()</c> with two), then
/// both dials end unanswered.</item>
/// </list>
/// <para>
/// With <see cref="OverAmiConnection"/> the server runs over the SDK's <see cref="AmiConnection"/>, never connected, and
/// every call holds the proof that makes the manager keep its caller's dials; without it no call does, and the same row
/// is the baseline. Every iteration starts from a fresh manager and server, so what a call pays once is in every
/// operation. The same file builds against 2.11.0, which keeps no dials: a before/after comparison on one machine, not
/// part of the CI baseline.
/// </para>
/// </summary>
[MemoryDiagnoser]
[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The manager, server and connection of each iteration are disposed in [IterationCleanup].")]
[SimpleJob(launchCount: 1, warmupCount: 5, iterationCount: 20, invocationCount: 1)]
public class SessionDialPairBenchmark
{
    internal const int CallsPerIteration = 50_000;

    private const string NeverConnected = "The benchmark never connects its connection.";

    private readonly DialBeginEvent[][] _begins = [new DialBeginEvent[CallsPerIteration], new DialBeginEvent[CallsPerIteration]];
    private readonly DialEndEvent[][] _ends = [new DialEndEvent[CallsPerIteration], new DialEndEvent[CallsPerIteration]];
    private string[] _callers = null!;
    private CallSessionManager _manager = null!;
    private VerbaraServer _server = null!;
    private AmiConnection? _amiConnection;
    private IObserver<ManagerEvent> _observer = null!;

    [Params(false, true)]
    public bool OverAmiConnection { get; set; }

    internal CallSessionManager Manager => _manager;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _callers = new string[CallsPerIteration];
        for (var i = 0; i < CallsPerIteration; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            _callers[i] = "1700000000." + n;
            for (var d = 0; d < _begins.Length; d++)
            {
                var destination = "170000000" + (d + 1).ToString(CultureInfo.InvariantCulture) + "." + n;
                _begins[d][i] = new DialBeginEvent
                {
                    UniqueId = _callers[i], DestUniqueid = destination, DestChannel = "PJSIP/agent-" + n, DialString = "agent",
                };
                _ends[d][i] = new DialEndEvent { UniqueId = _callers[i], DestUniqueid = destination, DialStatus = "NOANSWER" };
            }
        }
    }

    [IterationSetup]
    public void Build()
    {
        _manager = new CallSessionManager(Options.Create(new SessionOptions()),
            NullLogger<CallSessionManager>.Instance, new KeepNothingStore());
        var idle = new IdleAmiConnection();
        _amiConnection = OverAmiConnection
            ? new AmiConnection(Options.Create(new AmiConnectionOptions()), new NeverOpenedSocketFactory(),
                NullLogger<AmiConnection>.Instance)
            : null;
        _server = new VerbaraServer(_amiConnection ?? (IAmiConnection)idle, NullLogger<VerbaraServer>.Instance);
        _manager.AttachToServer(_server, "s0");
        SubscribeObserver();
        _observer = (_amiConnection is null ? idle.Observer : ObserversOf(_amiConnection).SingleOrDefault())
            ?? throw new InvalidOperationException("The server subscribed no observer.");
        for (var i = 0; i < CallsPerIteration; i++)
        {
            _server.Channels.OnNewChannel(_callers[i], "PJSIP/trunk-" + i.ToString("D8", CultureInfo.InvariantCulture),
                ChannelState.Ring, context: "from-trunk", linkedId: _callers[i]);
        }
    }

    [IterationCleanup]
    public void Cleanup()
    {
        _manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _amiConnection?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(OperationsPerInvoke = CallsPerIteration)]
    public void OnePair()
    {
        for (var i = 0; i < CallsPerIteration; i++)
        {
            Begin(0, i);
            End(0, i);
        }
    }

    [Benchmark(OperationsPerInvoke = CallsPerIteration)]
    public void TwoOpenAtOnce()
    {
        for (var i = 0; i < CallsPerIteration; i++)
        {
            Begin(0, i);
            Begin(1, i);
            End(0, i);
            End(1, i);
        }
    }

    /// <summary>Reports the begin of every call's dial <paramref name="dial"/>, for the positive control.</summary>
    internal void BeginAll(int dial)
    {
        for (var i = 0; i < CallsPerIteration; i++)
            Begin(dial, i);
    }

    /// <summary>Reports the end of every call's dial <paramref name="dial"/>, for the positive control.</summary>
    internal void EndAll(int dial)
    {
        for (var i = 0; i < CallsPerIteration; i++)
            End(dial, i);
    }

    private void Begin(int dial, int call) => _observer.OnNext(_begins[dial][call]);

    private void End(int dial, int call) => _observer.OnNext(_ends[dial][call]);

    /// <summary>
    /// Starts the server for its subscription only: over a connection that was never established the start subscribes the
    /// observer and then fails to load a state.
    /// </summary>
    private void SubscribeObserver()
    {
        try
        {
            _server.StartAsync().GetAwaiter().GetResult();
        }
        catch (AmiNotConnectedException)
        {
            // Expected: there is no session to load from, and the observer is already subscribed.
        }
    }

    // Reflection (not [UnsafeAccessor]): the SDK's connection hands its observers to no one, and the rows deliver to the
    // one the server subscribed. Read once per iteration, in its setup.
    private static IObserver<ManagerEvent>[] ObserversOf(AmiConnection connection) =>
        typeof(AmiConnection).GetField("_observers", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(connection)
            as IObserver<ManagerEvent>[] ?? [];

    /// <summary>A store that keeps nothing, so a save costs the manager's call and nothing else.</summary>
    private sealed class KeepNothingStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }

    /// <summary>
    /// The socket factory of an <see cref="AmiConnection"/> that is never connected, so a socket asked for is a fault of
    /// the benchmark.
    /// </summary>
    private sealed class NeverOpenedSocketFactory : ISocketConnectionFactory
    {
        public ISocketConnection Create() =>
            throw new NotSupportedException("The benchmark never connects its AmiConnection.");

        public ISocketConnection FromStream(Stream stream) =>
            throw new NotSupportedException("The benchmark never connects its AmiConnection.");
    }

    /// <summary>
    /// A connection that is never connected, names no AMI session, and keeps the observer the server subscribes.
    /// </summary>
    private sealed class IdleAmiConnection : IAmiConnection
    {
        public IObserver<ManagerEvent>? Observer { get; private set; }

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
            CancellationToken cancellationToken = default) => throw new AmiNotConnectedException(NeverConnected);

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
