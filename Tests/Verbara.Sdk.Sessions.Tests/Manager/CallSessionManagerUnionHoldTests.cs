using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Sessions.Tests.Harness;
using static Verbara.Sdk.Sessions.Tests.Manager.WrapUpFrames;

namespace Verbara.Sdk.Sessions.Tests.Manager;

/// <summary>
/// Two channels of one connected call on hold at once: the call's hold time is the union of the two holds, and the call
/// stays on hold until the last held channel's end of hold, with one call-resumed event then.
/// </summary>
/// <remarks>
/// Synthetic frames over <see cref="WrapUpRig"/>, in the order the recorded overlapping-hold captures show for the two holds
/// (the caller's <c>Hold</c>, then the agent's, before any <c>Unhold</c>); no capture holds an <c>Unhold</c> of either,
/// so both orders of the two ends of hold are synthetic. The hold clock reads the wall clock: each test moves the first
/// hold's start back by <see cref="HeldBefore"/> under the session's lock, so a clock the second hold restarted, or the
/// first end of hold stopped, reads less than that.
/// </remarks>
[Collection(SessionSubscriberFaultsGroup.Name)]
public sealed class CallSessionManagerUnionHoldTests
{
    private const string Caller = "u1";
    private const string AgentLeg = "u1-a";
    private const string Member = "PJSIP/agent1";
    private const string Agent = "1001";
    private const string NotHeldLeg = "u1-x";
    private static readonly TimeSpan HeldBefore = TimeSpan.FromSeconds(10);

    private static HoldEvent Hold(string uniqueId) => new() { EventType = "Hold", UniqueId = uniqueId };

    private static UnholdEvent Unhold(string uniqueId) => new() { EventType = "Unhold", UniqueId = uniqueId };

    private static async Task<WrapUpRig> ConnectedAsync()
    {
        var rig = await WrapUpRig.StartAsync(new FakeTimeProvider(DateTimeOffset.UtcNow));
        rig.Deliver(NamedAgentCallConnected(Caller, AgentLeg, Member, Agent));
        rig.Session(Caller).State.Should().Be(CallSessionState.Connected, "premise: the call is connected");
        return rig;
    }

    /// <summary>Puts the caller's channel on hold and moves that hold's start <see cref="HeldBefore"/> back.</summary>
    private static DateTimeOffset HoldCallerSinceBefore(WrapUpRig rig)
    {
        rig.Deliver(Hold(Caller));
        var session = rig.Session(Caller);
        lock (session.SyncRoot)
        {
            session._holdStartedAt.Should().NotBeNull("premise: the caller's hold started the hold clock");
            var startedAt = session._holdStartedAt!.Value - HeldBefore;
            session._holdStartedAt = startedAt;
            return startedAt;
        }
    }

    private static int Resumed(WrapUpRig rig) => rig.Events.OfType<CallResumedEvent>().Count();

    private static int Held(WrapUpRig rig) => rig.Events.OfType<CallHeldEvent>().Count();

    public static TheoryData<string, string> BothOrders => new()
    {
        { Caller, AgentLeg },
        { AgentLeg, Caller },
    };

