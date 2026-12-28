using System.Globalization;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Channels;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using Verbara.Sdk.Tests.Shared.Threading;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The ask for a channel's next dialplan step, against a report of that channel on another thread. Live's own contract
/// first (each arm ends refused, noticed once or withdrawn, whatever the order), then the session engine's use of it:
/// the call that armed its caller hears the notice even when it is raised before the bridge leave's handler returns.
/// </summary>
/// <remarks>
/// Two threads meet at each channel in turn; which one is first is left to them, and what the tests check holds for both
/// orders, so a pass never depends on the interleaving. A defect shows as a count that does not add up.
/// </remarks>
public sealed class StepNoticeRaceTests
{
    private const int Rounds = 20_000;
    private const int Calls = 3_000;
    private const string ServerId = "srv-1";
    private static readonly TimeSpan RaceFor = TimeSpan.FromSeconds(2);

    [Fact]
    public void Arm_ShouldBeRefusedOrNoticedOnce_WhenTheHangupBeginsOnAnotherThread()
    {
        var (table, ids, steps, hangups) = Table();
        var armed = new bool[Rounds];

        InPairs(Rounds, i => armed[i] = table.ArmDialplanStepNotice(ids[i]), i => table.OnHangupBegun(ids[i]));

        using var scope = new AssertionScope();
        Enumerable.Range(0, Rounds).Count(i => hangups[i] != (armed[i] ? 1 : 0)).Should().Be(0,
            "an arm that succeeded is told of the hang-up once, and one that was refused is not");
        ids.Count(id => table.ArmDialplanStepNotice(id)).Should().Be(0, "the hang-up stays begun whatever it raced with");
        steps.Sum().Should().Be(0);
    }

    [Fact]
    public void Disarm_ShouldLeaveNoArmBehindAndKeepTheHangup_WhenTheHangupBeginsOnAnotherThread()
    {
        var (table, ids, steps, hangups) = Table();
        foreach (var id in ids)
            table.ArmDialplanStepNotice(id).Should().BeTrue("premise");

        InPairs(Rounds, i => table.DisarmDialplanStepNotice(ids[i]), i => table.OnHangupBegun(ids[i]));
        foreach (var id in ids)
            table.OnNewExten(id, "ctx", "100", 2);

        using var scope = new AssertionScope();
        hangups.Max().Should().BeLessThanOrEqualTo(1, "an arm is noticed at most once");
        steps.Sum().Should().Be(0, "a withdrawn or spent arm notices no later step");
        ids.Count(id => !table.HasHangupBegun(id)).Should().Be(0, "a withdrawal never undoes the hang-up's fact");
    }

    [Fact]
    public void Disarm_ShouldLeaveNoArmBehind_WhenAStepArrivesOnAnotherThread()
    {
        var (table, ids, steps, hangups) = Table();
        foreach (var id in ids)
            table.ArmDialplanStepNotice(id).Should().BeTrue("premise");

        InPairs(Rounds, i => table.DisarmDialplanStepNotice(ids[i]), i => table.OnNewExten(ids[i], "ctx", "100", 2));
        var raced = steps.ToArray();
        foreach (var id in ids)
        {
            table.OnNewExten(id, "ctx", "100", 3);
            table.OnHangupBegun(id);
        }

        using var scope = new AssertionScope();
        raced.Max().Should().BeLessThanOrEqualTo(1, "an arm is noticed at most once");
        steps.Should().Equal(raced, "a withdrawn or spent arm notices no later step");
        hangups.Sum().Should().Be(0, "nor a later hang-up");
    }

    [Fact]
    public void Arm_ShouldBeNoticedOnceByAStep_WhenAStepArrivesOnAnotherThread()
    {
        var (table, ids, steps, hangups) = Table();
        var armed = new bool[Rounds];

        InPairs(Rounds, i => armed[i] = table.ArmDialplanStepNotice(ids[i]), i => table.OnNewExten(ids[i], "ctx", "100", 2));
        foreach (var id in ids)
            table.OnNewExten(id, "ctx", "100", 3);

        using var scope = new AssertionScope();
        armed.Should().OnlyContain(a => a, "no hang-up began");
        steps.Should().OnlyContain(n => n == 1, "the raced step or the one after it spends the arm, never both");
        hangups.Sum().Should().Be(0);
    }

