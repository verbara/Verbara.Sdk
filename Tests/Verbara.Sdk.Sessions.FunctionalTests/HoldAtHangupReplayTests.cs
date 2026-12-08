using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Sessions.Serialization;
using Verbara.Sdk.Sessions.FunctionalTests.Infrastructure;

namespace Verbara.Sdk.Sessions.FunctionalTests;

/// <summary>
/// The hold-at-hangup captures (<c>Recordings/asterisk-ami/</c>, Asterisk 22.12.0, 23.6.0 and 24.0.0) replayed through
/// the server's own observer. A connected call's channel is put on hold, and the call ends three ways while it is held:
/// the held channel's far end hangs up, the other party hangs up, or a manager <c>Hangup</c> ends the held channel.
/// Asterisk sends no <c>Unhold</c> before or after the <c>Hangup</c> in any of them, so the call's hold ends where the
/// call ends: its hold time and talk time are fixed once it has ended. In the control the hold is taken off first, and
/// that one <c>Unhold</c> ends it.
/// </summary>
/// <remarks>Every input is a frame of the capture; nothing is composed.</remarks>
public sealed class HoldAtHangupReplayTests
{
    private static readonly string[] EndedOnHold =
        ["X1-holding-phone-bye-1", "X2-far-party-bye-1", "X3-ami-hangup-onhold-1"];

    private const string UnheldFirst = "U0-unhold-then-bye-1";

    public static TheoryData<string, string> EndedOnHoldSteps
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var fixture in AmiCaptureReplay.HoldAtHangupCaptures)
            {
                foreach (var step in EndedOnHold)
                    data.Add(fixture, step);
            }

            return data;
        }
    }

    public static TheoryData<string> Captures => new(AmiCaptureReplay.HoldAtHangupCaptures);

    [Theory]
    [MemberData(nameof(EndedOnHoldSteps))]
    public async Task HoldTime_ShouldStopAtTheEnding_WhenTheCapturedCallEndsOnHold(string fixture, string step)
    {
        var (heldUniqueId, unholdsBeforeHangup, unholdsAfterHangup) = await ReadHeldChannelAsync(fixture, step);

        var ended = await ReplayAsync(fixture, step, heldUniqueId);

        using var scope = new AssertionScope();
        unholdsBeforeHangup.Should().Be(0, "{0} {1}: Asterisk sends no Unhold for a call that ends on hold", fixture, step);
        unholdsAfterHangup.Should().Be(0, "{0} {1}: nor any Unhold after the held channel's Hangup", fixture, step);
        ended.State.Should().Be(CallSessionState.Completed);
        ended.StoredHoldStartedAt.Should().BeNull("the record a store keeps of the ended call carries no running hold");
        ended.HoldAtTheEnding.Should().BeGreaterThan(TimeSpan.Zero, "the call was held");
        ended.HoldLater.Should().Be(ended.HoldAtTheEnding, "an ended call's hold time no longer grows");
        ended.TalkLater.Should().Be(ended.TalkAtTheEnding, "an ended call's talk time no longer shrinks");
        ended.TalkLater.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
        ended.HoldAtTheEnding.Should().BeLessThanOrEqualTo(ended.ConnectedFor, "the hold ended where the call did");
    }

    [Theory]
    [MemberData(nameof(Captures))]
    public async Task HoldTime_ShouldCountTheHoldOnce_WhenTheCapturedHoldIsTakenOffBeforeTheEnding(string fixture)
    {
        var (heldUniqueId, unholdsBeforeHangup, unholdsAfterHangup) = await ReadHeldChannelAsync(fixture, UnheldFirst);

        var ended = await ReplayAsync(fixture, UnheldFirst, heldUniqueId);

        using var scope = new AssertionScope();
        unholdsBeforeHangup.Should().Be(1, "{0}: in the control the hold is taken off before the call ends", fixture);
        unholdsAfterHangup.Should().Be(0, "{0}: and no Unhold follows the held channel's Hangup", fixture);
        ended.State.Should().Be(CallSessionState.Completed);
        ended.StoredHoldStartedAt.Should().BeNull();
        ended.Unholds.Should().Be(1);
        ended.HoldAtTheEnding.Should().BeGreaterThan(TimeSpan.Zero);
        ended.HoldLater.Should().Be(ended.HoldAtTheEnding);
        ended.TalkLater.Should().Be(ended.TalkAtTheEnding);
        ended.TalkLater.Should().BeGreaterThan(TimeSpan.Zero, "the call talked after the hold ended");
    }

    /// <summary>
    /// The held channel of <paramref name="step"/> and how many of its <c>Unhold</c>s precede and follow its
    /// <c>Hangup</c> in the step.
    /// </summary>
    private static async Task<(string HeldUniqueId, int UnholdsBeforeHangup, int UnholdsAfterHangup)>
        ReadHeldChannelAsync(string fixture, string step)
    {
        var frames = new List<ManagerEvent>();
        await foreach (var (_, evt) in AmiCaptureReplay.ReadStepsAsync(fixture, [step]))
            frames.Add(evt);

        var held = frames.OfType<HoldEvent>().Should().ContainSingle("{0} {1} holds one channel", fixture, step)
            .Subject.UniqueId!;
        var hangupAt = frames.FindIndex(f => f is HangupEvent h && h.UniqueId == held);
        hangupAt.Should().BeGreaterThan(0, "{0} {1}: the held channel hangs up", fixture, step);
        static bool IsUnholdOf(ManagerEvent f, string uniqueId) => f is UnholdEvent u && u.UniqueId == uniqueId;
        var before = frames.Take(hangupAt).Count(f => IsUnholdOf(f, held));
        var after = frames.Skip(hangupAt + 1).Count(f => IsUnholdOf(f, held));
        return (held, before, after);
    }

    private static async Task<EndedCall> ReplayAsync(string fixture, string step, string heldUniqueId)
    {
        EndedCall? ended = null;
        var swallowed = await AmiCaptureReplay.ReplayStepsAsync(fixture, [step], _ => { },
            probe =>
            {
                var session = probe.Manager.GetRecentCompleted()
                    .Should().ContainSingle(s => s.Participants.Any(p => p.UniqueId == heldUniqueId),
                        "{0} {1}: the held channel's call has ended", fixture, step).Subject;
                var holdAtTheEnding = session.HoldTime;
                var talkAtTheEnding = session.TalkTime;
                var completedAt = session.CompletedAt!.Value;
                var spin = new SpinWait();
                while (DateTimeOffset.UtcNow <= completedAt)
                    spin.SpinOnce();

                ended = new EndedCall(session.State, holdAtTheEnding, session.HoldTime, talkAtTheEnding,
                    session.TalkTime, completedAt - session.ConnectedAt!.Value,
                    session.Events.Count(e => e.Type == CallSessionEventType.Unhold),
                    CallSessionSnapshot.FromSession(session).HoldStartedAt);
            });

        swallowed.Should().BeEmpty();
        return ended!;
    }

    private sealed record EndedCall(
        CallSessionState State,
        TimeSpan HoldAtTheEnding,
        TimeSpan HoldLater,
        TimeSpan? TalkAtTheEnding,
        TimeSpan? TalkLater,
        TimeSpan ConnectedFor,
        int Unholds,
        DateTimeOffset? StoredHoldStartedAt);
}
