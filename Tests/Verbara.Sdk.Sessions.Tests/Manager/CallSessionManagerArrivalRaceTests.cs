using FluentAssertions;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions.Manager;
using Verbara.Sdk.Tests.Shared.Sessions;

namespace Verbara.Sdk.Sessions.Tests.Manager;

/// <summary>
/// Two legs of one <c>linkedid</c> arriving together, where the first is stopped after writing its new call by
/// session id and before writing it by <c>linkedid</c>, and the second publishes its own call in that window. The
/// first then loses the <c>linkedid</c> claim: the call it built must leave every index it had already entered
/// (session id and channel id) and its leg must join the call that won, so no unannounced call is left behind.
/// </summary>
/// <remarks>
/// The window is opened with a <see cref="StepParker"/>, not a sleep. The second arrival's notification waits at most
/// 1 s for the parked one (Live's event outbox) and then runs alongside it, so each test takes about a second.
/// </remarks>
public sealed class CallSessionManagerArrivalRaceTests
{
    private const string Server = "a";
    private const string LinkedId = "race-L";
    private const string FirstLeg = "race-1";
    private const string SecondLeg = "race-2";

    [Fact]
    public async Task Arrival_ShouldLeaveNoCallOfItsOwnInAnyIndex_WhenAnotherArrivalPublishesItsLinkedIdFirst()
    {
        await using var rig = await ReleaseRig.StartAsync(Server);
        var channels = rig[Server].Server.Channels;
        using var parker = StepParker.Install(rig.Manager, HandlerStep.ArrivalHeldById, Server, FirstLeg);

        var first = ReleaseRig.OnThread(() => channels.OnNewChannel(FirstLeg, "PJSIP/trunk-race-1", ChannelState.Up,
            context: "from-trunk", linkedId: LinkedId));
        parker.WaitUntilParked(ReleaseRig.Bound);
        // Parked, the first arrival's call is held by session id only: no channel-id or linkedid entry names it yet.
        var loser = rig.Manager.ActiveSessions.Single(s => s.LinkedId == LinkedId);

        var second = ReleaseRig.OnThread(() => channels.OnNewChannel(SecondLeg, "PJSIP/trunk-race-2", ChannelState.Up,
            context: "from-trunk", linkedId: LinkedId));
        var secondReturned = ReleaseRig.Returns(second);
        var winner = rig.Manager.GetByLinkedId(Server, LinkedId);
        var whileParked = new
        {
            SecondReturned = secondReturned,
            WinnerIsAnotherCall = winner is not null && !ReferenceEquals(winner, loser),
            FirstStillParked = !first.IsCompleted,
        };

        parker.LetGo();
        var firstReturned = ReleaseRig.Returns(first);
        var indexes = rig.Manager.InspectIndexes();

        new
        {
            WhileParked = whileParked,
            FirstReturned = firstReturned,
            LoserById = rig.Manager.GetById(loser.SessionId) is not null,
            LoserInSessionIndex = indexes.Sessions.Any(e => ReferenceEquals(e.Value, loser)),
            LoserInChannelIndex = indexes.ChannelIds.Any(e => ReferenceEquals(e.Value, loser)),
            LoserInLinkedIdIndex = indexes.LinkedIds.Any(e => ReferenceEquals(e.Value, loser)),
            Active = rig.Manager.ActiveSessions.Count(s => s.LinkedId == LinkedId),
            FirstLegOwnedByWinner = ReferenceEquals(rig.Manager.GetByChannelId(FirstLeg), winner),
            SecondLegOwnedByWinner = ReferenceEquals(rig.Manager.GetByChannelId(SecondLeg), winner),
            WinnerLegs = winner?.Participants.Select(p => p.UniqueId).Order(StringComparer.Ordinal).ToArray(),
            LoserAnnounced = rig.KindsOf(loser.SessionId).Length,
            WinnerStarted = winner is null ? 0 : rig.KindsOf(winner.SessionId).Count(k => k == nameof(CallStartedEvent)),
        }.Should().BeEquivalentTo(
            new
            {
                WhileParked = new { SecondReturned = true, WinnerIsAnotherCall = true, FirstStillParked = true },
                FirstReturned = true,
                LoserById = false,
                LoserInSessionIndex = false,
                LoserInChannelIndex = false,
                LoserInLinkedIdIndex = false,
                Active = 1,
                FirstLegOwnedByWinner = true,
                SecondLegOwnedByWinner = true,
                WinnerLegs = new[] { FirstLeg, SecondLeg },
                LoserAnnounced = 0,
                WinnerStarted = 1,
            },
            "the arrival that lost the linkedid claim withdraws the call it built from the session-id and channel-id "
            + "indexes, never announces it, and its leg joins the call that won. " + rig.Describe());
        parker.Faults.Should().BeEmpty();
    }

