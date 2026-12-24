using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Sessions.Tests.Harness;
using static Verbara.Sdk.Sessions.Tests.Manager.WrapUpFrames;

namespace Verbara.Sdk.Sessions.Tests.Manager;

/// <summary>
/// A held channel that hangs up while its call goes on: its hold ends at its hang-up, since Asterisk sends no end of hold
/// for it, and the call's hold time counts only to there. The call keeps its state.
/// </summary>
/// <remarks>
/// Synthetic frames over <see cref="WrapUpRig"/>. The recorded attended-transfer captures show the shape on the wire (the
/// transferer's <c>Hold</c>, no <c>Unhold</c>, its <c>Hangup</c>, the call going on); those replays live with the transfer
/// tests. The hold clock reads the wall clock: each test moves the first hold's start back by <see cref="HeldBefore"/>
/// under the session's lock, so a clock that kept running past the hang-up reads more than the time to it.
/// </remarks>
[Collection(SessionSubscriberFaultsGroup.Name)]
public sealed class CallSessionManagerHeldHangupTests
{
    private const string Caller = "h1";
    private const string AgentLeg = "h1-a";
    private const string ThirdLeg = "h1-x";
    private const string Member = "PJSIP/agent1";
    private const string Agent = "1001";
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

    /// <summary>Puts <paramref name="uniqueId"/> on hold and moves the hold clock's start <see cref="HeldBefore"/> back.</summary>
    private static DateTimeOffset HoldSinceBefore(WrapUpRig rig, string uniqueId)
    {
        rig.Deliver(Hold(uniqueId));
        var session = rig.Session(Caller);
        lock (session.SyncRoot)
        {
            session._holdStartedAt.Should().NotBeNull("premise: the hold started the hold clock");
            var startedAt = session._holdStartedAt!.Value - HeldBefore;
            session._holdStartedAt = startedAt;
            return startedAt;
        }
    }

    private static void AgentHangsUp(WrapUpRig rig)
    {
        rig.Deliver(BridgeLeave(Bridge(Caller), AgentLeg));
        rig.Deliver(Hangup(AgentLeg));
    }

    private static void SpinPast(DateTimeOffset instant)
    {
        var spin = new SpinWait();
        while (DateTimeOffset.UtcNow <= instant)
            spin.SpinOnce();
    }

    private static int Resumed(WrapUpRig rig) => rig.Events.OfType<CallResumedEvent>().Count();

    [Fact]
    public async Task HoldTime_ShouldStopAtTheHeldChannelsHangup_WhenTheCallGoesOn()
    {
        await using var rig = await ConnectedAsync();
        var session = rig.Session(Caller);
        var holdStart = HoldSinceBefore(rig, AgentLeg);

        AgentHangsUp(rig);
        var hungUpBy = DateTimeOffset.UtcNow;
        var atHangup = session.HoldTime;
        SpinPast(hungUpBy);
        var later = session.HoldTime;

        using (new AssertionScope())
        {
            session.CompletedAt.Should().BeNull("premise: the caller's channel is still up, so the call goes on");
            session._holdStartedAt.Should().BeNull("the held channel hung up, so its hold is over");
            atHangup.Should().BeGreaterThanOrEqualTo(HeldBefore);
            atHangup.Should().BeLessThanOrEqualTo(hungUpBy - holdStart, "the hold ends at the hang-up");
            later.Should().Be(atHangup, "the hold time no longer grows while the call goes on");
            session.State.Should().Be(CallSessionState.OnHold, "the call keeps its state");
            Resumed(rig).Should().Be(0, "the hang-up of a held channel announces no resume");
        }

        rig.Deliver(BridgeLeave(Bridge(Caller), Caller));
        rig.Deliver(Hangup(Caller));

        using var scope = new AssertionScope();
        session.CompletedAt.Should().NotBeNull("premise: the call ended");
        session.HoldTime.Should().Be(atHangup, "the ending adds nothing to a hold that already ended");
    }