    [Fact]
    public void Arm_ShouldNeverBeRefused_WhenStepsOfTheSameChannelKeepTakingItOffOnAnotherThread()
    {
        // One channel, armed over and over while its steps spend the arm: the arm meets a changed word and tries again.
        var (table, ids, steps, hangups) = Table();
        var stop = false;
        var taken = 0;
        var stepping = TestThread.Start(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                table.OnNewExten(ids[0], "ctx", "100", 2);
                Interlocked.Increment(ref taken);
            }
        });
        // fence-allow: LOOP-DRIVER — both threads run before the arms are counted
        SpinWait.SpinUntil(() => Volatile.Read(ref taken) > 0, CallerCauseRig.Bound).Should().BeTrue("premise: the steps run");

        var refused = 0;
        var armed = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // fence-allow: LOOP-DRIVER — bounds how long the arms race the steps; what is checked holds however many ran
        while (clock.Elapsed < RaceFor)
        {
            if (table.ArmDialplanStepNotice(ids[0]))
                armed++;
            else
                refused++;
        }

        Volatile.Write(ref stop, true);
        TestThread.JoinAll([stepping]);

        using var scope = new AssertionScope();
        refused.Should().Be(0, "no hang-up began");
        armed.Should().BeGreaterThan(0);
        steps[0].Should().BeInRange(1, armed, "each notice spends one arm");
        hangups.Sum().Should().Be(0);
    }

    [Fact]
    public async Task BridgeLeave_ShouldLeaveNoCallWaiting_WhenTheCallersHangupBeginsOnAnotherThread()
    {
        await using var server = new VerbaraServer(Substitute.For<IAmiConnection>(), NullLogger<VerbaraServer>.Instance);
        await using var sessions = Connected(server, out var callers);

        InPairs(Calls, i => server.Bridges.OnChannelLeft(BridgeOf(i), callers[i]), i => server.Channels.OnHangupBegun(callers[i]));

        sessions.ActiveSessions.Count(s => s.AwaitsStepAfterEmptyLeave).Should().Be(0,
            "each call was refused its wait or told that the hang-up began");
    }

    [Fact]
    public async Task BridgeLeave_ShouldEndWithTheCallLeftAlone_WhenTheCallersStepArrivesOnAnotherThread()
    {
        await using var server = new VerbaraServer(Substitute.For<IAmiConnection>(), NullLogger<VerbaraServer>.Instance);
        await using var sessions = Connected(server, out var callers);

        InPairs(Calls, i => server.Bridges.OnChannelLeft(BridgeOf(i), callers[i]),
            i => server.Channels.OnNewExten(callers[i], "from-trunk", "600", 2));
        // A step that came before the leave left nothing; the next one follows it for every call.
        foreach (var caller in callers)
            server.Channels.OnNewExten(caller, "from-trunk", "600", 3);

        sessions.ActiveSessions.Count(s => s.State != CallSessionState.LeftAlone).Should().Be(0,
            "the raced step or the one after it leaves each call alone: a notice raised while the leave is handled is not lost");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BridgeLeave_ShouldNotLoseTheNotice_WhenItIsRaisedTheMomentTheArmIsSet(bool hangup)
    {
        // The report is delivered on its own thread while the leave is between the arm and its end: its handler either
        // returned, having read no mark, or waits for the call's lock.
        await using var rig = await CallerCauseRig.StartAsync();
        await SyntheticCall.ArriveAsync(rig, "c-1");
        await SyntheticCall.ConnectAsync(rig, "c-1", "a-1");
        await SyntheticCall.LeaveBridgeAsync(rig, "c-1", "a-1");
        var call = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, "c-1")!;
        TestThread? report = null;
        rig.Manager.StepHook = (step, _, _) =>
        {
            if (step is not HandlerStep.EmptyLeaveArmed)
                return;
            report = TestThread.Start(() =>
            {
                if (hangup)
                    rig.Server.Channels.OnHangupBegun("c-1");
                else
                    rig.Server.Channels.OnNewExten("c-1", "from-trunk", "600", 2);
            });
            // fence-allow: LOOP-DRIVER — waits for the report's handler to return or to block on the call's lock, the two states told apart below
            SpinWait.SpinUntil(() => !report.IsAlive || report.ThreadState.HasFlag(ThreadState.WaitSleepJoin), CallerCauseRig.Bound);
        };

        rig.Server.Bridges.OnChannelLeft(SyntheticCall.Bridge("c-1"), "c-1");

        report.Should().NotBeNull("premise: the leave asked for the notice");
        report!.Join(CallerCauseRig.Bound).Should().BeTrue("premise: the report's handler ends");
        using var scope = new AssertionScope();
        call.AwaitsStepAfterEmptyLeave.Should().BeFalse("the call was told of the report that spent its arm");
        call.State.Should().Be(hangup ? CallSessionState.Connected : CallSessionState.LeftAlone);
    }

    /// <summary>
    /// Runs the two actions of each round on two threads that start the round together. On a starved machine each meeting
    /// costs a time slice, so the rounds left after <see cref="RaceFor"/> run one action after the other: what the tests
    /// check holds for them too.
    /// </summary>
    private static void InPairs(int rounds, Action<int> first, Action<int> second)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var raced = 0;
        var over = false;
        using var barrier = new Barrier(2, _ =>
        {
            over = raced == rounds || clock.Elapsed > RaceFor;
            if (!over)
                raced++;
        });
        void Run(Action<int> action)
        {
            for (var i = 0; ; i++)
            {
                if (!barrier.SignalAndWait(CallerCauseRig.Bound))
                    throw new TimeoutException("the other thread did not reach the round");
                if (over)
                    return;
                action(i);
            }
        }

        TestThread.JoinAll([TestThread.Start(() => Run(first)), TestThread.Start(() => Run(second))]);
        raced.Should().BeGreaterThan(0, "premise: the two threads met");
        for (var i = raced; i < rounds; i++)
        {
            first(i);
            second(i);
        }
    }

    private static (ChannelManager Table, string[] Ids, int[] Steps, int[] Hangups) Table()
    {
        var table = new ChannelManager(NullLogger.Instance);
        var ids = Enumerable.Range(0, Rounds).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
        var steps = new int[Rounds];
        var hangups = new int[Rounds];
        foreach (var id in ids)
            table.OnNewChannel(id, "PJSIP/" + id, ChannelState.Up);
        table.DialplanStepNoticed += c => Interlocked.Increment(ref steps[int.Parse(c.UniqueId, CultureInfo.InvariantCulture)]);
        table.HangupBegunNoticed += c => Interlocked.Increment(ref hangups[int.Parse(c.UniqueId, CultureInfo.InvariantCulture)]);
        return (table, ids, steps, hangups);
    }

    private static string BridgeOf(int call) => "bridge-" + call.ToString(CultureInfo.InvariantCulture);

    /// <summary>A manager on <paramref name="server"/> with connected calls, each caller alone in its bridge.</summary>
    private static CallSessionManager Connected(VerbaraServer server, out string[] callers)
    {
        var sessions = new CallSessionManager(Options.Create(new SessionOptions()), NullLogger<CallSessionManager>.Instance,
            new Verbara.Sdk.Sessions.Internal.InMemorySessionStore());
        sessions.AttachToServer(server, ServerId);
        callers = new string[Calls];
        for (var i = 0; i < Calls; i++)
        {
            var caller = callers[i] = "1700000000." + i.ToString(CultureInfo.InvariantCulture);
            var agent = "1700000001." + i.ToString(CultureInfo.InvariantCulture);
            server.Channels.OnNewChannel(caller, "PJSIP/trunk-" + caller, ChannelState.Ring, context: "from-trunk", linkedId: caller);
            server.Channels.OnNewChannel(agent, "PJSIP/agent-" + agent, ChannelState.Down, context: "agents", linkedId: caller);
            server.Channels.OnDialBegin(caller, agent, "PJSIP/agent-" + agent, "agent");
            server.Channels.OnDialEnd(caller, "ANSWER");
            server.Bridges.OnBridgeCreated(BridgeOf(i), "basic", "simple_bridge", null, null);
            server.Bridges.OnChannelEntered(BridgeOf(i), agent);
            server.Bridges.OnChannelEntered(BridgeOf(i), caller);
            server.Bridges.OnChannelLeft(BridgeOf(i), agent);
        }

        // The table's own ask, for the first step of the server: spent here, so each step below answers its caller's arm only.
        server.Channels.OnNewExten("1700000001.0", "agents", "s", 1);
        sessions.ActiveSessions.Should().HaveCount(Calls).And.OnlyContain(s => s.State == CallSessionState.Connected, "premise");
        return sessions;
    }
}