    [Fact]
    public async Task GetByChannelId_ShouldNotReturnTheLosingCall_WhenItsArrivalIsStoppedBeforeLookingAgain()
    {
        // The arrival that lost the linkedid claim withdraws its channel-id entry before it returns, not on its next
        // look for the channel's owner: stopped between the two, no lookup of its channel finds the call it built,
        // which was never announced and is no longer held.
        await using var rig = await ReleaseRig.StartAsync(Server);
        var channels = rig[Server].Server.Channels;
        using var heldById = StepParker.Install(rig.Manager, HandlerStep.ArrivalHeldById, Server, FirstLeg);
        using var claimLost = StepParker.Install(rig.Manager, HandlerStep.ArrivalClaimLost, Server, FirstLeg);

        var first = ReleaseRig.OnThread(() => channels.OnNewChannel(FirstLeg, "PJSIP/trunk-race-1", ChannelState.Up,
            context: "from-trunk", linkedId: LinkedId));
        heldById.WaitUntilParked(ReleaseRig.Bound);
        var loser = rig.Manager.ActiveSessions.Single(s => s.LinkedId == LinkedId);

        var second = ReleaseRig.OnThread(() => channels.OnNewChannel(SecondLeg, "PJSIP/trunk-race-2", ChannelState.Up,
            context: "from-trunk", linkedId: LinkedId));
        var secondReturned = ReleaseRig.Returns(second);
        var winner = rig.Manager.GetByLinkedId(Server, LinkedId);

        heldById.LetGo();
        claimLost.WaitUntilParked(ReleaseRig.Bound);
        var indexes = rig.Manager.InspectIndexes();
        var inTheGap = new
        {
            FirstStillParked = !first.IsCompleted,
            FoundByChannelId = rig.Manager.GetByChannelId(FirstLeg)?.SessionId,
            FoundByScopedChannelId = rig.Manager.GetByChannelId(Server, FirstLeg)?.SessionId,
            LoserInChannelIndex = indexes.ChannelIds.Any(e => ReferenceEquals(e.Value, loser)),
            LoserById = rig.Manager.GetById(loser.SessionId) is not null,
        };

        claimLost.LetGo();
        var firstReturned = ReleaseRig.Returns(first);

        new
        {
            SecondReturned = secondReturned,
            WinnerIsAnotherCall = winner is not null && !ReferenceEquals(winner, loser),
            InTheGap = inTheGap,
            FirstReturned = firstReturned,
            FirstLegOwnedByWinner = ReferenceEquals(rig.Manager.GetByChannelId(FirstLeg), winner),
        }.Should().BeEquivalentTo(
            new
            {
                SecondReturned = true,
                WinnerIsAnotherCall = true,
                InTheGap = new
                {
                    FirstStillParked = true,
                    FoundByChannelId = default(string),
                    FoundByScopedChannelId = default(string),
                    LoserInChannelIndex = false,
                    LoserById = false,
                },
                FirstReturned = true,
                FirstLegOwnedByWinner = true,
            },
            "a lost linkedid claim takes its channel-id entry back before the arrival returns from the attempt, so no "
            + "lookup in between finds a call that was never announced. " + rig.Describe());
        heldById.Faults.Should().BeEmpty();
        claimLost.Faults.Should().BeEmpty();
    }

    [Fact]
    public async Task Arrival_ShouldLeaveOneCallForItsLinkedId_WhenNoOtherArrivalRacesIt()
    {
        // Control: the same two legs, one after the other. The first publishes and the second joins it, so the race
        // above is the only difference between the two tests.
        await using var rig = await ReleaseRig.StartAsync(Server);
        var channels = rig[Server].Server.Channels;

        channels.OnNewChannel(FirstLeg, "PJSIP/trunk-race-1", ChannelState.Up, context: "from-trunk", linkedId: LinkedId);
        var call = rig.Manager.GetByLinkedId(Server, LinkedId);
        channels.OnNewChannel(SecondLeg, "PJSIP/trunk-race-2", ChannelState.Up, context: "from-trunk", linkedId: LinkedId);
        var indexes = rig.Manager.InspectIndexes();

        new
        {
            Held = indexes.Sessions.Count(e => e.Value.LinkedId == LinkedId),
            FirstLegOwned = ReferenceEquals(rig.Manager.GetByChannelId(FirstLeg), call),
            SecondLegOwned = ReferenceEquals(rig.Manager.GetByChannelId(SecondLeg), call),
            Started = call is null ? 0 : rig.KindsOf(call.SessionId).Count(k => k == nameof(CallStartedEvent)),
        }.Should().BeEquivalentTo(new { Held = 1, FirstLegOwned = true, SecondLegOwned = true, Started = 1 },
            "two legs of one linkedid in sequence make one call holding both. " + rig.Describe());
    }
}