    /// <summary>
    /// A hang-up never resumes a call, even where two parties still talk: in a bridge of three whose holder hangs up, the
    /// caller and the third party share the bridge, and the call stays on hold, its hold clock stopped at the hang-up, until
    /// a held channel's end of hold, the next connection report, a left-alone entry or the ending.
    /// </summary>
    [Fact]
    public async Task HoldersHangup_ShouldLeaveTheCallOnHoldWithNoResume_WhenTwoOtherPartiesStillShareItsBridge()
    {
        await using var rig = await ConnectedAsync();
        rig.Deliver(NewChannel(ThirdLeg, "PJSIP/third-" + ThirdLeg, "Up", Caller));
        rig.Deliver(BridgeEnter(Bridge(Caller), ThirdLeg));
        var session = rig.Session(Caller);
        HoldSinceBefore(rig, AgentLeg);
        var eventsBefore = rig.Events.Count;

        AgentHangsUp(rig);
        var atHangup = session.HoldTime;
        SpinPast(DateTimeOffset.UtcNow);

        using var scope = new AssertionScope();
        session.CompletedAt.Should().BeNull("premise: the caller and the third party go on");
        session.State.Should().Be(CallSessionState.OnHold, "a hang-up never resumes a call");
        Resumed(rig).Should().Be(0);
        rig.Events.Count.Should().Be(eventsBefore, "the holder's hang-up publishes nothing");
        session._holdStartedAt.Should().BeNull("the holder's hold ended at its hang-up");
        session.HoldTime.Should().Be(atHangup, "the hold clock stays stopped while the call stays on hold");
        session.Events.Should().NotContain(e => e.Type == CallSessionEventType.Unhold);
    }

    [Fact]
    public async Task HoldTime_ShouldKeepRunning_WhenOneOfTwoHeldChannelsHangsUp()
    {
        await using var rig = await ConnectedAsync();
        var session = rig.Session(Caller);
        HoldSinceBefore(rig, Caller);
        rig.Deliver(Hold(AgentLeg));

        AgentHangsUp(rig);
        var first = session.HoldTime;
        SpinPast(DateTimeOffset.UtcNow);

        using var scope = new AssertionScope();
        session._holdStartedAt.Should().NotBeNull("the caller's channel is still held");
        session.IsHeldChannel(Caller).Should().BeTrue();
        session.IsHeldChannel(AgentLeg).Should().BeFalse("the agent's hold ended at its hang-up");
        session.HoldTime.Should().BeGreaterThan(first, "the caller's hold still runs");
        session.State.Should().Be(CallSessionState.OnHold);
    }

    [Fact]
    public async Task HoldTime_ShouldKeepRunning_WhenAChannelThatIsNotHeldHangsUp()
    {
        await using var rig = await ConnectedAsync();
        rig.Deliver(NewChannel(ThirdLeg, "PJSIP/third-" + ThirdLeg, "Down", Caller));
        var session = rig.Session(Caller);
        HoldSinceBefore(rig, Caller);

        rig.Deliver(Hangup(ThirdLeg));
        var first = session.HoldTime;
        SpinPast(DateTimeOffset.UtcNow);

        using var scope = new AssertionScope();
        session.CompletedAt.Should().BeNull("premise: the call goes on");
        session.IsHeldChannel(Caller).Should().BeTrue("only the held channel's own hang-up ends its hold");
        session.HoldTime.Should().BeGreaterThan(first);
    }

