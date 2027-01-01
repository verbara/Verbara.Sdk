using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Transport;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The exact bytes of two per-call costs of the session engine, read with the per-thread allocation counter: the
/// dialplan step that leaves a pending call alone, and the episode state a call that opens with the caller-cause proof
/// allocates at its open, with the proof when no earlier call opened on the same readings. Each is paid once per call,
/// never per event. A byte more or less in what these readings compare fails here, and so does a byte the read of the proof
/// spends at every open. A byte that every step pays, or one the open spends outside the episode state, the proof and its
/// read, does not show.
/// </summary>
/// <remarks>
/// Every reading of a step or an open starts from a fresh manager and server built outside the measured round, so it
/// consumes state of its own. The calls are driven through the server's channel and bridge tables, the way a server
/// delivers them.
/// </remarks>
public sealed class SessionOpenAndStepBytesTests
{
    private const int Calls = Rig.Calls;

    // The frozen readings. A pending call's step: what entering the left-alone state costs on top of the step itself
    // (the step notice Live queues, 176 bytes; the episode state the left-alone instant is the first write of, 88; the
    // public notification, 104; the save, nothing with a store that completes at once). The proven episode state: the
    // object a call that opens with the caller-cause proof keeps a reference to the proof and its dials in (its two
    // instants are kept as 8-byte UTC ticks, not as 24-byte nullable offsets). The proof: one object for all the calls
    // that open on the same readings, so a call pays for it only when it is the first to open after a reading moved.
    private const long PendingStepExtraBytes = 368;
    private const long ProvenEpisodeStateBytes = 120;
    private const long ProofBytes = 112;

    [Fact]
    public void OnNewExten_ShouldCostExactlyTheLeftAloneEntryMore_WhenTheStepLeavesAPendingCallAlone()
    {
        using var rig = new Rig();

        var awaited = AllocationReadings.MeasureAfter(() => rig.ConnectedWithFullHistory(leaveEmpty: true), rig.StepAll);
        var pendingStates = rig.States();
        var unawaited = AllocationReadings.MeasureAfter(() => rig.ConnectedWithFullHistory(leaveEmpty: false), rig.StepAll);
        var connectedStates = rig.States();

        using (new AssertionScope())
        {
            pendingStates.Should().Be("LeftAlone:" + Calls, "premise: every pending call's step left it alone");
            connectedStates.Should().Be("Connected:" + Calls, "premise: a step of a caller still in its bridge moves nothing");
            unawaited.Should().BePositive("premise: a step records its visit in the channel's history");
            ((awaited - unawaited) % Calls).Should().Be(0, "every pending call pays the same");
        }

        Assert.SkipUnless(SessionsOptimized, NotOptimized);
        ((awaited - unawaited) / Calls).Should().Be(PendingStepExtraBytes,
            "a pending call's step costs the left-alone entry and nothing else, once per call");
    }

    /// <summary>
    /// Whether the session engine was compiled with optimizations, as the packages ship and CI builds it. Without them
    /// the compiler emits every async method's state machine as a class, so each save the left-alone entry starts
    /// allocates one more object (72 bytes) even though the store completes it synchronously; the frozen reading is the
    /// optimized build's.
    /// </summary>
    private static bool SessionsOptimized =>
        typeof(CallSessionManager).Assembly.GetCustomAttribute<DebuggableAttribute>() is not { IsJITOptimizerDisabled: true };

    private const string NotOptimized =
        "The exact bytes are frozen for an optimized build (Release, as CI builds it): without optimizations every async "
        + "method's state machine is a heap object, so the save adds 72 bytes. The premises above still ran.";

    /// <summary>The reports of the caller's call, after an empty bridge leave, that clear the wait for its next step.</summary>
    public enum Clearing
    {
        /// <summary>The caller dials.</summary>
        Dial,

        /// <summary>The caller enters a bridge where someone already is.</summary>
        BridgeEntry,

        /// <summary>The caller joins a queue.</summary>
        QueueJoin,

        /// <summary>Another channel of the call leaves a bridge.</summary>
        LaterLeave,
    }

