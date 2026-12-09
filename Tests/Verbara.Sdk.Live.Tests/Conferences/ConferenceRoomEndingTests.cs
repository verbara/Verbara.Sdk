using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Sdk.Live.Conferences;

namespace Verbara.Sdk.Live.Tests.Conferences;

/// <summary>
/// What the end of a room's lifetime leaves behind: the room a <c>UserLeft</c> handler receives when the conference ends
/// holds nobody; a channel the ended room still held, because its leave was missed, stays reachable in the room that
/// holds it now; and a room whose only participant was relieved is gone once its relief listing fails.
/// </summary>
/// <remarks>
/// The channel names and unique ids are those Asterisk 22.12.0 sent in the inbound relief of the
/// <c>conference-relief-cause</c> capture. A missed leave and a failed listing are shapes no capture holds, so the
/// manager is fed through its own entry points in the order each test composes.
/// </remarks>
public sealed class ConferenceRoomEndingTests
{
    private const string Room = "capture-room";
    private const string OtherRoom = "capture-room-2";
    private const string Anchor = "Local/anchor@capture-00000000;2";
    private const string AnchorUid = "1796429171.1";
    private const string Relieved = "PJSIP/loop-00000003";
    private const string RelievedUid = "1796429182.9";
    private const string Successor = "PJSIP/loop-00000005";
    private const string SuccessorUid = "1796429183.13";

    private readonly ConferenceManager _sut = new(NullLogger.Instance);

    [Fact]
    public void OnConferenceEnded_ShouldRaiseEveryUserLeftWithARoomThatHoldsNobody_WhenTheRoomHeldTwoParticipants()
    {
        _sut.OnUserJoined(Room, 1, Anchor, AnchorUid);
        _sut.OnUserJoined(Room, 2, Relieved, RelievedUid);
        var left = new List<string>();
        var counts = new List<int>();
        var held = new List<string[]>();
        _sut.UserLeft += (room, user) =>
        {
            left.Add(user.Channel);
            counts.Add(room.UserCount);
            held.Add([.. room.Users.Keys]);
        };

        _sut.OnConferenceEnded(Room);

        using var scope = new AssertionScope();
        left.Should().BeEquivalentTo([Anchor, Relieved], "each participant of the ended room leaves once");
        counts.Should().Equal([0, 0], "the room a handler receives no longer counts the participants that left with it");
        held.Should().AllSatisfy(users => users.Should().BeEmpty("nor lists them"));
        _sut.GetRoom(Room).Should().BeNull();
    }

    [Fact]
    public void OnConferenceEnded_ShouldKeepTheChannelReachableInTheRoomThatHoldsIt_WhenTheEndedRoomMissedItsLeave()
    {
        // The channel joins the second room with no leave from the first: Live missed that leave.
        _sut.OnUserJoined(Room, 1, Relieved, RelievedUid);
        _sut.OnUserJoined(OtherRoom, 1, Relieved, RelievedUid);

        _sut.OnConferenceEnded(Room);

        using var scope = new AssertionScope();
        _sut.GetRoom(OtherRoom)!.Users.Keys.Should().Equal([Relieved], "the other room still holds the channel");
        _sut.IndexMatchesTable().Should().BeTrue("the channel index still names the room that holds the channel");
        _sut.OnReliefSignature(Relieved, RelievedUid).Should().Be(OtherRoom,
            "a Hangup with Cause 0 for the channel finds the room that holds it, not the room that ended");
    }

    [Fact]
    public void FailReliefs_ShouldRemoveTheRoom_WhenTheRelievedParticipantWasTheOnlyOneInIt()
    {
        var left = new List<string>();
        _sut.UserLeft += (_, user) => left.Add($"{user.Channel} notObserved={user.LeaveNotObserved}");
        _sut.OnUserJoined(Room, 1, Relieved, RelievedUid);
        var room = _sut.GetRoom(Room);
        _sut.OnReliefSignature(Relieved, RelievedUid).Should().Be(Room);
        var heldWhilePending = _sut.GetRoom(Room);

        _sut.FailReliefs(Room);

        using var scope = new AssertionScope();
        heldWhilePending.Should().BeSameAs(room, "a room with a pending relief is held, empty, until the relief resolves");
        left.Should().Equal([$"{Relieved} notObserved=True"], "the failed listing resolves the relief as a leave not observed");
        _sut.GetRoom(Room).Should().BeNull("the relief resolved and the room holds nobody, so the room is gone");
        _sut.Rooms.Should().BeEmpty();
        _sut.OnUserJoined(Room, 1, Successor, SuccessorUid);
        _sut.GetRoom(Room).Should().NotBeSameAs(room, "a later join opens a new lifetime of the room");
    }
}
