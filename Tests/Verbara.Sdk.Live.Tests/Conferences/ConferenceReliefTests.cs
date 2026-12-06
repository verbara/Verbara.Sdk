using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Sdk.Live.Conferences;

namespace Verbara.Sdk.Live.Tests.Conferences;

/// <summary>
/// A participant relieved by an <c>INVITE</c> with <c>Replaces</c> sends no leave: its <c>Hangup</c> carries
/// <c>Cause: 0</c>, and its successor sends no join. The manager removes the relieved participant at that signature,
/// raises nothing until the room's listing is applied, and then announces the relief once: <c>UserReplaced</c> naming
/// both when exactly one relief and one new channel meet, <c>UserLeft</c> (not observed) when the listing shows no new
/// channel, and <c>UserReplaced</c> with no successor when reliefs or new channels cannot be told apart.
/// </summary>
/// <remarks>
/// The channel names and unique ids are those Asterisk 22.12.0 sent in the inbound relief of the
/// <c>conference-relief-cause</c> capture (the anchor, the relieved participant and its successor). The manager is fed
/// through its own entry points: two simultaneous reliefs, a refused listing and the races are shapes no capture holds,
/// so those tests compose the order of the calls themselves.
/// </remarks>
public sealed class ConferenceReliefTests
{
    private const string Room = "capture-room";
    private const string Anchor = "Local/anchor@capture-00000000;2";
    private const string AnchorUid = "1796429171.1";
    private const string Relieved = "PJSIP/loop-00000003";
    private const string RelievedUid = "1796429182.9";
    private const string Successor = "PJSIP/loop-00000005";
    private const string SuccessorUid = "1796429183.13";
    private const string Second = "PJSIP/loop-0000000c";
    private const string SecondUid = "1796429199.23";
    private const string OtherSuccessor = "PJSIP/loop-0000000f";
    private const string OtherSuccessorUid = "1796429199.28";

    private readonly ConferenceManager _sut = new(NullLogger.Instance);
    private readonly List<string> _events = [];
    private readonly List<(ConferenceRoom Room, ConferenceUser Relieved, ConferenceUser? Successor)> _replaced = [];

    public ConferenceReliefTests()
    {
        _sut.UserJoined += (_, u) => _events.Add($"joined {u.Channel}");
        _sut.UserLeft += (_, u) => _events.Add($"left {u.Channel} notObserved={u.LeaveNotObserved}");
        _sut.UserReplaced += (r, relieved, successor) =>
        {
            _replaced.Add((r, relieved, successor));
            _events.Add($"replaced {relieved.Channel} by {successor?.Channel ?? "(none)"}");
        };
    }

    private static ConferenceSnapshotParticipant Row(string channel, string uniqueId) => new(channel, uniqueId, false, false);

    private string[] Held() => _sut.GetRoom(Room)?.Users.Keys.Order(StringComparer.Ordinal).ToArray() ?? [];

    private ConferenceUser JoinAnchorAndRelieved()
    {
        _sut.OnUserJoined(Room, 0, Anchor, AnchorUid);
        _sut.OnUserJoined(Room, 0, Relieved, RelievedUid);
        _events.Clear();
        return _sut.GetRoom(Room)!.Users[Relieved];
    }

    private void JoinAnchorRelievedAndSecond()
    {
        _sut.OnUserJoined(Room, 0, Anchor, AnchorUid);
        _sut.OnUserJoined(Room, 0, Relieved, RelievedUid);
        _sut.OnUserJoined(Room, 0, Second, SecondUid);
        _events.Clear();
    }

    // The relief listing: a window opened after the signature, its rows applied as the server applies them.
    private void List(params ConferenceSnapshotParticipant[] rows)
    {
        using var window = _sut.OpenReliefWindow(Room);
        _sut.ResolveReliefs(window, Room, rows);
    }

    [Fact]
    public void OnReliefSignature_ShouldRemoveTheParticipantAsNotObservedAndRaiseNothing_WhenItsChannelAndUniqueIdMatch()
    {
        var relieved = JoinAnchorAndRelieved();

        var room = _sut.OnReliefSignature(Relieved, RelievedUid);

        using var scope = new AssertionScope();
        room.Should().Be(Room, "the signature names a held participant, so its room is to be listed");
        Held().Should().Equal([Anchor], "the relieved participant leaves the table at its signature");
        relieved.State.Should().Be(ConferenceUserState.Left);
        relieved.LeaveNotObserved.Should().BeTrue("Live removed it before observing any report of its leave");
        _events.Should().BeEmpty("nothing is announced before the room's listing tells a replacement from a leave");
        _sut.PendingReliefCount(Room).Should().Be(1);
        _sut.IndexMatchesTable().Should().BeTrue();
    }