    /// <summary>
    /// A call that waited for its caller's next step and stopped waiting asks Live for nothing more: that step costs what
    /// the step of a call that never waited costs, the history entry and no queued notice.
    /// </summary>
    [Theory]
    [InlineData(Clearing.Dial)]
    [InlineData(Clearing.BridgeEntry)]
    [InlineData(Clearing.QueueJoin)]
    [InlineData(Clearing.LaterLeave)]
    public void OnNewExten_ShouldCostWhatAnUnmarkedCallsStepCosts_WhenTheCallStoppedWaitingForIt(Clearing clearing)
    {
        using var rig = new Rig();

        var marked = 0;
        var cleared = AllocationReadings.MeasureAfter(() =>
        {
            rig.ConnectedWithFullHistory(leaveEmpty: true);
            marked = rig.Marked();
            rig.ClearAll(clearing);
        }, rig.StepAll);
        var markedAfterClearing = rig.Marked();
        var neverMarked = AllocationReadings.MeasureAfter(() => rig.ConnectedWithFullHistory(leaveEmpty: false), rig.StepAll);

        using var scope = new AssertionScope();
        marked.Should().Be(Calls, "premise: every caller's empty leave marked its call");
        markedAfterClearing.Should().Be(0, "premise: the {0} cleared every mark", clearing);
        rig.States().Should().NotContain("LeftAlone", "premise: no step after the clearing left a call alone");
        cleared.Should().Be(neverMarked,
            "a call that no longer waits for its caller's step has withdrawn its ask, so the step queues nothing");
    }

    [Fact]
    public void Open_ShouldAllocateOnlyTheProvenEpisodeState_WhenTheCallSharesItsProof()
    {
        using var rig = new Rig();

        var proof = AllocationReadings.MeasureAfter(rig.FreshSessions, rig.ProveAllWithOneProof);
        rig.Build(overAmiConnection: true);
        rig.ArriveAndAnswerAll();
        var provenOverAmi = rig.ProvenCalls();
        rig.Build(overAmiConnection: false);
        rig.ArriveAndAnswerAll();
        var provenElsewhere = rig.ProvenCalls();

        using var scope = new AssertionScope();
        provenOverAmi.Should().Be(Calls, "premise: every call that arrives over the SDK's AMI connection opens with the proof");
        provenElsewhere.Should().Be(0, "premise: a connection that names no AMI session gives no proof");
        (proof % Calls).Should().Be(0, "every proven call pays the same");
        (proof / Calls).Should().Be(ProvenEpisodeStateBytes,
            "the reference to the proof and the caller's dials live in one episode state, allocated once at the open");
    }

    [Fact]
    public void Open_ShouldAllocateTheProvenEpisodeStateAndAProof_WhenTheCallsProofIsItsOwn()
    {
        using var rig = new Rig();

        var proof = AllocationReadings.MeasureAfter(rig.FreshSessions, rig.ProveEachWithItsOwnProof);

        using var scope = new AssertionScope();
        (proof % Calls).Should().Be(0, "every proven call pays the same");
        (proof / Calls).Should().Be(ProvenEpisodeStateBytes + ProofBytes,
            "a call that opens on readings no other call opened on pays for its proof too");
    }

    /// <summary>The same two costs on the manager's own open: only the arrival after a reading moved builds a proof.</summary>
    [Fact]
    public void OnNewChannel_ShouldAllocateAProofMore_WhenAReadingMovedSinceTheLastOpen()
    {
        using var rig = new Rig();

        var unmoved = AllocationReadings.MeasureAfter(() => rig.ArriveFirst(thenMoveAReading: false), rig.ArriveSecond);
        var provenUnmoved = rig.ProvenCalls();
        var moved = AllocationReadings.MeasureAfter(() => rig.ArriveFirst(thenMoveAReading: true), rig.ArriveSecond);
        var provenMoved = rig.ProvenCalls();

        using var scope = new AssertionScope();
        (provenUnmoved, provenMoved).Should().Be((2, 2), "premise: both calls of each reading opened with the proof");
        (moved - unmoved).Should().Be(ProofBytes, "an open on the readings of the last one shares its proof");
    }

    /// <summary>
    /// The read of the proof alone, in absolute bytes: every open pays it, so one more object there is on both sides of a
    /// difference between two opens and shows only here.
    /// </summary>
    [Fact]
    public void ReadCallerCauseProof_ShouldAllocateNothingButANewProof_WhenItIsReadAtEveryOpen()
    {
        using var rig = new Rig();
        rig.Build(overAmiConnection: true);
        var reader = rig.ReaderOfTheProof();
        CallerCauseProof? held = null;
        var built = 0;

        var unmoved = AllocationReadings.MeasureAfter(() => held = reader.Read(), () => Read(moveAReading: false));
        var builtUnmoved = built;
        var moved = AllocationReadings.MeasureAfter(static () => { }, () => Read(moveAReading: true));
        var builtMoved = built;

        using var scope = new AssertionScope();
        held.Should().NotBeNull("premise: the SDK's own AMI connection gives the proof");
        (builtUnmoved, builtMoved).Should().Be((0, Calls), "premise: only a reading that moved gives another proof");
        unmoved.Should().Be(0, "a read that finds nothing moved hands out the proof the attachment holds");
        moved.Should().Be(Calls * ProofBytes, "a read that finds a reading moved pays for the new proof and nothing else");

        void Read(bool moveAReading)
        {
            built = 0;
            for (var i = 0; i < Calls; i++)
            {
                if (moveAReading)
                    reader.CountUnattributedMarker();
                var proof = reader.Read();
                if (!ReferenceEquals(proof, held))
                    built++;
                held = proof;
            }
        }
    }

