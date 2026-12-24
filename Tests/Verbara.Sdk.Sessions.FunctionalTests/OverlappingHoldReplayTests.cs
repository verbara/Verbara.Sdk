using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Ami.Events.Base;
using Verbara.Sdk.Sessions.FunctionalTests.Infrastructure;
using Verbara.Sdk.Sessions.Serialization;

namespace Verbara.Sdk.Sessions.FunctionalTests;

/// <summary>
/// The overlapping-hold captures (step <c>h2-1</c> of <c>Recordings/asterisk-ami/overlapping-hold-and-caller-cause-*</c>,
/// Asterisk 22.12.0, 23.6.0 and 24.0.0) replayed through the server's own observer: both channels of a connected call
/// are put on hold, the second before any end of hold of the first, and both stay held until the call ends. The call is
/// announced on hold once, its hold time runs from the first hold and stops at the ending, and nothing resumes it. The
/// shape has no end of hold, so it pins the ending only: the previous release passes it too.
/// </summary>
/// <remarks>
/// Every input is a frame of the capture; nothing is composed. The replay runs at once, so the hold time it reads is the
/// wall-clock time of the replay, not the capture's; what the shape pins is the ending (both holds run to the hang-up).
/// Provenance of the recordings: <c>Verbara.Sdk.Live.Tests</c>, <c>CallerCauseEndingReplayTests</c>.
/// </remarks>
public sealed class OverlappingHoldReplayTests
{
    private const string Step = "h2-1";

    public static TheoryData<string> Captures => new(AmiCaptureReplay.OverlappingHoldCaptures);

    [Theory]
    [MemberData(nameof(Captures))]
    public async Task HoldTime_ShouldRunFromTheFirstHoldToTheEnding_WhenTheCapturedCallEndsWithTwoHoldsRunning(string fixture)
    {
        var frames = new List<ManagerEvent>();
        await foreach (var (_, evt) in AmiCaptureReplay.ReadStepsAsync(fixture, [Step]))
            frames.Add(evt);
        // The step also holds the driver's own originated leg, a call of its own: the call under test is the one whose
        // channels the first hold names.
        var call = frames.OfType<HoldEvent>().First().Linkedid;
        var ofCall = frames.Where(f => f is ChannelEventBase c && c.Linkedid == call).ToList();
        var holds = ofCall.OfType<HoldEvent>().Select(h => h.UniqueId!).ToList();
        var firstHangup = ofCall.FindIndex(f => f is HangupEvent);
        var holdsBeforeHangup = ofCall.Take(firstHangup).OfType<HoldEvent>().Select(h => h.UniqueId).Distinct().Count();

        CallSession? ended = null;
        TimeSpan holdAtTheEnding = default, holdLater = default;
        int held = 0, resumed = 0;
        var swallowed = await AmiCaptureReplay.ReplayStepsAsync(fixture, [Step],
            probe => probe.Manager.Events.Subscribe(new Counter(e =>
            {
                if (e is CallHeldEvent) Interlocked.Increment(ref held);
                if (e is CallResumedEvent) Interlocked.Increment(ref resumed);
            })),
            probe =>
            {
                ended = probe.Manager.GetRecentCompleted()
                    .Single(s => s.Participants.Any(p => p.UniqueId == holds[0]));
                holdAtTheEnding = ended.HoldTime;
                var spin = new SpinWait();
                while (DateTimeOffset.UtcNow <= ended.CompletedAt!.Value)
                    spin.SpinOnce();
                holdLater = ended.HoldTime;
            });

        using var scope = new AssertionScope();
        holdsBeforeHangup.Should().Be(2, "{0}: two channels of the call are held before any hang-up", fixture);
        ofCall.OfType<UnholdEvent>().Should().BeEmpty("{0}: no hold ends before the call does", fixture);
        swallowed.Should().BeEmpty();
        ended!.State.Should().Be(CallSessionState.Completed);
        held.Should().Be(1, "the second channel's hold joins the running one");
        resumed.Should().Be(0, "no end of hold was reported");
        holdAtTheEnding.Should().BeGreaterThan(TimeSpan.Zero);
        holdLater.Should().Be(holdAtTheEnding, "the ending stopped both holds");
        CallSessionSnapshot.FromSession(ended).HoldStartedAt.Should().BeNull("no hold runs past the ending");
    }

    private sealed class Counter(Action<SessionDomainEvent> count) : IObserver<SessionDomainEvent>
    {
        public void OnNext(SessionDomainEvent value) => count(value);

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }
}