    [Fact]
    public async Task HoldTime_ShouldKeepRunning_WhenTheRunningHoldNamesNoChannel()
    {
        await using var rig = await ConnectedAsync();
        var session = rig.Session(Caller);
        rig.Deliver(Hold(AgentLeg));
        lock (session.SyncRoot)
        {
            // Written: the hold as a record that names no held channel restores it.
            session.EndHold();
            session.StartHold(null);
            session.HeldChannels.Should().BeNull("premise: the held channels are not known");
        }

        AgentHangsUp(rig);
        var first = session.HoldTime;
        SpinPast(DateTimeOffset.UtcNow);

        using var scope = new AssertionScope();
        session.CompletedAt.Should().BeNull("premise: the call goes on");
        session._holdStartedAt.Should().NotBeNull("a hold whose channels are not known is ended only by an end of hold or the ending");
        session.HoldTime.Should().BeGreaterThan(first);
    }

    [Fact]
    public async Task Hold_ShouldCountAgainWithoutAnnouncing_WhenACallStillOnHoldIsHeldAfterItsHeldChannelHungUp()
    {
        await using var rig = await ConnectedAsync();
        var session = rig.Session(Caller);
        HoldSinceBefore(rig, AgentLeg);
        AgentHangsUp(rig);
        var atHangup = session.HoldTime;

        rig.Deliver(Hold(Caller));
        var heldAgainBy = DateTimeOffset.UtcNow;
        SpinPast(heldAgainBy);

        using var scope = new AssertionScope();
        session._holdStartedAt.Should().NotBeNull("the new hold runs the clock again");
        session.IsHeldChannel(Caller).Should().BeTrue();
        session.HoldTime.Should().BeGreaterThan(atHangup, "the new hold adds to what the first counted");
        session.State.Should().Be(CallSessionState.OnHold);
        rig.Events.OfType<CallHeldEvent>().Should().ContainSingle("the call was already on hold; the new hold announces nothing");
    }

    /// <summary>
    /// An end of hold from a channel that was never held, once the held channel's hang-up stopped the hold clock: a third
    /// channel of the call, or the caller's own channel, whose unhold is the shape Asterisk reports for a channel as it
    /// enters a bridge with no hold before it. Neither ends a hold, so the call stays on hold and publishes nothing.
    /// </summary>
    [Theory]
    [InlineData(ThirdLeg)]
    [InlineData(Caller)]
    public async Task Unhold_ShouldLeaveTheCallOnHold_WhenTheChannelItNamesWasNeverHeldAfterTheHeldChannelHungUp(
        string neverHeld)
    {
        await using var rig = await ConnectedAsync();
        rig.Deliver(NewChannel(ThirdLeg, "PJSIP/third-" + ThirdLeg, "Up", Caller));
        var session = rig.Session(Caller);
        HoldSinceBefore(rig, AgentLeg);
        AgentHangsUp(rig);
        session._holdStartedAt.Should().BeNull("premise: the held channel's hang-up stopped the hold clock");
        var atHangup = session.HoldTime;
        var eventsBefore = rig.Events.Count;

        rig.Deliver(Unhold(neverHeld));

        using var scope = new AssertionScope();
        session.CompletedAt.Should().BeNull("premise: the call goes on");
        session.State.Should().Be(CallSessionState.OnHold, "an unhold of a channel that was never held ends no hold");
        Resumed(rig).Should().Be(0);
        rig.Events.Count.Should().Be(eventsBefore, "the unhold publishes nothing");
        session.HoldTime.Should().Be(atHangup, "the stopped hold clock stays stopped");
        session.Events.Should().NotContain(e => e.Type == CallSessionEventType.Unhold);
    }

    [Fact]
    public async Task Unhold_ShouldResumeTheCall_WhenTheChannelHeldAgainAfterTheHeldChannelHungUpEndsItsHold()
    {
        await using var rig = await ConnectedAsync();
        var session = rig.Session(Caller);
        HoldSinceBefore(rig, AgentLeg);
        AgentHangsUp(rig);
        rig.Deliver(Hold(Caller));

        rig.Deliver(Unhold(Caller));

        using var scope = new AssertionScope();
        session.State.Should().Be(CallSessionState.Connected, "the end of hold of the channel held now resumes the call");
        Resumed(rig).Should().Be(1);
        session._holdStartedAt.Should().BeNull();
    }
}