    [Fact]
    public void OnReliefSignature_ShouldChangeNothing_WhenTheHeldParticipantCarriesAnotherUniqueId()
    {
        var held = JoinAnchorAndRelieved();

        var room = _sut.OnReliefSignature(Relieved, "1796429999.1");

        using var scope = new AssertionScope();
        room.Should().BeNull("the Hangup names another channel lifetime under the same name");
        Held().Should().Equal([Anchor, Relieved]);
        held.State.Should().Be(ConferenceUserState.Joined);
        _sut.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public void OnReliefSignature_ShouldMatchByChannelAlone_WhenTheParticipantWasHeldWithoutAUniqueId()
    {
        _sut.OnUserJoined(Room, 0, Anchor, AnchorUid);
        _sut.OnUserJoined(Room, 0, Relieved);

        var room = _sut.OnReliefSignature(Relieved, RelievedUid);

        room.Should().Be(Room, "a participant held with no unique id is matched by its channel name");
        Held().Should().Equal([Anchor]);
    }

    [Fact]
    public void OnReliefSignature_ShouldChangeNothing_WhenNoRoomHoldsTheChannel()
    {
        JoinAnchorAndRelieved();

        var room = _sut.OnReliefSignature("Local/replace@capture-00000003;1", "1796429183.10");

        room.Should().BeNull("a Cause: 0 Hangup of a channel that never joined a room is not a relief");
        Held().Should().Equal([Anchor, Relieved]);
        _sut.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public void OnReliefSignature_ShouldChangeNothing_WhenTheParticipantAlreadyLeft()
    {
        JoinAnchorAndRelieved();
        _sut.OnUserLeft(Room, Relieved);
        _events.Clear();

        var room = _sut.OnReliefSignature(Relieved, RelievedUid);

        room.Should().BeNull();
        _events.Should().BeEmpty();
        _sut.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public void ResolveReliefs_ShouldAnnounceOneReplacementNamingBoth_WhenOneReliefMeetsOneNewChannel()
    {
        var relieved = JoinAnchorAndRelieved();
        var room = _sut.GetRoom(Room)!;
        _sut.OnReliefSignature(Relieved, RelievedUid);

        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid));

        using var scope = new AssertionScope();
        _events.Should().Equal([$"replaced {Relieved} by {Successor}"],
            "a named relief raises UserReplaced instead of UserLeft and UserJoined");
        var (announcedRoom, announcedRelieved, successor) = _replaced.Should().ContainSingle().Subject;
        announcedRoom.Should().BeSameAs(room);
        announcedRelieved.Should().BeSameAs(relieved);
        relieved.LeaveNotObserved.Should().BeTrue();
        successor.Should().NotBeNull();
        successor!.Channel.Should().Be(Successor);
        successor.UniqueId.Should().Be(SuccessorUid, "the successor is admitted with its row's unique id");
        successor.State.Should().Be(ConferenceUserState.Joined);
        successor.LeaveNotObserved.Should().BeFalse();
        successor.Should().BeSameAs(room.Users[Successor]);
        Held().Should().Equal([Anchor, Successor]);
        _sut.PendingReliefCount(Room).Should().Be(0);
        _sut.IndexMatchesTable().Should().BeTrue();
    }

    [Fact]
    public void ResolveReliefs_ShouldKeepTheCountOfAConsumerThatCountsJoinsAndLeaves_WhenAReliefIsNamed()
    {
        var count = 0;
        _sut.UserJoined += (_, _) => count++;
        _sut.UserLeft += (_, _) => count--;
        _sut.OnUserJoined(Room, 0, Anchor, AnchorUid);
        _sut.OnUserJoined(Room, 0, Relieved, RelievedUid);

        _sut.OnReliefSignature(Relieved, RelievedUid);
        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid));

