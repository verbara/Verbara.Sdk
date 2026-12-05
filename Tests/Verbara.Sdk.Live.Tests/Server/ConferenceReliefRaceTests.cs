using System.Collections.Concurrent;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Live.Tests.Harness;

namespace Verbara.Sdk.Live.Tests.Server;

/// <summary>
/// The relief listing is applied off the dispatch, once the dispatch has passed its last row, so a report Asterisk
/// sends right after the listing races the listing's application. Whichever comes first, each relieved participant is
/// announced once, a successor is announced at most once, and a row brings back no participant that left or whose room
/// ended. Most tests here race: the peer writes the report right after the listing's last frame, so the two are as close
/// on the wire as they can be, and the test asserts only what holds in either order. Two fix the order instead, by
/// writing the report ahead of the listing's rows: a second relief signed while the listing is read (that listing
/// resolves nothing, and no pair is named), and a join handled before the rows behind a slow subscriber. These are shapes
/// no capture holds; the frames are composed with the headers Asterisk sends (<see cref="AsteriskFrames"/>), on the
/// channel names and unique ids of the <c>conference-relief-cause</c> capture of Asterisk 22.12.0.
/// </summary>
public sealed class ConferenceReliefRaceTests
{
    private const string Room = "capture-room";
    private const string RoomBridge = "c9a1d3f0-0000-4000-8000-00000000c0f1";
    private static readonly Leg Anchor = new("Local/anchor@capture-00000000;2", "1796429171.1");
    private static readonly Leg Relieved = new("PJSIP/loop-00000003", "1796429182.9");
    private static readonly Leg Successor = new("PJSIP/loop-00000005", "1796429183.13");
    private static readonly Leg SecondRelieved = new("PJSIP/loop-0000000c", "1796429199.23");
    private static readonly Leg Newcomer = new("PJSIP/loop-00000011", "1796429201.31");

    [Fact]
    public async Task ReliefListing_ShouldNotBringBackTheSuccessor_WhenItsLeaveRacesTheRows()
    {
        await using var rig = await Rig.StartAsync([Anchor, Relieved], [Anchor, Successor],
            (peer, _) => peer.SendEventAsync("ConfbridgeLeave",
                AsteriskFrames.ConfbridgeLeave(Room, RoomBridge, 2, Successor.UniqueId, Successor.Channel, Successor.UniqueId)));

        await rig.RelieveAsync(Relieved);

        using var scope = new AssertionScope();
        rig.Held().Should().Equal([Anchor.Channel], "a successor whose leave was handled is never brought back by a row; seen: {0}",
            string.Join(" | ", rig.Events));
        rig.Count(Relieved.Channel).Should().Be(1, "the relieved participant is announced once");
        rig.Count(Successor.Channel).Should().BeLessThanOrEqualTo(2,
            "the successor is announced at most once as it enters and once as it leaves");
    }

    [Fact]
    public async Task ReliefListing_ShouldAdmitNothingAndAnnounceTheReliefOnce_WhenTheRoomsEndRacesTheRows()
    {
        await using var rig = await Rig.StartAsync([Anchor, Relieved], [Anchor, Successor],
            (peer, _) => peer.SendEventAsync("ConfbridgeEnd", [new("Privilege", "call,all"), new("Conference", Room)]));

        await rig.RelieveAsync(Relieved);

        using var scope = new AssertionScope();
        rig.RoomHeld().Should().BeFalse("a row of a room whose end was handled admits nothing and recreates no room; seen: {0}",
            string.Join(" | ", rig.Events));
        rig.Count(Relieved.Channel).Should().Be(1, "the relieved participant is announced once");
    }

    [Fact]
    public async Task ReliefListing_ShouldAnnounceTheSuccessorOnce_WhenItsJoinRacesTheRows()
    {
        // Asterisk sends a join once: a listing asked again (the first showed no new channel) is not followed by another.
        var joined = 0;
        await using var rig = await Rig.StartAsync([Anchor, Relieved], [Anchor, Successor],
            (peer, _) => Interlocked.Increment(ref joined) == 1
                ? peer.SendEventAsync("ConfbridgeJoin",
                    AsteriskFrames.ConfbridgeJoin(Room, RoomBridge, 2, Successor.UniqueId, Successor.Channel, Successor.UniqueId))
                : Task.FromResult(true));

        await rig.RelieveAsync(Relieved);

        using var scope = new AssertionScope();
        rig.Held().Should().Equal(new[] { Anchor.Channel, Successor.Channel }.Order(StringComparer.Ordinal));
        rig.Count(Relieved.Channel).Should().Be(1, "the relieved participant is announced once");
        rig.Count(Successor.Channel).Should().Be(1,
            "the successor is announced once, by its join or by UserReplaced, never by both");
    }

