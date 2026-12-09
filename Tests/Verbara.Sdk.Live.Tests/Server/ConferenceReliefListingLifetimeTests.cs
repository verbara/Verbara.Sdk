using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Live.Tests.Harness;

namespace Verbara.Sdk.Live.Tests.Server;

/// <summary>
/// The relief listing as a task the server owns, over a real AMI connection: it is started without leaving the event
/// dispatch's thread with its execution context flow suppressed, the server tracks it until it ends and no longer
/// once it has, <see cref="VerbaraServer.DisposeAsync"/> returns only after it ended, and only the rows of the listed
/// conference are admitted. The frames are composed with the headers Asterisk sends (<see cref="AsteriskFrames"/>, and
/// the <c>ConfbridgeList</c> rows of the <c>conference-relief-cause</c> capture of Asterisk 22.12.0, whose channel
/// names and unique ids these are).
/// </summary>
public sealed class ConferenceReliefListingLifetimeTests
{
    private const string Room = "capture-room";
    private const string OtherRoom = "capture-room-2";
    private const string RoomBridge = "c9a1d3f0-0000-4000-8000-00000000c0f1";
    private static readonly Leg Anchor = new("Local/anchor@capture-00000000;2", "1796429171.1");
    private static readonly Leg Relieved = new("PJSIP/loop-00000003", "1796429182.9");
    private static readonly Leg Successor = new("PJSIP/loop-00000005", "1796429183.13");
    private static readonly Leg Stranger = new("PJSIP/loop-0000000f", "1796429199.28");

