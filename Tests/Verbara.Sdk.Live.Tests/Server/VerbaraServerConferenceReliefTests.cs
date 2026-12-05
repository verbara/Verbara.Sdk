using System.Collections.Concurrent;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Live.Tests.Harness;

namespace Verbara.Sdk.Live.Tests.Server;

/// <summary>
/// The relief listing over a real AMI connection, for the shapes no capture holds: a <c>Hangup</c> whose cause is not
/// <c>0</c> or is missing, a refused listing, a second signature while a listing is in flight (answered, refused, or
/// followed by a listing that shows no new channel), and a session that ends before the listing is answered. The frames are composed with the headers Asterisk sends (<see cref="AsteriskFrames"/>);
/// the channel names and unique ids are those of the <c>conference-relief-cause</c> capture of Asterisk 22.12.0.
/// </summary>
public sealed class VerbaraServerConferenceReliefTests
{
    private const string Room = "capture-room";
    private const string RoomBridge = "c9a1d3f0-0000-4000-8000-00000000c0f1";
    private const string StateLoaded = "[LIVE] State loaded";
    private static readonly Leg Anchor = new("Local/anchor@capture-00000000;2", "1796429171.1");
    private static readonly Leg Relieved = new("PJSIP/loop-00000003", "1796429182.9");
    private static readonly Leg Successor = new("PJSIP/loop-00000005", "1796429183.13");
    private static readonly Leg SecondRelieved = new("PJSIP/loop-0000000c", "1796429199.23");
    private static readonly Leg SecondSuccessor = new("PJSIP/loop-0000000f", "1796429199.28");