    [Theory]
    [MemberData(nameof(BothOrders))]
    public async Task Unhold_ShouldResumeTheCallOnlyAtTheLastHeldChannel_WhenTwoHoldsOverlap(string firstBack, string lastBack)
    {
        await using var rig = await ConnectedAsync();
        var session = rig.Session(Caller);
        var firstHoldStart = HoldCallerSinceBefore(rig);
        rig.Deliver(Hold(AgentLeg));

        rig.Deliver(Unhold(firstBack));
        var stateAfterFirst = session.State;
        var resumedAfterFirst = Resumed(rig);
        var holdAfterFirst = session.HoldTime;

        rig.Deliver(Unhold(lastBack));
        var resumedAt = DateTimeOffset.UtcNow;
        var holdAtResume = session.HoldTime;
        var spin = new SpinWait();
        while (DateTimeOffset.UtcNow <= resumedAt)
            spin.SpinOnce();

        using var scope = new AssertionScope();
        Held(rig).Should().Be(1, "the second channel's hold neither restarts the call's hold nor announces it again");
        stateAfterFirst.Should().Be(CallSessionState.OnHold, "another channel of the call is still held");
        resumedAfterFirst.Should().Be(0, "an end of hold while another channel is still held publishes nothing");
        holdAfterFirst.Should().BeGreaterThanOrEqualTo(HeldBefore,
            "the hold clock runs from the first hold, and the first end of hold does not stop it");
        session.State.Should().Be(CallSessionState.Connected, "the last held channel's end of hold resumes the call");
        Resumed(rig).Should().Be(1, "exactly one call-resumed event, at the last end of hold");
        holdAtResume.Should().BeGreaterThanOrEqualTo(holdAfterFirst, "the union runs to the last end of hold");
        holdAtResume.Should().BeLessThanOrEqualTo(resumedAt - firstHoldStart);
        session.HoldTime.Should().Be(holdAtResume, "no channel is held any more, so the hold time no longer grows");
    }

    [Fact]
    public async Task Unhold_ShouldEndNothing_WhenTheChannelItNamesIsNotHeld()
    {
        await using var rig = await ConnectedAsync();
        var session = rig.Session(Caller);
        HoldCallerSinceBefore(rig);

        rig.Deliver(Unhold(AgentLeg));
        var first = session.HoldTime;
        var spin = new SpinWait();
        var readAt = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow <= readAt)
            spin.SpinOnce();

        using var scope = new AssertionScope();
        session.State.Should().Be(CallSessionState.OnHold, "the caller's channel is still held");
        Resumed(rig).Should().Be(0);
        first.Should().BeGreaterThanOrEqualTo(HeldBefore);
        session.HoldTime.Should().BeGreaterThan(first, "the caller's hold still runs");
    }

    [Fact]
    public async Task HoldTime_ShouldRunFromTheFirstHoldToTheEnding_WhenTheCallEndsWithTwoHoldsRunning()
    {
        await using var rig = await ConnectedAsync();
        var session = rig.Session(Caller);
        var firstHoldStart = HoldCallerSinceBefore(rig);
        rig.Deliver(Hold(AgentLeg));

        rig.Deliver(NamedAgentCallEnds(Caller, AgentLeg));
        var completedAt = session.CompletedAt;
        var atTheEnding = session.HoldTime;
        var spin = new SpinWait();
        while (completedAt is { } c && DateTimeOffset.UtcNow <= c)
            spin.SpinOnce();

        using var scope = new AssertionScope();
        completedAt.Should().NotBeNull("premise: the call ended");
        atTheEnding.Should().Be(completedAt!.Value - firstHoldStart, "the union runs from the first hold to the ending");
        session.HoldTime.Should().Be(atTheEnding, "the ending stopped every running hold");
        Resumed(rig).Should().Be(0);
    }

    [Fact]
    public async Task Unhold_ShouldStopTheHoldOnlyAtTheHeldChannel_WhenTheHeldCallLeftOnHoldMeanwhile()
    {
        await using var rig = await ConnectedAsync();
        var session = rig.Session(Caller);
        HoldCallerSinceBefore(rig);
        lock (session.SyncRoot)
            session.TryTransition(CallSessionState.Transferring).Should().BeTrue("premise: a held call may transfer");

        rig.Deliver(Unhold(NotHeldLeg));
        rig.Deliver(Unhold(AgentLeg));
        var running = session._holdStartedAt;
        rig.Deliver(Unhold(Caller));

        using var scope = new AssertionScope();
        running.Should().NotBeNull("the end of hold of channels that are not held stops nothing");
        session._holdStartedAt.Should().BeNull("the held channel's own end of hold stops the clock");
        session.State.Should().Be(CallSessionState.Transferring);
        Resumed(rig).Should().Be(0);
        session.HoldTime.Should().BeGreaterThanOrEqualTo(HeldBefore);
    }
}
