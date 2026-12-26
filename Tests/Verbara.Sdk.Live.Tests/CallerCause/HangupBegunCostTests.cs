using System.Globalization;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// What the start of a channel's hang-up (<c>SoftHangupRequest</c>, <c>HangupRequest</c>, <c>HangupHandlerRun</c>) costs
/// once a session manager is attached, at the server's table entry point the dispatch switch calls. A channel no call
/// armed costs what it costs with no subscriber: nothing. A caller armed by its connected call's empty bridge leave pays
/// one queued notice, once per call, since the notice spends the arm. Bytes, not time: the per-thread allocation counter
/// is exact, so the figures hold on any machine.
/// </summary>
public sealed class HangupBegunCostTests
{
    private const string ServerId = "srv-1";
    private const int Calls = 1_000;

    // The armed caller's notice: one queued outbox entry, its drain's frame and the two execution-context copies the
    // drain's frame switch makes, 176 bytes on .NET 10 (the figure ChannelManagerAllocationTests bounds an observed
    // change by). Pinned exactly, so a closure or a boxed value added per notice reads red.
    private const long ArmedNoticeBytes = 176;

    private static readonly string[] Callers = Ids("1700000000");
    private static readonly string[] Agents = Ids("1700000001");

    [Fact]
    public async Task OnHangupBegun_ShouldCostNothing_WhenNoCallArmedTheChannelOrNoManagerListens()
    {
        await using var bare = NewServer();
        await using var attached = NewServer();
        await using var sessions = NewManager();
        sessions.AttachToServer(attached, ServerId);
        Preload(bare);
        Preload(attached);

        var readings = AllocationReadings.MeasureTogether(() => HangupsBegin(bare), () => HangupsBegin(attached));

        using var scope = new AssertionScope();
        sessions.ActiveSessions.Should().HaveCount(Calls, "the premise: every caller's call is open");
        readings[0].Should().Be(0, "with no listener the report changes nothing");
        readings[1].Should().Be(0, "a channel no call armed keeps the fact on the channel and queues nothing");
    }

    [Fact]
    public async Task OnHangupBegun_ShouldCostOneQueuedNoticePerCall_WhenTheCallersEmptyBridgeLeaveArmedIt()
    {
        var owned = new List<IAsyncDisposable>();
        VerbaraServer server = null!;
        CallSessionManager sessions = null!;
        var armedBefore = 0;

        try
        {
            var allocated = AllocationReadings.MeasureAfter(
                () =>
                {
                    server = NewServer();
                    sessions = NewManager();
                    owned.Add(sessions);
                    owned.Add(server);
                    sessions.AttachToServer(server, ServerId);
                    Preload(server);
                    ConnectAndLeave(server);
                    armedBefore = Armed(sessions);
                },
                () => HangupsBegin(server));

            using var scope = new AssertionScope();
            armedBefore.Should().Be(Calls, "the premise: every caller left its bridge empty and its call waits for its next step");
            Armed(sessions).Should().Be(0, "each notice reached the manager, which cleared its call's mark");
            sessions.ActiveSessions.Should().OnlyContain(s => s.State == CallSessionState.Connected,
                "the start of a hang-up is not the dialplan going on: no call is left alone");
            allocated.Should().Be(ArmedNoticeBytes * Calls,
                "an armed caller's hang-up start queues one notice and the manager's handler allocates nothing");
        }
        finally
        {
            foreach (var disposable in owned)
                await disposable.DisposeAsync();
        }
    }

    private static int Armed(CallSessionManager sessions) =>
        sessions.ActiveSessions.Count(s => s.AwaitsStepAfterEmptyLeave);

    private static void HangupsBegin(VerbaraServer server)
    {
        for (var i = 0; i < Calls; i++)
            server.Channels.OnHangupBegun(Callers[i]);
    }

    private static void ConnectAndLeave(VerbaraServer server)
    {
        for (var i = 0; i < Calls; i++)
        {
            var bridge = "bridge-" + Callers[i];
            server.Channels.OnNewChannel(Agents[i], "PJSIP/agent-" + Agents[i], ChannelState.Down, context: "agents",
                linkedId: Callers[i]);
            server.Channels.OnDialBegin(Callers[i], Agents[i], "PJSIP/agent-" + Agents[i], "agent");
            server.Channels.OnNewState(Agents[i], ChannelState.Up);
            server.Channels.OnDialEnd(Callers[i], "ANSWER");
            server.Channels.OnNewState(Callers[i], ChannelState.Up);
            server.Bridges.OnBridgeCreated(bridge, "basic", "simple_bridge", null, null);
            server.Bridges.OnChannelEntered(bridge, Agents[i]);
            server.Bridges.OnChannelEntered(bridge, Callers[i]);
            server.Bridges.OnChannelLeft(bridge, Agents[i]);
            server.Bridges.OnChannelLeft(bridge, Callers[i]);
        }
    }

    private static void Preload(VerbaraServer server)
    {
        for (var i = 0; i < Calls; i++)
            server.Channels.OnNewChannel(Callers[i], "PJSIP/trunk-" + Callers[i], ChannelState.Ring, context: "from-trunk",
                linkedId: Callers[i]);
    }

    private static string[] Ids(string prefix) => Enumerable.Range(0, Calls)
        .Select(i => prefix + "." + i.ToString(CultureInfo.InvariantCulture))
        .ToArray();

    private static VerbaraServer NewServer() =>
        new(Substitute.For<IAmiConnection>(), NullLogger<VerbaraServer>.Instance);

    private static CallSessionManager NewManager() =>
        new(Options.Create(new SessionOptions()), NullLogger<CallSessionManager>.Instance, new NullStore());

    private sealed class NullStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }
}