    [Fact]
    public async Task Hangup_ShouldLeaveTheExecutionContextFlowOfTheDispatchUnsuppressed_WhenItStartsAReliefListing()
    {
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved);
        peer.Rooms = [new ListedRoom(Room, [Listed(Anchor), Listed(Successor)])];
        bool? suppressedAfterTheServer = null;
        // Subscribed after the server: the connection hands it the same Hangup on the same thread, once the server's
        // observer has returned from starting the listing.
        using var probe = run.Connection.Subscribe(new HangupProbe(Relieved.Channel,
            () => suppressedAfterTheServer = ExecutionContext.IsFlowSuppressed()));

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await DispatchedAsync(run, peer, "after-signature");
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        peer.ConfbridgeListRequests.Select(r => r.Conference).Should().Equal([Room],
            "the Hangup with Cause 0 started the room's relief listing");
        suppressedAfterTheServer.Should().BeFalse(
            "the server restores the execution context flow it suppressed to start the listing, before its observer returns");
    }

    [Fact]
    public async Task ReliefListing_ShouldBeTrackedByTheServerUntilItEndsAndNoLonger_WhenAHangupStartsIt()
    {
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved);
        peer.Rooms = [new ListedRoom(Room, [Listed(Anchor), Listed(Successor)])];
        var trackedBefore = run.Server.DeferredLoadCount;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.ReliefListingResolved = async _ =>
        {
            held.TrySetResult();
            await release.Task.WaitAsync(Run.Bound);
        };

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await held.Task.WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        var listing = run.Server.PendingReliefListing(Room);
        var trackedWhileRunning = run.Server.DeferredLoadCount;
        release.TrySetResult();
        await listing.WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        var trackedOnceEnded = await DeferredLoadCountOnceAsync(run, trackedBefore);

        using var scope = new AssertionScope();
        trackedWhileRunning.Should().Be(trackedBefore + 1, "the server tracks the relief listing while it runs");
        trackedOnceEnded.Should().Be(trackedBefore,
            "and stops tracking it once it has ended, so ended listings do not pile up in the server");
    }

    /// <summary>
    /// The server forgets an ended listing in a continuation of its own, which may run after the test's await resumes:
    /// reads the count until it is <paramref name="expected"/> or a short bound runs out, and returns the last reading.
    /// </summary>
    private static async Task<int> DeferredLoadCountOnceAsync(Run run, int expected)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var count = run.Server.DeferredLoadCount;
        while (count != expected && !bound.IsCancellationRequested)
        {
            await Task.Yield();
            count = run.Server.DeferredLoadCount;
        }

        return count;
    }

    [Fact]
    public async Task DisposeAsync_ShouldReturnOnlyOnceTheReliefListingHasEnded_WhenTheListingIsStillRunning()
    {
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved);
        peer.Rooms = [new ListedRoom(Room, [Listed(Anchor), Listed(Successor)])];
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.ReliefListingResolved = async _ =>
        {
            held.TrySetResult();
            await release.Task.WaitAsync(Run.Bound);
        };

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await held.Task.WaitAsync(Run.Bound, TestContext.Current.CancellationToken);
        var listing = run.Server.PendingReliefListing(Room);
        var disposing = run.Server.DisposeAsync().AsTask();
        // fence-allow: GUARD-TIMEOUT — DisposeAsync must still be waiting while the listing is deliberately held.
        var returnedWhileHeld = await Record.ExceptionAsync(() => disposing.WaitAsync(TimeSpan.FromMilliseconds(500),
            TestContext.Current.CancellationToken)) is null;
        var listingEndedBeforeRelease = listing.IsCompleted;
        release.TrySetResult();
        await disposing.WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        listingEndedBeforeRelease.Should().BeFalse("the listing was held in its loop");
        returnedWhileHeld.Should().BeFalse("DisposeAsync waits for the relief listing the server is still running");
        listing.IsCompleted.Should().BeTrue("once DisposeAsync has returned, no relief listing of the server is running");
    }

    [Fact]
    public async Task Hangup_ShouldAdmitNoRowOfAnotherConference_WhenTheReliefListingCarriesOne()
    {
        // Asterisk lists the conference the action names; a row naming another one is not that room's and admits nobody.
        var peer = new BootingAsterisk { BootedAtLogin = true };
        await using var run = await Run.StartAsync(peer);
        await JoinAsync(run, peer, Anchor, Relieved);
        var seen = Watch(run);
        peer.ConfbridgeListTaken = (actionId, _) => peer.WriteRawAsync(ConfbridgeListAnswer(actionId,
            [(Room, Anchor), (OtherRoom, Stranger), (Room, Successor)]));

        await peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId, cause: 0));
        await DispatchedAsync(run, peer, "after-signature");
        await run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        seen.Events.Should().Equal([$"replaced {Relieved.Channel} by {Successor.Channel}"],
            "the only new channel of the listed room names the relief; the other conference's row is not a successor");
        Held(run).Should().Equal(new[] { Anchor.Channel, Successor.Channel }.Order(StringComparer.Ordinal),
            "the row of the other conference is not admitted into the listed room");
        run.Server.Conferences.GetRoom(OtherRoom).Should().BeNull("nor into a room of its own");
    }

    private static ListedParticipant Listed(Leg leg) => new(leg.Channel, leg.UniqueId, leg.UniqueId);

    /// <summary>
    /// A complete <c>ConfbridgeList</c> answer with one row per entry, each naming its own <c>Conference</c>, in the
    /// headers and order of the capture's rows.
    /// </summary>
    private static string ConfbridgeListAnswer(string actionId, IReadOnlyList<(string Conference, Leg Leg)> rows)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"Response: Success\r\nActionID: {actionId}\r\nEventList: start\r\nMessage: Confbridge user list will follow\r\n\r\n");
        foreach (var (conference, leg) in rows)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"Event: ConfbridgeList\r\nActionID: {actionId}\r\nConference: {conference}\r\nAdmin: No\r\nMarkedUser: No\r\n");
            text.Append("WaitMarked: No\r\nEndMarked: No\r\nEndMarkedAny: No\r\nWaiting: No\r\nMuted: No\r\nTalking: No\r\n");
            text.Append(CultureInfo.InvariantCulture,
                $"AnsweredTime: 1\r\nChannel: {leg.Channel}\r\nChannelState: 6\r\nChannelStateDesc: Up\r\n");
            text.Append("CallerIDNum: 7002\r\nCallerIDName: Capture\r\nConnectedLineNum: 7002\r\nConnectedLineName: Capture\r\n");
            text.Append("Language: en\r\nAccountCode: \r\nContext: capture\r\nExten: conf\r\nPriority: 3\r\n");
            text.Append(CultureInfo.InvariantCulture, $"Uniqueid: {leg.UniqueId}\r\nLinkedid: {leg.UniqueId}\r\n\r\n");
        }

        text.Append(CultureInfo.InvariantCulture,
            $"Event: ConfbridgeListComplete\r\nActionID: {actionId}\r\nEventList: Complete\r\nListItems: {rows.Count}\r\n\r\n");
        return text.ToString();
    }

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

    private sealed class HangupProbe(string channel, Action onHangup) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is HangupEvent { Channel: var hungUp } && hungUp == channel)
                onHangup();
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }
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