    private sealed class Rig : IDisposable
    {
        public const int Calls = 100;
        private const string ServerId = "srv-1";

        // A channel keeps its last 100 steps; filled first, each later step replaces one entry and the list never grows.
        private const int FilledHistory = 101;

        private static readonly string[] Callers = Ids("1700000010.");
        private static readonly string[] Agents = Ids("1700000011.");
        private static readonly string[] CallerNames = Callers.Select(static id => "PJSIP/trunk-" + id).ToArray();
        private static readonly string[] AgentNames = Agents.Select(static id => "PJSIP/agent-" + id).ToArray();
        private static readonly string[] Bridges = Callers.Select(static id => "bridge-" + id).ToArray();

        private CallSessionManager? _manager;
        private VerbaraServer? _server;
        private AmiConnection? _ami;
        private CallSession[] _sessions = [];

        public void Build(bool overAmiConnection)
        {
            Dispose();
            _manager = new CallSessionManager(Options.Create(new SessionOptions()),
                NullLogger<CallSessionManager>.Instance, new KeepNothingStore());
            IAmiConnection connection;
            if (overAmiConnection)
            {
                _ami = new AmiConnection(Options.Create(new AmiConnectionOptions()), new NeverOpenedSocketFactory(),
                    NullLogger<AmiConnection>.Instance);
                connection = _ami;
            }
            else
            {
                connection = new IdleAmiConnection();
            }

            _server = new VerbaraServer(connection, NullLogger<VerbaraServer>.Instance);
            _manager.AttachToServer(_server, ServerId);
        }

        /// <summary>
        /// Connected calls whose callers' step histories are full; with <paramref name="leaveEmpty"/>, each agent then
        /// leaves the bridge and hangs up and each caller leaves it empty, so the call waits for its caller's next step.
        /// </summary>
        public void ConnectedWithFullHistory(bool leaveEmpty)
        {
            Build(overAmiConnection: false);
            ArriveAll();
            ConnectAll();
            for (var h = 0; h < FilledHistory; h++)
                StepAll();
            if (!leaveEmpty)
                return;
            for (var i = 0; i < Calls; i++)
            {
                _server!.Bridges.OnChannelLeft(Bridges[i], Agents[i]);
                _server.Channels.OnHangup(Agents[i], HangupCause.NormalClearing);
                _server.Bridges.OnChannelLeft(Bridges[i], Callers[i]);
            }
        }

        /// <summary>Clears every call's wait for its caller's next step with <paramref name="clearing"/>.</summary>
        public void ClearAll(Clearing clearing)
        {
            var server = _server!;
            for (var i = 0; i < Calls; i++)
            {
                var other = "other-" + Callers[i];
                var otherName = "PJSIP/other-" + Callers[i];
                switch (clearing)
                {
                    case Clearing.Dial:
                        server.Channels.OnNewChannel(other, otherName, ChannelState.Down, context: "agents",
                            linkedId: Callers[i]);
                        server.Channels.OnDialBegin(Callers[i], other, otherName, "other");
                        break;
                    case Clearing.BridgeEntry:
                        server.Channels.OnNewChannel(other, otherName, ChannelState.Up, context: "agents",
                            linkedId: Callers[i]);
                        server.Bridges.OnBridgeCreated("second-" + Bridges[i], "basic", "simple_bridge", null, null);
                        server.Bridges.OnChannelEntered("second-" + Bridges[i], other);
                        server.Bridges.OnChannelEntered("second-" + Bridges[i], Callers[i]);
                        break;
                    case Clearing.QueueJoin:
                        server.Queues.OnCallerJoined("q-" + Callers[i], CallerNames[i], "5550100", 1);
                        break;
                    case Clearing.LaterLeave:
                        server.Channels.OnNewChannel(other, otherName, ChannelState.Up, context: "agents",
                            linkedId: Callers[i]);
                        server.Bridges.OnBridgeCreated("second-" + Bridges[i], "basic", "simple_bridge", null, null);
                        server.Bridges.OnChannelEntered("second-" + Bridges[i], other);
                        server.Bridges.OnChannelLeft("second-" + Bridges[i], other);
                        break;
                }
            }
        }

