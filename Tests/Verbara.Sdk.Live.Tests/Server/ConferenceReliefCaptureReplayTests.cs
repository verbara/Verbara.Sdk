using System.Collections.Concurrent;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Live.Tests.Harness;

namespace Verbara.Sdk.Live.Tests.Server;

/// <summary>
/// The <c>conference-relief-cause</c> captures of Asterisk 22.12.0, 23.6.0 and 24.0.0, by digest, replayed into a live
/// server over a real AMI connection (<see cref="ConferenceCaptureReplay"/>). A participant relieved by an
/// <c>INVITE</c> with <c>Replaces</c> leaves the table at its <c>Hangup</c> with <c>Cause: 0</c>, the server lists that
/// room alone, the capture answers with the rows Asterisk reported, and the relief is announced once by
/// <c>UserReplaced</c>, the room counting as many participants as before. The attended transfers by <c>REFER</c> and the
/// normal exits keep their observed leave and join, and ask for no listing. Every live frame is Asterisk's own.
/// </summary>
public sealed class ConferenceReliefCaptureReplayTests
{
    public static TheoryData<string> Fixtures => new(ConferenceReliefCapture.Fixtures);

    public static TheoryData<string, string> Reliefs
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var fixture in ConferenceReliefCapture.Fixtures)
            {
                data.Add(fixture, ConferenceReliefCapture.InboundRelief);
                data.Add(fixture, ConferenceReliefCapture.OutboundRelief);
            }

            return data;
        }
    }

    public static TheoryData<string, string> Transfers
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var fixture in ConferenceReliefCapture.Fixtures)
            {
                data.Add(fixture, ConferenceReliefCapture.ReferNamingParticipant);
                data.Add(fixture, ConferenceReliefCapture.ReferFromParticipant);
            }

            return data;
        }
    }

    public static TheoryData<string, string, string> NormalExits
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var fixture in ConferenceReliefCapture.Fixtures)
            {
                data.Add(fixture, ConferenceReliefCapture.ByeInbound, "16");
                data.Add(fixture, ConferenceReliefCapture.AmiHangupCause0, "16");
                data.Add(fixture, ConferenceReliefCapture.AmiHangupCause17, "17");
                data.Add(fixture, ConferenceReliefCapture.RtpTimeout, "44");
            }

            return data;
        }
    }

    // ---- Premises: what the captures hold, read from the frames alone ----

    [Theory]
    [MemberData(nameof(Reliefs))]
    public void Capture_ShouldHoldTheReliefSignature_WhenAReplacesRelievesAParticipant(string fixture, string step)
    {
        var frames = ConferenceReliefCapture.Read(fixture);
        var anchor = AnchorOf(frames);
        var stepFrames = ConferenceReliefCapture.Of(frames, step);
        var live = stepFrames.Where(f => f.ActionId is null && !f.IsResponse).ToList();
        var joins = live.Where(f => f.Is("ConfbridgeJoin")).ToList();
        var relieved = joins.Should().ContainSingle("{0} {1}: the relieved participant is the step's only join", fixture, step).Subject;
        var hangupAt = live.FindIndex(f => f.Is("Hangup") && f.Header("Uniqueid") == relieved.Header("Uniqueid"));
        var rows = stepFrames.Where(f => f.Is("ConfbridgeList") && f.ActionId is not null).ToList();

        using var scope = new AssertionScope();
        hangupAt.Should().BeGreaterThanOrEqualTo(0, "the relieved participant hangs up");
        live[hangupAt].Header("Cause").Should().Be("0", "the relieved participant's Hangup carries the relief signature");
        live.Where(f => f.Is("ConfbridgeLeave") && f.Header("Channel") == relieved.Header("Channel")).Should().BeEmpty(
            "Asterisk sends no leave for the relieved participant");
        rows.Select(r => r.Header("Channel")).Where(c => c != anchor && c != relieved.Header("Channel")).Should()
            .ContainSingle("the room's listing after the relief shows exactly one new channel, the successor");
        var successor = rows.Single(r => r.Header("Channel") != anchor).Header("Channel");
        live.Where(f => f.Is("ConfbridgeJoin") && f.Header("Channel") == successor).Should().BeEmpty(
            "the successor sends no join");
    }

    [Theory]
    [MemberData(nameof(Transfers))]
    public void Capture_ShouldHoldAnObservedLeaveAndJoin_WhenAReferTransfersAParticipant(string fixture, string step)
    {
        var live = ConferenceReliefCapture.Of(ConferenceReliefCapture.Read(fixture), step)
            .Where(f => f.ActionId is null && !f.IsResponse).ToList();
        var joins = live.Where(f => f.Is("ConfbridgeJoin")).ToList();

        using var scope = new AssertionScope();
        joins.Should().HaveCount(2, "the participant joins, then its successor sends its own join");
        var participant = joins[0];
        var leaveAt = live.FindIndex(f => f.Is("ConfbridgeLeave") && f.Header("Uniqueid") == participant.Header("Uniqueid"));
        var hangupAt = live.FindIndex(f => f.Is("Hangup") && f.Header("Uniqueid") == participant.Header("Uniqueid"));
        leaveAt.Should().BeGreaterThanOrEqualTo(0);
        hangupAt.Should().BeGreaterThan(leaveAt, "the leave comes before the participant's Hangup");
        live[hangupAt].Header("Cause").Should().Be("16");
    }

    [Theory]
    [MemberData(nameof(NormalExits))]
    public void Capture_ShouldHoldTheLeaveBeforeAHangupWithItsCause_WhenAParticipantLeavesNormally(string fixture,
        string step, string cause)
    {
        var live = ConferenceReliefCapture.Of(ConferenceReliefCapture.Read(fixture), step)
            .Where(f => f.ActionId is null && !f.IsResponse).ToList();
        var participant = live.Single(f => f.Is("ConfbridgeJoin"));
        var leaveAt = live.FindIndex(f => f.Is("ConfbridgeLeave") && f.Header("Uniqueid") == participant.Header("Uniqueid"));
        var hangupAt = live.FindIndex(f => f.Is("Hangup") && f.Header("Uniqueid") == participant.Header("Uniqueid"));

        using var scope = new AssertionScope();
        leaveAt.Should().BeGreaterThanOrEqualTo(0);
        hangupAt.Should().BeGreaterThan(leaveAt);
        live[hangupAt].Header("Cause").Should().Be(cause, "{0} {1}", fixture, step);
    }

    // ---- Replays through the live server ----

    [Theory]
    [MemberData(nameof(Reliefs))]
    public async Task Hangup_ShouldReplaceTheRelievedParticipantByItsListedSuccessor_WhenTheCapturedReliefIsReplayed(
        string fixture, string step)
    {
        var frames = ConferenceReliefCapture.Read(fixture);
        var anchor = AnchorOf(frames);
        var stepFrames = ConferenceReliefCapture.Of(frames, step);
        var relieved = stepFrames.Single(f => f.Is("ConfbridgeJoin") && f.ActionId is null);
        var successorRow = stepFrames.First(f => f.Is("ConfbridgeList") && f.ActionId is not null
            && f.Header("Channel") != anchor);
        await using var replay = await ConferenceCaptureReplay.StartAsync();
        var seen = Watch(replay);
        string[] heldAtListing = [];
        int? countBeforeRelief = null;
        replay.Server.Conferences.UserJoined += (room, user) =>
        {
            if (user.Channel == relieved.Header("Channel"))
                countBeforeRelief = room.UserCount;
        };

        await replay.ReplayAsync(frames, [ConferenceReliefCapture.AnchorStep, step],
            atListing: s =>
            {
                if (s == step)
                    heldAtListing = Held(replay);
            });

        using var scope = new AssertionScope();
        heldAtListing.Should().BeEquivalentTo([anchor, successorRow.Header("Channel")],
            "{0} {1}: once the listing is answered the relieved participant is gone and its successor is held", fixture, step);
        seen.Replaced.Should().Equal([$"{relieved.Header("Channel")}>{successorRow.Header("Channel")}/{successorRow.Header("Uniqueid")}"],
            "the relief is announced once, naming the relieved participant and its listed successor");
        seen.ReplacedCounts.Should().Equal([countBeforeRelief],
            "the room counts as many participants as before the relief");
        seen.Left.Should().NotContain(l => l.StartsWith(relieved.Header("Channel")!, StringComparison.Ordinal),
            "a named relief raises no UserLeft for the relieved participant");
        seen.Joined.Should().NotContain(successorRow.Header("Channel"), "nor a UserJoined for its successor");
        replay.Peer.ConfbridgeListRequests.Select(r => r.Conference).Should().Equal([ConferenceReliefCapture.Room],
            "the server asked for that room's listing alone, once");
        replay.AssertEveryRequestAnswered();
    }

    [Theory]
    [MemberData(nameof(Transfers))]
    public async Task Replay_ShouldKeepTheObservedLeaveAndJoinAndListNothing_WhenTheCapturedTransferIsAnAttendedRefer(
        string fixture, string step)
    {
        var frames = ConferenceReliefCapture.Read(fixture);
        var joins = ConferenceReliefCapture.Of(frames, step).Where(f => f.Is("ConfbridgeJoin") && f.ActionId is null).ToList();
        await using var replay = await ConferenceCaptureReplay.StartAsync();
        var seen = Watch(replay);

        await replay.ReplayAsync(frames, [ConferenceReliefCapture.AnchorStep, step]);

        using var scope = new AssertionScope();
        seen.Replaced.Should().BeEmpty("{0} {1}: a REFER comes with its leave and its successor's join", fixture, step);
        seen.Left.Should().Contain($"{joins[0].Header("Channel")} notObserved=False");
        seen.Left.Count(l => l.StartsWith(joins[0].Header("Channel")!, StringComparison.Ordinal)).Should().Be(1);
        seen.Joined.Should().Contain(joins[1].Header("Channel"));
        replay.Peer.ConfbridgeListRequests.Should().BeEmpty("no participant's Hangup carried the relief signature");
    }

    [Theory]
    [MemberData(nameof(NormalExits))]
    public async Task Replay_ShouldLeaveOnceAsObservedAndListNothing_WhenTheCapturedExitIsNormal(string fixture,
        string step, string cause)
    {
        var frames = ConferenceReliefCapture.Read(fixture);
        var participant = ConferenceReliefCapture.Of(frames, step).Single(f => f.Is("ConfbridgeJoin") && f.ActionId is null);
        await using var replay = await ConferenceCaptureReplay.StartAsync();
        var seen = Watch(replay);

        await replay.ReplayAsync(frames, [ConferenceReliefCapture.AnchorStep, step]);

        using var scope = new AssertionScope();
        seen.Left.Should().Equal([$"{participant.Header("Channel")} notObserved=False"],
            "{0} {1} (Cause: {2}): the participant leaves once, at its leave", fixture, step, cause);
        seen.Replaced.Should().BeEmpty();
        replay.Peer.ConfbridgeListRequests.Should().BeEmpty("a Hangup whose cause is not 0 asks for no listing");
        Held(replay).Should().Equal([AnchorOf(frames)]);
    }

    [Theory]
    [MemberData(nameof(Reliefs))]
    public async Task Hangup_ShouldNameTheListedSuccessor_WhenTheCapturedReliefIsReplayedIntoATableALoadFilled(
        string fixture, string step)
    {
        // The table a startup or reconnect load leaves: the anchor and the relieved participant admitted by the load's
        // listing, with their captured channels and unique ids, not by their captured joins.
        var frames = ConferenceReliefCapture.Read(fixture);
        var anchorJoin = ConferenceReliefCapture.Of(frames, ConferenceReliefCapture.AnchorStep)
            .Single(f => f.Is("ConfbridgeJoin") && f.ActionId is null);
        var stepFrames = ConferenceReliefCapture.Of(frames, step);
        var relieved = stepFrames.Single(f => f.Is("ConfbridgeJoin") && f.ActionId is null);
        var relievedAt = stepFrames.ToList().IndexOf(relieved);
        var successorRow = stepFrames.First(f => f.Is("ConfbridgeList") && f.ActionId is not null
            && f.Header("Channel") != anchorJoin.Header("Channel"));
        await using var replay = await ConferenceCaptureReplay.StartAsync(
        [
            new ListedRoom(ConferenceReliefCapture.Room,
            [
                new ListedParticipant(anchorJoin.Header("Channel")!, anchorJoin.Header("Uniqueid")!, anchorJoin.Header("Uniqueid")!),
                new ListedParticipant(relieved.Header("Channel")!, relieved.Header("Uniqueid")!, relieved.Header("Uniqueid")!),
            ]),
        ]);
        var seen = Watch(replay);
        var loaded = Held(replay);
        var askedByTheLoad = replay.Peer.ConfbridgeListRequests.Count;
        string[] heldAtListing = [];

        // The step from the frame after the relieved participant's join: the load already holds it.
        await replay.ReplayAsync(stepFrames.Skip(relievedAt + 1).ToList(), [step], atListing: _ => heldAtListing = Held(replay));

        using var scope = new AssertionScope();
        loaded.Should().BeEquivalentTo([anchorJoin.Header("Channel"), relieved.Header("Channel")],
            "{0} {1}: the load admitted both", fixture, step);
        seen.Replaced.Should().Equal([$"{relieved.Header("Channel")}>{successorRow.Header("Channel")}/{successorRow.Header("Uniqueid")}"],
            "a participant the load admitted before the signature is not a new channel: the successor alone is");
        seen.Joined.Should().NotContain(successorRow.Header("Channel"), "a named relief raises no UserJoined for its successor");
        seen.Left.Should().NotContain(l => l.StartsWith(relieved.Header("Channel")!, StringComparison.Ordinal),
            "nor a UserLeft for the relieved participant");
        heldAtListing.Should().BeEquivalentTo([anchorJoin.Header("Channel"), successorRow.Header("Channel")],
            "once the listing is answered the relieved participant is gone and its successor is held");
        replay.Peer.ConfbridgeListRequests.Skip(askedByTheLoad).Select(r => r.Conference).Should().Equal(
            [ConferenceReliefCapture.Room], "after the load, the server asked for that room's listing alone, once");
    }

    internal static string AnchorOf(IReadOnlyList<CapturedFrame> frames) =>
        ConferenceReliefCapture.Of(frames, ConferenceReliefCapture.AnchorStep)
            .Single(f => f.Is("ConfbridgeJoin") && f.ActionId is null).Header("Channel")!;

    private static string[] Held(ConferenceCaptureReplay replay) =>
        replay.Server.Conferences.GetRoom(ConferenceReliefCapture.Room)?.Users.Keys.Order(StringComparer.Ordinal).ToArray() ?? [];

    private static Seen Watch(ConferenceCaptureReplay replay)
    {
        var seen = new Seen();
        var conferences = replay.Server.Conferences;
        conferences.UserJoined += (_, u) => seen.Joined.Enqueue(u.Channel);
        conferences.UserLeft += (_, u) => seen.Left.Enqueue($"{u.Channel} notObserved={u.LeaveNotObserved}");
        conferences.UserReplaced += (room, relieved, successor) =>
        {
            seen.Replaced.Enqueue($"{relieved.Channel}>{successor?.Channel}/{successor?.UniqueId}");
            seen.ReplacedCounts.Enqueue(room.UserCount);
        };
        return seen;
    }

    private sealed class Seen
    {
        public ConcurrentQueue<string> Joined { get; } = new();
        public ConcurrentQueue<string> Left { get; } = new();
        public ConcurrentQueue<string> Replaced { get; } = new();
        public ConcurrentQueue<int?> ReplacedCounts { get; } = new();
    }
}