    [Fact]
    public async Task ReliefListing_ShouldAnnounceTheRelievedParticipantOnce_WhenItsLateLeaveRacesTheRows()
    {
        await using var rig = await Rig.StartAsync([Anchor, Relieved], [Anchor, Successor],
            (peer, _) => peer.SendEventAsync("ConfbridgeLeave",
                AsteriskFrames.ConfbridgeLeave(Room, RoomBridge, 1, Relieved.UniqueId, Relieved.Channel, Relieved.UniqueId)));

        await rig.RelieveAsync(Relieved);

        using var scope = new AssertionScope();
        rig.Count(Relieved.Channel).Should().Be(1, "a late leave of the relieved participant raises nothing more");
        rig.Held().Should().Equal(new[] { Anchor.Channel, Successor.Channel }.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ReliefListing_ShouldNeverNameAPair_WhenASecondSignatureIsWrittenAheadOfTheRows()
    {
        // Not a race: a fixed order. The second relief's Hangup is written while the first listing is read, ahead of its
        // rows, so the dispatch handles it before it passes their last frame, and the rows are applied only then. The
        // listing it overlaps resolves nothing; the one asked after it resolves both reliefs, unpaired. The race, a Hangup
        // written after the last frame, is the next test.
        var signed = 0;
        await using var rig = await Rig.StartAsync([Anchor, Relieved, SecondRelieved], [Anchor, Successor],
            afterAnswer: (_, _) => Task.FromResult(true),
            beforeAnswer: peer => Interlocked.Increment(ref signed) == 1
                ? peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(SecondRelieved.UniqueId, SecondRelieved.Channel,
                    SecondRelieved.UniqueId, cause: 0))
                : Task.CompletedTask);

        await rig.RelieveAsync(Relieved);
        await rig.SettledAsync();

        using var scope = new AssertionScope();
        rig.Events.Should().NotContain(e => e.StartsWith("replaced ", StringComparison.Ordinal) && !e.EndsWith(" by (none)", StringComparison.Ordinal),
            "a listing during which a second relief was signed names no pair, nor does the one asked after both; seen: {0}",
            string.Join(" | ", rig.Events));
        rig.Count(Relieved.Channel).Should().Be(1, "each relieved participant is announced once");
        rig.Count(SecondRelieved.Channel).Should().Be(1, "each relieved participant is announced once");
        rig.Held().Should().Equal(new[] { Anchor.Channel, Successor.Channel }.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ReliefListing_ShouldAnnounceEachRelievedParticipantOnceAndHoldNeither_WhenASecondSignatureRacesTheRows()
    {
        // The race: the second relief's Hangup is written right after the first listing's last frame, so Live may handle
        // it before or after it applies the rows. Before, the listing resolves nothing and both reliefs resolve together;
        // after, the first resolves on its own and the second on a listing asked after it. Which pair, if any, is named
        // depends on that order, so only what holds in both is asserted. The listing still shows the second relieved
        // participant, as Asterisk's does before its Hangup.
        var signed = 0;
        await using var rig = await Rig.StartAsync([Anchor, Relieved, SecondRelieved], [Anchor, Successor, SecondRelieved],
            (peer, _) => Interlocked.Increment(ref signed) == 1
                ? peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(SecondRelieved.UniqueId, SecondRelieved.Channel,
                    SecondRelieved.UniqueId, cause: 0))
                : Task.FromResult(true));

        await rig.RelieveAsync(Relieved);
        await rig.SettledAsync();

        using var scope = new AssertionScope();
        rig.Count(Relieved.Channel).Should().Be(1, "each relieved participant is announced once; seen: {0}", string.Join(" | ", rig.Events));
        rig.Count(SecondRelieved.Channel).Should().Be(1, "each relieved participant is announced once");
        rig.Held().Should().NotContain(Relieved.Channel, "a relieved participant is never held again");
        rig.Held().Should().NotContain(SecondRelieved.Channel, "a relieved participant is never held again, though a listing still shows it");
        rig.Run.Server.Conferences.PendingReliefCount(Room).Should().Be(0);
    }

    [Fact]
    public async Task ReliefListing_ShouldApplyItsRowsAfterAJoinWrittenBeforeItsLastFrame_WhenTheDispatchIsBehindTheReader()
    {
        // A participant that joins while the listing is read: its join is on the wire before the listing's last frame,
        // so its row is in the listing too. The dispatch is held behind a slow subscriber, so the reader has the whole
        // answer before the join is handled; the rows wait for the dispatch to pass the listing's last frame.
        using var stall = new ManualResetEventSlim(false);
        var stalled = 0;
        await using var rig = await Rig.StartAsync([Anchor, Relieved], [Anchor, Successor, Newcomer],
            afterAnswer: (_, _) => Task.FromResult(true),
            beforeAnswer: async peer =>
            {
                await peer.SendEventAsync("ConfbridgeMute",
                    [new("Privilege", "call,all"), new("Conference", Room), new("Channel", Anchor.Channel)]);
                await peer.SendEventAsync("ConfbridgeJoin",
                    AsteriskFrames.ConfbridgeJoin(Room, RoomBridge, 3, Newcomer.UniqueId, Newcomer.Channel, Newcomer.UniqueId));
            });
        rig.Run.Server.Conferences.UserStateChanged += (_, _) =>
        {
            if (Interlocked.Increment(ref stalled) == 1)
                stall.Wait(TimeSpan.FromMilliseconds(300));
        };

        await rig.RelieveAsync(Relieved);

        using var scope = new AssertionScope();
        rig.Events.Should().Contain($"replaced {Relieved.Channel} by {Successor.Channel}",
            "the newcomer's join is handled before the rows, so the successor is the one new channel; seen: {0}",
            string.Join(" | ", rig.Events));
        rig.Events.Should().Contain($"joined {Newcomer.Channel}");
        rig.Count(Newcomer.Channel).Should().Be(1, "the newcomer is announced once, by its join");
        rig.Held().Should().Equal(new[] { Anchor.Channel, Successor.Channel, Newcomer.Channel }.Order(StringComparer.Ordinal));
    }

    private sealed record Leg(string Channel, string UniqueId);

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(Run run, BootingAsterisk peer)
        {
            Run = run;
            Peer = peer;
        }

        public Run Run { get; }

        public BootingAsterisk Peer { get; }

        public ConcurrentQueue<string> Events { get; } = new();

        // Every answer the peer wrote, with the report it wrote after it: settled only once each is on the wire.
        private readonly ConcurrentQueue<Task> _answers = new();

        /// <summary>
        /// A started server whose room holds <paramref name="held"/>; the peer answers every <c>ConfbridgeList</c> with
        /// <paramref name="listed"/> and then writes what <paramref name="afterAnswer"/> sends; what
        /// <paramref name="beforeAnswer"/> sends, it writes before the answer.
        /// </summary>
        public static async Task<Rig> StartAsync(Leg[] held, Leg[] listed, Func<BootingAsterisk, string, Task> afterAnswer,
            Func<BootingAsterisk, Task>? beforeAnswer = null)
        {
            var peer = new BootingAsterisk { BootedAtLogin = true };
            var run = await Run.StartAsync(peer);
            var rig = new Rig(run, peer);
            try
            {
                var count = 0;
                foreach (var leg in held)
                {
                    await peer.SendEventAsync("ConfbridgeJoin",
                        AsteriskFrames.ConfbridgeJoin(Room, RoomBridge, ++count, leg.UniqueId, leg.Channel, leg.UniqueId));
                }

                await rig.DispatchedAsync("after-joins");
                peer.Rooms = [new ListedRoom(Room, [.. listed.Select(l => new ListedParticipant(l.Channel, l.UniqueId, l.UniqueId))])];
                peer.ConfbridgeListTaken = async (actionId, conference) =>
                {
                    // Registered before the first byte is written, so a wait that sees the answer also sees the report.
                    var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    rig._answers.Enqueue(written.Task);
                    try
                    {
                        if (beforeAnswer is not null)
                            await beforeAnswer(peer);
                        await peer.AnswerConfbridgeListNowAsync(actionId, conference);
                        await afterAnswer(peer, actionId);
                    }
                    finally
                    {
                        written.TrySetResult();
                    }
                };
                var conferences = run.Server.Conferences;
                conferences.UserJoined += (_, u) => rig.Events.Enqueue($"joined {u.Channel}");
                conferences.UserLeft += (_, u) => rig.Events.Enqueue($"left {u.Channel} notObserved={u.LeaveNotObserved}");
                conferences.UserReplaced += (_, relieved, successor) =>
                    rig.Events.Enqueue($"replaced {relieved.Channel} by {successor?.Channel ?? "(none)"}");
                return rig;
            }
            catch
            {
                await rig.DisposeAsync();
                throw;
            }
        }

        /// <summary>Asterisk reports the relief signature of <paramref name="leg"/>; waits until it has resolved.</summary>
        public async Task RelieveAsync(Leg leg)
        {
            await Peer.SendEventAsync("Hangup", AsteriskFrames.Hangup(leg.UniqueId, leg.Channel, leg.UniqueId, cause: 0));
            await DispatchedAsync("after-signature");
            await SettledAsync();
        }

        /// <summary>Waits until no relief listing is in flight and every report sent so far is dispatched.</summary>
        public async Task SettledAsync()
        {
            for (var round = 0; round < 2; round++)
            {
                await Run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound);
                await Task.WhenAll(_answers).WaitAsync(Run.Bound);
                await DispatchedAsync($"settled-{round}");
            }

            await Run.Server.PendingReliefListing(Room).WaitAsync(Run.Bound);
        }

        public string[] Held() =>
            Run.Server.Conferences.GetRoom(Room)?.Users.Keys.Order(StringComparer.Ordinal).ToArray() ?? [];

        public bool RoomHeld() => Run.Server.Conferences.GetRoom(Room) is not null;

        /// <summary>How many notifications named <paramref name="channel"/>, as the relieved participant or any other.</summary>
        public int Count(string channel) =>
            Events.Count(e => e.Split(' ').Any(word => string.Equals(word, channel, StringComparison.Ordinal)));

        public async Task DispatchedAsync(string marker)
        {
            var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = Run.Connection.Subscribe(new TailObserver(marker, tail));
            await Peer.SendEventAsync("UserEvent", [new("Privilege", "user,all"), new("UserEvent", marker)]);
            await tail.Task.WaitAsync(Run.Bound);
        }

        public ValueTask DisposeAsync() => Run.DisposeAsync();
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