        private static string[] Ids(string prefix) => Enumerable.Range(0, Calls)
            .Select(i => prefix + i.ToString(CultureInfo.InvariantCulture)).ToArray();

        public int Marked() => _manager!.ActiveSessions.Count(static s => s.AwaitsStepAfterEmptyLeave);

        public void ArriveAndAnswerAll()
        {
            ArriveAll();
            for (var i = 0; i < Calls; i++)
                _server!.Channels.OnNewState(Callers[i], ChannelState.Up);
        }

        public void StepAll()
        {
            for (var i = 0; i < Calls; i++)
                _server!.Channels.OnNewExten(Callers[i], "from-trunk", "600", 3);
        }

        public void FreshSessions()
        {
            _sessions = new CallSession[Calls];
            for (var i = 0; i < Calls; i++)
                _sessions[i] = new CallSession(Callers[i], Callers[i], ServerId, CallDirection.Inbound);
        }

        /// <summary>Gives every fresh session one proof, as the open does: the first write of its episode state.</summary>
        public void ProveAllWithOneProof()
        {
            for (var i = 0; i < _sessions.Length; i++)
                _sessions[i].CallerCauseProof = _sharedProof;
        }

        /// <summary>As <see cref="ProveAllWithOneProof"/>, with a proof built for each session.</summary>
        public void ProveEachWithItsOwnProof()
        {
            for (var i = 0; i < _sessions.Length; i++)
                _sessions[i].CallerCauseProof = NewProof();
        }

        // These tests compare no reading, so the proof names no server.
        private static CallerCauseProof NewProof() => new(1, null!, Guid.Empty, 0, default, 0, 0, 0);

        private readonly CallerCauseProof _sharedProof = NewProof();

        /// <summary>
        /// One call arrives over the SDK's AMI connection; with <paramref name="thenMoveAReading"/>, a dial that names no
        /// caller and no known channel is reported after it, which the engine counts as a marker it could place on no call.
        /// </summary>
        public void ArriveFirst(bool thenMoveAReading)
        {
            Build(overAmiConnection: true);
            Arrive(0);
            if (thenMoveAReading)
                _server!.Channels.OnDialBeginReported(uniqueId: null, "nobody", "PJSIP/nobody");
        }

        public void ArriveSecond() => Arrive(1);

        public ProofReader ReaderOfTheProof() => new(_manager!, ServerId);

        public int ProvenCalls() => _manager!.ActiveSessions.Count(static s => s.CallerCauseProof is not null);

        public string States() => string.Join(",", _manager!.ActiveSessions.GroupBy(static s => s.State)
            .Select(static g => g.Key + ":" + g.Count().ToString(CultureInfo.InvariantCulture)));

        public void Dispose()
        {
            _manager?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _server?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _ami?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _manager = null;
            _server = null;
            _ami = null;
        }

        private void ArriveAll()
        {
            for (var i = 0; i < Calls; i++)
                Arrive(i);
        }

        private void Arrive(int call) => _server!.Channels.OnNewChannel(Callers[call], CallerNames[call],
            ChannelState.Ring, context: "from-trunk", linkedId: Callers[call]);

        private void ConnectAll()
        {
            for (var i = 0; i < Calls; i++)
            {
                var server = _server!;
                server.Channels.OnNewChannel(Agents[i], AgentNames[i], ChannelState.Down, context: "agents",
                    linkedId: Callers[i]);
                server.Channels.OnDialBegin(Callers[i], Agents[i], AgentNames[i], "agent");
                server.Channels.OnNewState(Agents[i], ChannelState.Up);
                server.Channels.OnDialEnd(Callers[i], "ANSWER");
                server.Channels.OnNewState(Callers[i], ChannelState.Up);
                server.Bridges.OnBridgeCreated(Bridges[i], "basic", "simple_bridge", null, null);
                server.Bridges.OnChannelEntered(Bridges[i], Agents[i]);
                server.Bridges.OnChannelEntered(Bridges[i], Callers[i]);
            }
        }
    }

    /// <summary>A store that keeps nothing, so a save costs the manager's call and nothing else.</summary>
    private sealed class KeepNothingStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }

    /// <summary>The socket factory of an <see cref="AmiConnection"/> these tests never connect.</summary>
    private sealed class NeverOpenedSocketFactory : ISocketConnectionFactory
    {
        public ISocketConnection Create() => throw new NotSupportedException("These tests never connect.");

        public ISocketConnection FromStream(Stream stream) => throw new NotSupportedException("These tests never connect.");
    }

    /// <summary>A connection that is never connected, names no AMI session and carries nothing.</summary>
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