    [Fact]
    public async Task Hangup_ShouldAskNoListingAndKeepTheParticipant_WhenItsCauseIsSixteenOrMissing()
    {
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved);
        var seen = Watch(run);

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 16));
        var withoutCause = AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId)
            .Where(h => h.Key is not ("Cause" or "Cause-txt")).ToArray();
        await peer.SendEventAsync("Hangup", withoutCause);
        await DispatchedAsync(run, peer, "after-hangups");

        using var scope = new AssertionScope();
        Held(run).Should().Equal(new[] { Anchor.Channel, Relieved.Channel }.Order(StringComparer.Ordinal),
            "a Hangup whose cause is not 0, or that carries none, removes no participant");
        peer.ConfbridgeListRequests.Should().BeEmpty("and asks for no listing");
        seen.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Hangup_ShouldAnnounceALeaveNotObserved_WhenAsteriskRefusesTheReliefListing()
    {
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved);
        var seen = Watch(run);
        peer.ConferenceListing = ConferenceListing.PermissionDenied;

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await DispatchedAsync(run, peer, "after-signature");
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        peer.ConfbridgeListRequests.Select(r => r.Conference).Should().Equal([Room]);
        seen.Events.Should().Equal([$"left {Relieved.Channel} notObserved=True"],
            "a listing that did not complete still leaves the relieved participant out, announced once");
        Held(run).Should().Equal([Anchor.Channel]);
    }

    [Fact]
    public async Task Hangup_ShouldNameNoPairAndAdmitNothingFromTheFirstAnswer_WhenASecondSignatureArrivesWhileTheFirstListingIsInFlight()
    {
        // A second relief signed while the first relief's listing is in flight: a shape no capture holds.
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new BootingAsterisk
        {
            BootedAtLogin = true,
            AnsweredAfter = new Dictionary<string, Task> { ["ConfbridgeList"] = answer.Task },
        };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved, SecondRelieved);
        var seen = Watch(run);
        peer.Rooms = [new ListedRoom(Room, [Listed(Anchor), Listed(Successor)])];
        string[]? heldAtSecondListing = null;
        var taken = 0;
        peer.ConfbridgeListTaken = async (actionId, conference) =>
        {
            if (Interlocked.Increment(ref taken) == 2)
            {
                heldAtSecondListing = Held(run);
                peer.Rooms = [new ListedRoom(Room, [Listed(Anchor), Listed(Successor), Listed(SecondSuccessor)])];
            }

            await peer.AnswerConfbridgeListNowAsync(actionId, conference);
        };

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await peer.AskedAtLeast("ConfbridgeList", 1).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(SecondRelieved.UniqueId, SecondRelieved.Channel, SecondRelieved.UniqueId, cause: 0));
        await DispatchedAsync(run, peer, "after-second-signature");
        var askedBeforeRelease = peer.Asked("ConfbridgeList");
        answer.TrySetResult();
        await peer.AskedAtLeast("ConfbridgeList", 2).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        askedBeforeRelease.Should().Be(1, "one listing per room is in flight at a time");
        peer.ConfbridgeListRequests.Select(r => r.Conference).Should().Equal([Room, Room],
            "a listing during which a second relief was signed resolves nothing, and the one asked after both resolves both");
        heldAtSecondListing.Should().Equal([Anchor.Channel], "the first answer admitted nothing");
        seen.Events.Should().BeEquivalentTo([$"replaced {Relieved.Channel} by (none)", $"replaced {SecondRelieved.Channel} by (none)"],
            "two reliefs were pending as the second listing completed, so no pair is named");
        Held(run).Should().Equal(new[] { Anchor.Channel, Successor.Channel, SecondSuccessor.Channel }.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Hangup_ShouldAnnounceBothReliefsAsLeavesAndListOnce_WhenASecondSignatureArrivesWhileTheRefusedListingIsInFlight()
    {
        // A second relief signed while the first relief's listing is in flight, and that listing refused: a shape no
        // capture holds. The refusal resolves both reliefs as leaves, whenever each was signed; the second is not left
        // for another listing, which could give it the first relief's successor.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved, SecondRelieved);
        var seen = Watch(run);
        peer.Rooms = [new ListedRoom(Room, [Listed(Anchor), Listed(Successor)])];
        var taken = 0;
        peer.ConfbridgeListTaken = async (actionId, conference) =>
        {
            if (Interlocked.Increment(ref taken) == 1)
            {
                await release.Task.WaitAsync(Run.Bound);
                peer.ConferenceListing = ConferenceListing.PermissionDenied;
                await peer.AnswerConfbridgeListNowAsync(actionId, conference);
                peer.ConferenceListing = ConferenceListing.Listed;
                return;
            }

            await peer.AnswerConfbridgeListNowAsync(actionId, conference);
        };

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await peer.AskedAtLeast("ConfbridgeList", 1).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(SecondRelieved.UniqueId, SecondRelieved.Channel, SecondRelieved.UniqueId, cause: 0));
        await DispatchedAsync(run, peer, "after-second-signature");
        release.TrySetResult();
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        await DispatchedAsync(run, peer, "settled");
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        seen.Events.Should().Equal([$"left {Relieved.Channel} notObserved=True", $"left {SecondRelieved.Channel} notObserved=True"],
            "a refused listing resolves every relief pending in the room as a leave, the one signed during it included");
        seen.Events.Should().NotContain(e => e.StartsWith("replaced ", StringComparison.Ordinal));
        run.Server.Conferences.PendingReliefCount(Room).Should().Be(0, "nothing is left pending for another listing");
        peer.ConfbridgeListRequests.Select(r => r.Conference).Should().Equal([Room],
            "with nothing pending once the refused listing resolved, the room is not listed again");
        Held(run).Should().Equal([Anchor.Channel]);
    }

    [Fact]
    public async Task Hangup_ShouldListTheRoomTwiceMoreAfterTheOverlap_WhenTheListingAfterItShowsNoNewChannel()
    {
        // A second relief signed while the first relief's listing is in flight, then a listing that shows no new channel:
        // a shape no capture holds. The listing after the overlap is a first listing, so the room is listed once more
        // before the reliefs may resolve as leaves; here that third listing shows both successors.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved, SecondRelieved);
        var seen = Watch(run);
        peer.Rooms = [new ListedRoom(Room, [Listed(Anchor)])];
        string[]? eventsAtThirdListing = null;
        var taken = 0;
        peer.ConfbridgeListTaken = async (actionId, conference) =>
        {
            switch (Interlocked.Increment(ref taken))
            {
                case 1:
                    await release.Task.WaitAsync(Run.Bound);
                    break;
                case 3:
                    eventsAtThirdListing = [.. seen.Events];
                    peer.Rooms = [new ListedRoom(Room, [Listed(Anchor), Listed(Successor), Listed(SecondSuccessor)])];
                    break;
            }

            await peer.AnswerConfbridgeListNowAsync(actionId, conference);
        };

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await peer.AskedAtLeast("ConfbridgeList", 1).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(SecondRelieved.UniqueId, SecondRelieved.Channel, SecondRelieved.UniqueId, cause: 0));
        await DispatchedAsync(run, peer, "after-second-signature");
        release.TrySetResult();
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        peer.ConfbridgeListRequests.Select(r => r.Conference).Should().Equal([Room, Room, Room],
            "the overlapped listing resolves nothing, the next is a first listing that shows no new channel, and the room is listed once more");
        eventsAtThirdListing.Should().BeEmpty("nothing is announced before the last listing");
        seen.Events.Should().BeEquivalentTo([$"replaced {Relieved.Channel} by (none)", $"replaced {SecondRelieved.Channel} by (none)"],
            "two reliefs pending as the last listing shows two new channels: no pair is named, and neither is a leave");
        Held(run).Should().Equal(new[] { Anchor.Channel, Successor.Channel, SecondSuccessor.Channel }.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Hangup_ShouldListTheRoomOnceMoreAndNameTheSuccessor_WhenTheFirstListingShowsNoNewChannel()
    {
        // A listing read before Asterisk lists the successor: a shape no capture holds (each captured listing shows it).
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved);
        var seen = Watch(run);
        peer.Rooms = [new ListedRoom(Room, [Listed(Anchor)])];
        var answered = 0;
        peer.ConfbridgeListTaken = async (actionId, conference) =>
        {
            if (Interlocked.Increment(ref answered) == 2)
                peer.Rooms = [new ListedRoom(Room, [Listed(Anchor), Listed(Successor)])];
            await peer.AnswerConfbridgeListNowAsync(actionId, conference);
        };

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await DispatchedAsync(run, peer, "after-signature");
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        peer.ConfbridgeListRequests.Select(r => r.Conference).Should().Equal([Room, Room],
            "a first listing that shows no new channel is asked once more");
        seen.Events.Should().Equal([$"replaced {Relieved.Channel} by {Successor.Channel}"],
            "the successor the second listing shows names the relief, with nothing announced in between");
        Held(run).Should().Equal(new[] { Anchor.Channel, Successor.Channel }.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Hangup_ShouldAnnounceALeaveNotObservedAfterTwoListings_WhenNeitherShowsANewChannel()
    {
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved);
        var seen = Watch(run);
        peer.Rooms = [new ListedRoom(Room, [Listed(Anchor)])];

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await DispatchedAsync(run, peer, "after-signature");
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        peer.ConfbridgeListRequests.Select(r => r.Conference).Should().Equal([Room, Room],
            "the room is listed once more, and no more than once");
        seen.Events.Should().Equal([$"left {Relieved.Channel} notObserved=True"]);
        Held(run).Should().Equal([Anchor.Channel]);
    }

    [Fact]
    public async Task Hangup_ShouldHoldTheEmptyRoomUntilTheSecondListing_WhenAOnePersonRoomIsListedEmptyTwice()
    {
        // A one-person room whose relief shows no successor: a shape no capture holds (each captured relief lists one).
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Relieved);
        var room = run.Server.Conferences.GetRoom(Room);
        var seen = Watch(run);
        object? heldAtSecondListing = null;
        string[]? eventsAtSecondListing = null;
        var taken = 0;
        peer.ConfbridgeListTaken = async (actionId, conference) =>
        {
            if (Interlocked.Increment(ref taken) == 2)
            {
                heldAtSecondListing = run.Server.Conferences.GetRoom(Room);
                eventsAtSecondListing = [.. seen.Events];
            }

            await peer.AnswerConfbridgeListNowAsync(actionId, conference);
        };

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await DispatchedAsync(run, peer, "after-signature");
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        room.Should().NotBeNull();
        peer.ConfbridgeListRequests.Select(r => r.Conference).Should().Equal([Room, Room], "an empty first listing is asked once more");
        heldAtSecondListing.Should().BeSameAs(room, "between the two listings the same room instance is held, empty");
        eventsAtSecondListing.Should().BeEmpty("and nothing is raised");
        seen.Events.Should().Equal([$"left {Relieved.Channel} notObserved=True"]);
        run.Server.Conferences.GetRoom(Room).Should().BeNull("the room, still empty after the second listing, is removed");
    }

    [Fact]
    public async Task Hangup_ShouldAnnounceALeaveNotObservedAndLetTheReloadAdmitTheSuccessor_WhenTheSessionEndsBeforeTheListing()
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new BootingAsterisk
        {
            BootedAtLogin = true,
            AnsweredAfter = new Dictionary<string, Task> { ["ConfbridgeList"] = never.Task },
        };
        var second = new BootingAsterisk
        {
            BootedAtLogin = true,
            Rooms = [new ListedRoom(Room, [Listed(Anchor), Listed(Successor)])],
        };
        await using var run = await Run.ConnectAsync(first, second, autoReconnect: true);
        await run.StartServerAsync();
        await run.ServerLog.Logged(StateLoaded, 1).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        await JoinAsync(run, first, Anchor, Relieved);
        var seen = Watch(run);

        await first.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await first.AskedAtLeast("ConfbridgeList", 1).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        first.CloseSession();
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        var afterDrop = seen.Events.ToArray();
        await run.SecondSocketCreated.WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        run.ReleaseSecondPeer();
        await run.ServerLog.Logged(StateLoaded, 2).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        never.TrySetResult();

        using var scope = new AssertionScope();
        afterDrop.Should().Equal([$"left {Relieved.Channel} notObserved=True"],
            "a session that ends before the listing still leaves the relieved participant out, announced once");
        seen.Events.Should().Equal(afterDrop, "the reload after the reconnect admits the successor silently");
        Held(run).Should().Equal(new[] { Anchor.Channel, Successor.Channel }.Order(StringComparer.Ordinal));
    }

    private static ListedParticipant Listed(Leg leg) => new(leg.Channel, leg.UniqueId, leg.UniqueId);

    private static async Task JoinAsync(Run run, BootingAsterisk peer, params Leg[] legs)
    {
        var count = 0;
        foreach (var leg in legs)
        {
            await peer.SendEventAsync("ConfbridgeJoin",
                AsteriskFrames.ConfbridgeJoin(Room, RoomBridge, ++count, leg.UniqueId, leg.Channel, leg.UniqueId));
        }

        await DispatchedAsync(run, peer, "after-joins");
    }

    private static string[] Held(Run run) =>
        run.Server.Conferences.GetRoom(Room)?.Users.Keys.Order(StringComparer.Ordinal).ToArray() ?? [];

    private static Seen Watch(Run run)
    {
        var seen = new Seen();
        run.Server.Conferences.UserJoined += (_, u) => seen.Events.Enqueue($"joined {u.Channel}");
        run.Server.Conferences.UserLeft += (_, u) => seen.Events.Enqueue($"left {u.Channel} notObserved={u.LeaveNotObserved}");
        run.Server.Conferences.UserReplaced += (_, relieved, successor) =>
            seen.Events.Enqueue($"replaced {relieved.Channel} by {successor?.Channel ?? "(none)"}");
        return seen;
    }

    /// <summary>Sends a user event after the frames sent so far and waits until the connection has dispatched it.</summary>
    private static async Task DispatchedAsync(Run run, BootingAsterisk peer, string marker)
    {
        var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = run.Connection.Subscribe(new TailObserver(marker, tail));
        await peer.SendEventAsync("UserEvent", [new("Privilege", "user,all"), new("UserEvent", marker)]);
        await tail.Task.WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
    }

    private sealed record Leg(string Channel, string UniqueId);

    private sealed class Seen
    {
        public ConcurrentQueue<string> Events { get; } = new();
    }

    private sealed class TailObserver(string userEvent, TaskCompletionSource reached) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is UserEventEvent { UserEvent: var name } && name == userEvent)
                reached.TrySetResult();
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }
}