        count.Should().Be(_sut.GetRoom(Room)!.UserCount,
            "BREAKING: the relief raises UserReplaced instead of UserLeft and UserJoined, so the count stays right");
    }

    [Fact]
    public void ResolveReliefs_ShouldAnnounceALeaveNotObserved_WhenTheListingShowsNoNewChannel()
    {
        var relieved = JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);

        List(Row(Anchor, AnchorUid));

        using var scope = new AssertionScope();
        _events.Should().Equal([$"left {Relieved} notObserved=True"]);
        _replaced.Should().BeEmpty("no relief is announced without a successor");
        relieved.LeaveNotObserved.Should().BeTrue();
        Held().Should().Equal([Anchor]);
    }

    [Fact]
    public void ResolveReliefs_ShouldNameNoPair_WhenTwoReliefsArePendingInOneRoom()
    {
        // Two simultaneous reliefs in one room: a shape no capture holds.
        _sut.OnUserJoined(Room, 0, Anchor, AnchorUid);
        _sut.OnUserJoined(Room, 0, Relieved, RelievedUid);
        _sut.OnUserJoined(Room, 0, Second, SecondUid);
        _events.Clear();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        _sut.OnReliefSignature(Second, SecondUid);

        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid), Row(OtherSuccessor, OtherSuccessorUid));

        using var scope = new AssertionScope();
        _events.Should().BeEquivalentTo([$"replaced {Relieved} by (none)", $"replaced {Second} by (none)"],
            "no field pairs a successor with the participant it replaced, so no pair is named");
        Held().Should().Equal(new[] { Anchor, Successor, OtherSuccessor }.Order(StringComparer.Ordinal),
            "the new channels are admitted silently");
    }

    [Fact]
    public void ResolveReliefs_ShouldNameNoSuccessor_WhenOneReliefMeetsTwoNewChannels()
    {
        // One relief and two new channels in one listing: a shape no capture holds.
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);

        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid), Row(OtherSuccessor, OtherSuccessorUid));

        using var scope = new AssertionScope();
        _events.Should().Equal([$"replaced {Relieved} by (none)"]);
        Held().Should().Equal(new[] { Anchor, Successor, OtherSuccessor }.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ResolveReliefs_ShouldNotResolveALaterSignature_WhenItsWindowOpenedBeforeThatSignature()
    {
        JoinAnchorAndRelieved();
        using var early = _sut.OpenReliefWindow(Room);
        _sut.OnReliefSignature(Relieved, RelievedUid);

        _sut.ResolveReliefs(early, Room, [Row(Anchor, AnchorUid), Row(Successor, SuccessorUid)]);

        using var scope = new AssertionScope();
        _events.Should().BeEmpty("a listing requested before a signature cannot resolve it");
        _sut.PendingReliefCount(Room).Should().Be(1);
        Held().Should().Equal([Anchor], "and admits nothing from its rows");
    }

    [Fact]
    public void ResolveReliefs_ShouldNameNoPairAndAdmitNothingAtTheFirstListing_WhenASecondReliefIsSignedDuringIt()
    {
        // A second relief signed while the first relief's listing was read: a shape no capture holds.
        JoinAnchorRelievedAndSecond();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        using (var first = _sut.OpenReliefWindow(Room))
        {
            _sut.OnReliefSignature(Second, SecondUid);
            _sut.ResolveReliefs(first, Room, [Row(Anchor, AnchorUid), Row(Successor, SuccessorUid)]);
        }

        var eventsAfterFirst = _events.ToArray();
        var heldAfterFirst = Held();
        var pendingAfterFirst = _sut.PendingReliefCount(Room);
        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid), Row(OtherSuccessor, OtherSuccessorUid));

        using var scope = new AssertionScope();
        eventsAfterFirst.Should().BeEmpty("a listing during which another relief of the room was signed resolves nothing");
        heldAfterFirst.Should().Equal([Anchor], "and admits nothing");
        pendingAfterFirst.Should().Be(2, "both reliefs wait for a listing requested after both signatures");
        _events.Should().BeEquivalentTo([$"replaced {Relieved} by (none)", $"replaced {Second} by (none)"],
            "two reliefs were pending as the later listing completed, so no pair is named");
        Held().Should().Equal(new[] { Anchor, Successor, OtherSuccessor }.Order(StringComparer.Ordinal),
            "the later listing admits both new channels silently");
        _sut.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public void ResolveReliefs_ShouldAnnounceBothReliefsWithNoSuccessor_WhenTheListingAfterAnOverlapShowsOneNewChannel()
    {
        // A second relief signed while the first relief's listing was read, then one new channel: a shape no capture holds.
        JoinAnchorRelievedAndSecond();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        using (var first = _sut.OpenReliefWindow(Room))
        {
            _sut.OnReliefSignature(Second, SecondUid);
            _sut.ResolveReliefs(first, Room, [Row(Anchor, AnchorUid), Row(Successor, SuccessorUid)]);
        }

        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid));

        using var scope = new AssertionScope();
        _events.Should().BeEquivalentTo([$"replaced {Relieved} by (none)", $"replaced {Second} by (none)"],
            "one new channel cannot be told to succeed either of two pending reliefs");
        Held().Should().Equal(new[] { Anchor, Successor }.Order(StringComparer.Ordinal));
        _sut.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public void ResolveReliefs_ShouldAnnounceALeaveNotObserved_WhenAReloadAdmittedTheSuccessorAfterTheSignature()
    {
        // A reload that raced ahead of the relief listing: a shape no capture holds.
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        using (var reload = _sut.OpenSnapshotWindow())
            _sut.ReconcileWithSnapshot(reload, [Room], new Dictionary<string, IReadOnlyList<ConferenceSnapshotParticipant>>
            {
                [Room] = [Row(Anchor, AnchorUid), Row(Successor, SuccessorUid)],
            }, removeOmitted: true);

        using (var first = _sut.OpenReliefWindow(Room))
            _sut.ResolveReliefs(first, Room, [Row(Anchor, AnchorUid), Row(Successor, SuccessorUid)], lastListing: false);
        var eventsAfterFirst = _events.ToArray();
        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid));

        using var scope = new AssertionScope();
        eventsAfterFirst.Should().BeEmpty("a held channel is never new, so the first listing shows no new channel");
        _events.Should().Equal([$"left {Relieved} notObserved=True"],
            "a successor the reload admitted first is held, so neither listing shows a new channel");
        _replaced.Should().BeEmpty();
        Held().Should().Equal([Anchor, Successor], "the reload's admission stays");
        _sut.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public void OnUserLeft_ShouldRaiseNothing_WhenItNamesARelievedParticipantPendingOrAnnounced()
    {
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);

        _sut.OnUserLeft(Room, Relieved);
        _events.Should().BeEmpty("the relieved participant is no longer held while its relief is pending");
        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid));
        _events.Clear();
        _sut.OnUserLeft(Room, Relieved);

        _events.Should().BeEmpty("a late leave after the announcement raises nothing either");
        Held().Should().Equal([Anchor, Successor]);
    }

    [Fact]
    public void OnUserJoined_ShouldKeepOneSuccessorAndRaiseNothing_WhenTheAnnouncedSuccessorAlsoSendsAJoin()
    {
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid));
        var announced = _sut.GetRoom(Room)!.Users[Successor];
        _events.Clear();

        _sut.OnUserJoined(Room, 0, Successor, SuccessorUid);

        using var scope = new AssertionScope();
        _events.Should().BeEmpty("UserReplaced already announced the successor");
        _sut.GetRoom(Room)!.Users[Successor].Should().BeSameAs(announced);
        Held().Should().Equal([Anchor, Successor]);
    }

    [Fact]
    public void ResolveReliefs_ShouldAnnounceTheReliefAsALeave_WhenTheSuccessorsJoinArrivedBeforeTheListing()
    {
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        using var window = _sut.OpenReliefWindow(Room);
        _sut.OnUserJoined(Room, 0, Successor, SuccessorUid);

        _sut.ResolveReliefs(window, Room, [Row(Anchor, AnchorUid), Row(Successor, SuccessorUid)]);

        using var scope = new AssertionScope();
        _events.Should().Equal([$"joined {Successor}", $"left {Relieved} notObserved=True"],
            "the join was observed, so the row is not a new channel and no pair is announced");
        _replaced.Should().BeEmpty();
        Held().Should().Equal([Anchor, Successor]);
    }

    [Fact]
    public void ResolveReliefs_ShouldNotBringBackTheSuccessor_WhenItLeftWhileTheListingTravelled()
    {
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        using var window = _sut.OpenReliefWindow(Room);
        _sut.OnUserLeft(Room, Successor);

        _sut.ResolveReliefs(window, Room, [Row(Anchor, AnchorUid), Row(Successor, SuccessorUid)]);

        using var scope = new AssertionScope();
        Held().Should().Equal([Anchor], "a row cannot bring back a channel whose leave was handled during the read");
        _events.Should().Equal([$"left {Relieved} notObserved=True"]);
    }

    [Fact]
    public void ResolveReliefs_ShouldNotReadmitTheRelievedParticipant_WhenTheListingStillReportsIt()
    {
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);

        List(Row(Anchor, AnchorUid), Row(Relieved, RelievedUid), Row(Successor, SuccessorUid));

        using var scope = new AssertionScope();
        Held().Should().Equal([Anchor, Successor], "the signature removed the relieved channel; no row brings it back");
        _events.Should().Equal([$"replaced {Relieved} by {Successor}"]);
    }

    [Fact]
    public void FailReliefs_ShouldAnnounceALeaveNotObserved_WhenTheListingDidNotComplete()
    {
        // A refused or cut-short listing: a shape no capture holds.
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        using var window = _sut.OpenReliefWindow(Room);

        _sut.FailReliefs(Room);

        using var scope = new AssertionScope();
        _events.Should().Equal([$"left {Relieved} notObserved=True"]);
        Held().Should().Equal([Anchor]);
        _sut.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public void FailReliefs_ShouldAnnounceEveryPendingReliefAsALeave_WhenASecondReliefWasSignedDuringTheFailedListing()
    {
        // A second relief signed while a listing that then failed was in flight: a shape no capture holds.
        JoinAnchorRelievedAndSecond();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        using var window = _sut.OpenReliefWindow(Room);
        _sut.OnReliefSignature(Second, SecondUid);

        _sut.FailReliefs(Room);

        using var scope = new AssertionScope();
        _events.Should().BeEquivalentTo([$"left {Relieved} notObserved=True", $"left {Second} notObserved=True"],
            "a listing that did not complete resolves every relief pending in the room, whenever it was signed");
        _sut.PendingReliefCount(Room).Should().Be(0);
        Held().Should().Equal([Anchor]);
    }

    [Fact]
    public void ResolveReliefs_ShouldAdmitNothing_WhenNoReliefIsPendingInTheRoom()
    {
        // A relief listing whose reliefs were already resolved (by a failed listing or the room's end): a shape no
        // capture holds.
        _sut.OnUserJoined(Room, 0, Anchor, AnchorUid);
        _events.Clear();

        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid));

        using var scope = new AssertionScope();
        Held().Should().Equal([Anchor], "a relief listing with no relief pending in its room admits no row");
        _events.Should().BeEmpty();
        _sut.IndexMatchesTable().Should().BeTrue();
    }

    [Fact]
    public void OnConferenceEnded_ShouldAnnounceThePendingReliefOnceAndAdmitNothing_WhenTheRoomEndsBeforeTheRows()
    {
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        using var window = _sut.OpenReliefWindow(Room);

        _sut.OnConferenceEnded(Room);
        _sut.ResolveReliefs(window, Room, [Row(Anchor, AnchorUid), Row(Successor, SuccessorUid)]);

        using var scope = new AssertionScope();
        _events.Should().BeEquivalentTo([$"left {Anchor} notObserved=False", $"left {Relieved} notObserved=True"]);
        _events.Count(e => e.Contains(Relieved, StringComparison.Ordinal)).Should().Be(1);
        _sut.GetRoom(Room).Should().BeNull("the room's end removes it and nothing is admitted from the rows");
        _sut.IndexMatchesTable().Should().BeTrue();
    }

    [Fact]
    public void Clear_ShouldDropPendingReliefsWithoutAnnouncingThem()
    {
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        using var window = _sut.OpenReliefWindow(Room);

        _sut.Clear();
        _sut.ResolveReliefs(window, Room, []);
        _sut.FailReliefs(Room);

        using var scope = new AssertionScope();
        _events.Should().BeEmpty("Clear raises nothing, and drops the reliefs it would otherwise owe");
        _sut.PendingReliefCount(Room).Should().Be(0);
        _sut.IndexMatchesTable().Should().BeTrue();
    }

    [Fact]
    public void OnReliefSignature_ShouldHoldTheSameRoomInstance_WhenItRemovesTheRoomsLastParticipant()
    {
        _sut.OnUserJoined(Room, 0, Relieved, RelievedUid);
        var room = _sut.GetRoom(Room)!;

        _sut.OnReliefSignature(Relieved, RelievedUid);
        var held = _sut.GetRoom(Room);
        List(Row(Successor, SuccessorUid));

        using var scope = new AssertionScope();
        held.Should().BeSameAs(room, "a room with a pending relief is held, empty, until the relief resolves");
        _sut.GetRoom(Room).Should().BeSameAs(room, "the successor is admitted into the same instance");
        room.Users.Keys.Should().Equal([Successor]);
    }

    [Fact]
    public void OnUserLeft_ShouldKeepTheRoomInstance_WhenTheLastHeldParticipantLeavesWhileAReliefIsPending()
    {
        var room = JoinAnchorAndRelievedRoom();
        _sut.OnReliefSignature(Relieved, RelievedUid);

        _sut.OnUserLeft(Room, Anchor);
        var held = _sut.GetRoom(Room);
        List(Row(Successor, SuccessorUid));

        using var scope = new AssertionScope();
        held.Should().BeSameAs(room, "an empty room with a pending relief is held until the relief resolves");
        _sut.GetRoom(Room).Should().BeSameAs(room);
        room.Users.Keys.Should().Equal([Successor]);
        _replaced.Should().ContainSingle().Which.Room.Should().BeSameAs(room);
    }

    [Fact]
    public void ReconcileWithSnapshot_ShouldKeepTheRoomInstance_WhenAReloadEmptiesARoomWhoseReliefIsPending()
    {
        var room = JoinAnchorAndRelievedRoom();
        _sut.OnReliefSignature(Relieved, RelievedUid);

        using (var reload = _sut.OpenSnapshotWindow())
            _sut.ReconcileWithSnapshot(reload, [], new Dictionary<string, IReadOnlyList<ConferenceSnapshotParticipant>>(),
                removeOmitted: true);

        using var scope = new AssertionScope();
        _sut.GetRoom(Room).Should().BeSameAs(room, "the pending relief holds the room, empty, across the reload");
        _sut.PendingReliefCount(Room).Should().Be(1);
    }

    private ConferenceRoom JoinAnchorAndRelievedRoom()
    {
        JoinAnchorAndRelieved();
        return _sut.GetRoom(Room)!;
    }

    [Fact]
    public void ResolveReliefs_ShouldRemoveTheOnePersonRoom_WhenItsListingShowsNoParticipant()
    {
        _sut.OnUserJoined(Room, 0, Relieved, RelievedUid);
        _events.Clear();
        _sut.OnReliefSignature(Relieved, RelievedUid);

        List();

        using var scope = new AssertionScope();
        _events.Should().Equal([$"left {Relieved} notObserved=True"]);
        _sut.GetRoom(Room).Should().BeNull("the room is removed once its last relief resolves with the room still empty");
    }

    [Fact]
    public void ResolveReliefs_ShouldHoldTheEmptyRoomAndRaiseNothingUntilTheSecondListing_WhenAOnePersonRoomsListingsShowNoParticipant()
    {
        _sut.OnUserJoined(Room, 0, Relieved, RelievedUid);
        var room = _sut.GetRoom(Room)!;
        _events.Clear();
        _sut.OnReliefSignature(Relieved, RelievedUid);

        using (var first = _sut.OpenReliefWindow(Room))
            _sut.ResolveReliefs(first, Room, [], lastListing: false);
        var heldAfterFirst = _sut.GetRoom(Room);
        var usersAfterFirst = room.UserCount;
        var eventsAfterFirst = _events.ToArray();
        var pendingAfterFirst = _sut.PendingReliefCount(Room);
        using (var second = _sut.OpenReliefWindow(Room))
            _sut.ResolveReliefs(second, Room, [], lastListing: true);

        using var scope = new AssertionScope();
        heldAfterFirst.Should().BeSameAs(room, "a first empty listing resolves nothing, so the room stays held, as the same instance");
        usersAfterFirst.Should().Be(0);
        eventsAfterFirst.Should().BeEmpty("nothing is raised between the two listings");
        pendingAfterFirst.Should().Be(1);
        _events.Should().Equal([$"left {Relieved} notObserved=True"], "the second empty listing resolves the relief as a leave");
        _sut.GetRoom(Room).Should().BeNull("and the room, still empty, is removed");
    }

    [Fact]
    public void ReconcileWithSnapshot_ShouldNotBringBackTheRelievedParticipant_WhenTheReloadReadItBeforeTheSignature()
    {
        // A reload whose listing was read before the relief: a shape no capture holds.
        JoinAnchorAndRelieved();
        using (var reload = _sut.OpenSnapshotWindow())
        {
            _sut.OnReliefSignature(Relieved, RelievedUid);
            _sut.ReconcileWithSnapshot(reload, [Room], new Dictionary<string, IReadOnlyList<ConferenceSnapshotParticipant>>
            {
                [Room] = [Row(Anchor, AnchorUid), Row(Relieved, RelievedUid)],
            }, removeOmitted: true);
        }

        using var scope = new AssertionScope();
        Held().Should().Equal([Anchor],
            "a row the reload read before the signature does not bring back the participant the signature removed");
        _events.Should().BeEmpty();
        _sut.PendingReliefCount(Room).Should().Be(1);
        _sut.IndexMatchesTable().Should().BeTrue();
    }

    [Fact]
    public void ResolveReliefs_ShouldAnnounceEachReliefWithNoSuccessor_WhenTwoReliefsMeetOneNewChannel()
    {
        // Two simultaneous reliefs and a single new channel in one listing: a shape no capture holds.
        _sut.OnUserJoined(Room, 0, Anchor, AnchorUid);
        _sut.OnUserJoined(Room, 0, Relieved, RelievedUid);
        _sut.OnUserJoined(Room, 0, Second, SecondUid);
        _events.Clear();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        _sut.OnReliefSignature(Second, SecondUid);

        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid));

        using var scope = new AssertionScope();
        _events.Should().BeEquivalentTo([$"replaced {Relieved} by (none)", $"replaced {Second} by (none)"],
            "each relieved participant is announced exactly once, and one channel cannot be told to succeed either");
        Held().Should().Equal(new[] { Anchor, Successor }.Order(StringComparer.Ordinal));
        _sut.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public void ResolveReliefs_ShouldAnnounceEachReliefAsALeaveNotObserved_WhenTwoReliefsMeetTwoListingsWithNoNewChannel()
    {
        // Two simultaneous reliefs whose listings both show only the participant already held: a shape no capture holds.
        JoinAnchorRelievedAndSecond();
        _sut.OnReliefSignature(Relieved, RelievedUid);
        _sut.OnReliefSignature(Second, SecondUid);

        ReliefOutcome first;
        using (var window = _sut.OpenReliefWindow(Room))
            first = _sut.ResolveReliefs(window, Room, [Row(Anchor, AnchorUid)], lastListing: false);
        var eventsAfterFirst = _events.ToArray();
        var pendingAfterFirst = _sut.PendingReliefCount(Room);
        ReliefOutcome second;
        using (var window = _sut.OpenReliefWindow(Room))
            second = _sut.ResolveReliefs(window, Room, [Row(Anchor, AnchorUid)], lastListing: true);

        using var scope = new AssertionScope();
        first.Should().Be(ReliefOutcome.NoNewChannel, "a first listing with no new channel asks to be listed once more");
        eventsAfterFirst.Should().BeEmpty("nothing is announced before the second listing");
        pendingAfterFirst.Should().Be(2);
        second.Should().Be(ReliefOutcome.Resolved);
        _events.Should().BeEquivalentTo([$"left {Relieved} notObserved=True", $"left {Second} notObserved=True"],
            "with no new channel, however many reliefs are pending, each resolves as a leave not observed");
        _replaced.Should().BeEmpty("an unpaired replacement needs at least one new channel");
        Held().Should().Equal([Anchor]);
        _sut.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public void ResolveReliefs_ShouldNameTheSuccessor_WhenTheRoomWasFilledByAReloadBeforeTheSignature()
    {
        // The table a startup or reconnect reload leaves: every participant admitted by a listing, none by a join.
        using (var reload = _sut.OpenSnapshotWindow())
        {
            _sut.ReconcileWithSnapshot(reload, [Room], new Dictionary<string, IReadOnlyList<ConferenceSnapshotParticipant>>
            {
                [Room] = [Row(Anchor, AnchorUid), Row(Relieved, RelievedUid)],
            }, removeOmitted: true);
        }

        _events.Clear();
        _sut.OnReliefSignature(Relieved, RelievedUid);

        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid));

        using var scope = new AssertionScope();
        _events.Should().Equal([$"replaced {Relieved} by {Successor}"],
            "a participant a reload admitted before the signature is not a new channel for it");
        Held().Should().Equal([Anchor, Successor]);
    }

    [Fact]
    public void ResolveReliefs_ShouldLeaveTheReliefPendingAndRaiseNothing_WhenAFirstListingShowsNoNewChannel()
    {
        JoinAnchorAndRelieved();
        _sut.OnReliefSignature(Relieved, RelievedUid);

        ReliefOutcome first;
        using (var window = _sut.OpenReliefWindow(Room))
            first = _sut.ResolveReliefs(window, Room, [Row(Anchor, AnchorUid)], lastListing: false);
        var pendingAfterFirst = _sut.PendingReliefCount(Room);
        var eventsAfterFirst = _events.ToArray();
        ReliefOutcome second;
        using (var window = _sut.OpenReliefWindow(Room))
            second = _sut.ResolveReliefs(window, Room, [Row(Anchor, AnchorUid), Row(Successor, SuccessorUid)], lastListing: false);

        using var scope = new AssertionScope();
        first.Should().Be(ReliefOutcome.NoNewChannel, "a first listing with no new channel asks to be listed once more");
        pendingAfterFirst.Should().Be(1);
        eventsAfterFirst.Should().BeEmpty("nothing is announced before the second listing");
        second.Should().Be(ReliefOutcome.Resolved);
        _events.Should().Equal([$"replaced {Relieved} by {Successor}"],
            "the successor the second listing shows is the relief's, as if the first listing had shown it");
        _sut.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public void OnReliefSignature_ShouldReachTheParticipantAnotherRoomStillHolds_WhenItsChannelLeftTheRoomOfItsLatestJoin()
    {
        // A channel held in two rooms at once, its leave from the first one missed: a shape no capture holds.
        const string FirstRoom = "first-room";
        _sut.OnUserJoined(FirstRoom, 0, Relieved, RelievedUid);
        _sut.OnUserJoined(Room, 0, Anchor, AnchorUid);
        _sut.OnUserJoined(Room, 0, Relieved, RelievedUid);
        _sut.OnUserLeft(Room, Relieved);
        var indexAfterLeave = _sut.IndexMatchesTable();

        var room = _sut.OnReliefSignature(Relieved, RelievedUid);

        using var scope = new AssertionScope();
        indexAfterLeave.Should().BeTrue("the index still names the room that holds the channel");
        room.Should().Be(FirstRoom, "the participant the first room still holds is reachable by its Cause: 0 Hangup");
        _sut.GetRoom(FirstRoom)?.Users.ContainsKey(Relieved).Should().NotBe(true);
        _sut.IndexMatchesTable().Should().BeTrue();
    }

    [Fact]
    public void IndexMatchesTable_ShouldHold_AfterEveryKindOfTableChange()
    {
        var steps = new List<(string Step, bool Matches)>();
        void Check(string step) => steps.Add((step, _sut.IndexMatchesTable()));

        _sut.OnUserJoined(Room, 0, Anchor, AnchorUid); Check("join");
        _sut.OnUserJoined(Room, 0, Relieved, RelievedUid); Check("join 2");
        _sut.OnUserJoined("other", 0, Second, SecondUid); Check("join other room");
        _sut.OnUserJoined(Room, 0, Relieved, "1796429999.1"); Check("replacing join");
        _sut.OnReliefSignature(Relieved, "1796429999.1"); Check("signature");
        List(Row(Anchor, AnchorUid), Row(Successor, SuccessorUid)); Check("relief listing");
        _sut.OnUserLeft(Room, Successor); Check("leave");
        using (var reload = _sut.OpenSnapshotWindow())
            _sut.ReconcileWithSnapshot(reload, [Room], new Dictionary<string, IReadOnlyList<ConferenceSnapshotParticipant>>
            {
                [Room] = [Row(OtherSuccessor, OtherSuccessorUid)],
            }, removeOmitted: true);
        Check("reconciliation");
        _sut.OnConferenceEnded(Room); Check("end");
        _sut.Clear(); Check("clear");

        steps.Where(s => !s.Matches).Select(s => s.Step).Should().BeEmpty(
            "the channel index equals the table after every operation that changes it");
    }
}
