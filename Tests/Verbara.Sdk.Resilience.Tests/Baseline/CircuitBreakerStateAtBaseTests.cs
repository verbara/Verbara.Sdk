using FluentAssertions;
using HookClock = Verbara.Sdk.Resilience.Tests.CircuitBreakerHalfOpenTests.HookClock;
using Xunit;

namespace Verbara.Sdk.Resilience.Tests.Baseline;

/// <summary>
/// Frozen negative controls on <see cref="CircuitBreakerStateAtBase"/>, a test-only copy of the breaker before its phase and
/// times moved into one snapshot, with one hook in the gap the clock cannot reach.
/// </summary>
public sealed class CircuitBreakerStateAtBaseTests
{
    private static readonly TimeSpan Window = CircuitGaugeReadsRealStateTests.OpenWindow;

    [Fact]
    public void RecordFailure_ShouldReopenFromTheTripsElapsedTime_WhenAFailureStalledAfterClearingItsProbeTimeAcrossALaterHalfOpenPhase()
    {
        var clock = new HookClock();
        var state = new CircuitBreakerStateAtBase("k");
        var run = StalledFailureAcrossALaterHalfOpenPhase.Prepare(
            clock,
            state.RecordFailure,
            state.ShouldAllow,
            state.RecordSuccess,
            state.RecordFailureReportingTrip);

        // The stalled failure has read the half-open phase and the clock, and cleared its probe time; the rest runs there.
        state.AfterProbeClear = run.Others;
        var reopened = state.RecordFailureReportingTrip(1, clock);

        run.Tripped.Should().BeTrue("the failure inside the stall trips the closed circuit");
        run.NewProbeAdmitted.Should().BeTrue("an open window passed since that trip");
        reopened.Should().BeTrue("the base swaps the later half-open phase to open");
        state.OpenedAt.Should().Be(run.TrippedAt, "the base keeps the trip's opening time, a window old");
        state.ShouldAllow(Window, clock).Should().BeTrue("the base re-opened from an elapsed time, so the next call is admitted at once");
    }

    [Fact]
    public void RecordFailure_ShouldReopenFromAReadingAfterTheNewPhase_WhenAFailureStalledAtItsClockReadAcrossALaterHalfOpenPhase()
    {
        var clock = new HookClock();
        var state = new CircuitBreakerStateAtBase("k");
        var run = StalledFailureAcrossALaterHalfOpenPhase.Prepare(
            clock,
            state.RecordFailure,
            state.ShouldAllow,
            state.RecordSuccess,
            state.RecordFailureReportingTrip);

        // Green control: a stall at the clock read sits before the probe-time clear, which then loses and reads again,
        // so it is not the regression.
        clock.Hook = run.Others;
        var reopened = state.RecordFailureReportingTrip(1, clock);

        run.Tripped.Should().BeTrue("the failure inside the stall trips the closed circuit");
        run.NewProbeAdmitted.Should().BeTrue("an open window passed since that trip");
        reopened.Should().BeTrue("the stalled failure re-opens the half-open circuit of the new probe");
        state.OpenedAt.Should().NotBeNull();
        state.OpenedAt!.Value.Should().BeOnOrAfter(run.NewProbeAt, "the opening time is a reading taken after the failure saw the new phase");
        state.ShouldAllow(Window, clock).Should().BeFalse("the re-opened circuit is within its open window");
    }
}
