using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Sessions.FunctionalTests.Infrastructure;

namespace Verbara.Sdk.Sessions.FunctionalTests;

/// <summary>
/// The conference steps of the transfer and bridge captures (<c>Recordings/asterisk-ami/</c>, Asterisk 20.20.1, 22.11.0,
/// 23.5.0 and 24.0.0-rc2) replayed through the server's own observer. In <c>replaces-conference</c> the participant
/// relieved by an <c>INVITE</c> with <c>Replaces</c> gets no leave, and its <c>Hangup</c> carries <c>Cause: 0</c>: Live
/// removes it there. The replay's connection cannot list the room, so the relief resolves as a listing that did not
/// complete: one <c>UserLeft</c>, not observed. In every other conference step the participant leaves at its own
/// <c>ConfbridgeLeave</c>, although other legs of the step hang up with <c>Cause: 0</c>.
/// </summary>
/// <remarks>Every input is a frame of the capture; nothing is composed.</remarks>
public sealed class ConferenceReliefSignatureReplayTests
{
    public static TheoryData<string> Captures => new(AmiCaptureReplay.TransferCaptures);

    public static TheoryData<string, string> OtherConferenceSteps
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var fixture in AmiCaptureReplay.TransferCaptures)
            {
                foreach (var step in new[] { "negative-conference", "bridge-conference", "pickupchan-conference",
                             "pickup-conference", "ari-move-conference" })
                {
                    data.Add(fixture, step);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Captures))]
    public async Task Hangup_ShouldRemoveTheRelievedParticipantOnce_WhenTheCapturedReplacesStepIsReplayed(string fixture)
    {
        string[] steps = ["replaces-conference", "replaces-conference-waiting"];
        var frames = await ReadAsync(fixture, steps);
        var join = frames.OfType<ConfbridgeJoinEvent>().Should().ContainSingle("{0}: one participant joins", fixture).Subject;
        var left = new List<(string Channel, bool LeaveNotObserved)>();
        var replaced = 0;
        string[] heldAtTheEnd = [];

        var swallowed = await AmiCaptureReplay.ReplayStepsAsync(fixture, steps,
            probe =>
            {
                probe.Server.Conferences.UserLeft += (_, user) => left.Add((user.Channel, user.LeaveNotObserved));
                probe.Server.Conferences.UserReplaced += (_, _, _) => replaced++;
            },
            probe => heldAtTheEnd = [.. probe.Server.Conferences.Rooms.SelectMany(r => r.Users.Keys)]);

        using var scope = new AssertionScope();
        frames.OfType<HangupEvent>().Where(h => h.UniqueId == join.UniqueId).Should().ContainSingle()
            .Which.Cause.Should().Be(0, "the relieved participant's Hangup carries the relief signature");
        frames.OfType<ConfbridgeLeaveEvent>().Where(l => l.UniqueId == join.UniqueId).Should().BeEmpty(
            "Asterisk sends no leave for the relieved participant");
        left.Should().Equal([(join.Channel!, true)],
            "the relieved participant leaves at its Hangup, once; a connection that cannot list the room resolves it as "
            + "a leave not observed");
        replaced.Should().Be(0);
        heldAtTheEnd.Should().BeEmpty();
        swallowed.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(OtherConferenceSteps))]
    public async Task Replay_ShouldLeaveAtTheParticipantsOwnLeave_WhenOtherLegsHangUpWithCauseZero(string fixture, string step)
    {
        string[] steps = [step, step + "-waiting"];
        var frames = await ReadAsync(fixture, steps);
        var join = frames.OfType<ConfbridgeJoinEvent>().Should().ContainSingle().Subject;
        var left = new List<(string Channel, bool LeaveNotObserved)>();

        var swallowed = await AmiCaptureReplay.ReplayStepsAsync(fixture, steps,
            probe => probe.Server.Conferences.UserLeft += (_, user) => left.Add((user.Channel, user.LeaveNotObserved)));

        using var scope = new AssertionScope();
        frames.OfType<ConfbridgeLeaveEvent>().Where(l => l.UniqueId == join.UniqueId).Should().ContainSingle(
            "{0} {1}: the participant sends its own leave", fixture, step);
        left.Should().Equal([(join.Channel!, false)], "the participant leaves once, at the leave Live observed");
        swallowed.Should().BeEmpty();
    }

    private static async Task<List<ManagerEvent>> ReadAsync(string fixture, string[] steps)
    {
        var frames = new List<ManagerEvent>();
        await foreach (var (_, evt) in AmiCaptureReplay.ReadStepsAsync(fixture, steps))
            frames.Add(evt);
        return frames;
    }
}
