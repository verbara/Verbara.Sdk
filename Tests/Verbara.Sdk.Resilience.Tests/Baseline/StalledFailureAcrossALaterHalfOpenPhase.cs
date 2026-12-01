using FluentAssertions;
using HookClock = Verbara.Sdk.Resilience.Tests.CircuitBreakerHalfOpenTests.HookClock;

namespace Verbara.Sdk.Resilience.Tests.Baseline;

/// <summary>
/// One schedule, run on the real breaker and on the frozen copy of the base: on a half-open circuit with threshold 1 whose
/// probe is admitted, a failure reads that phase and the clock and stalls; meanwhile a success closes the circuit, a failure
/// trips it, an open window passes and a new probe is admitted; then the stalled failure resumes.
/// </summary>
internal sealed class StalledFailureAcrossALaterHalfOpenPhase
{
    private static readonly TimeSpan Window = CircuitGaugeReadsRealStateTests.OpenWindow;

    private readonly HookClock _clock;
    private readonly Func<TimeSpan, TimeProvider, bool> _shouldAllow;
    private readonly Action _recordSuccess;
    private readonly Func<int, TimeProvider, bool> _recordFailureReportingTrip;

    private StalledFailureAcrossALaterHalfOpenPhase(
        HookClock clock,
        Func<TimeSpan, TimeProvider, bool> shouldAllow,
        Action recordSuccess,
        Func<int, TimeProvider, bool> recordFailureReportingTrip)
    {
        _clock = clock;
        _shouldAllow = shouldAllow;
        _recordSuccess = recordSuccess;
        _recordFailureReportingTrip = recordFailureReportingTrip;
    }

    /// <summary>Whether the failure that tripped the closed circuit inside the stall reported the trip.</summary>
    public bool Tripped { get; private set; }

    /// <summary>When that trip opened the circuit.</summary>
    public DateTimeOffset TrippedAt { get; private set; }

    /// <summary>Whether the new probe was admitted.</summary>
    public bool NewProbeAdmitted { get; private set; }

    /// <summary>When the new probe was admitted.</summary>
    public DateTimeOffset NewProbeAt { get; private set; }

    /// <summary>Trips the circuit and admits its probe, so the circuit is half-open.</summary>
    public static StalledFailureAcrossALaterHalfOpenPhase Prepare(
        HookClock clock,
        Action<int, TimeProvider> recordFailure,
        Func<TimeSpan, TimeProvider, bool> shouldAllow,
        Action recordSuccess,
        Func<int, TimeProvider, bool> recordFailureReportingTrip)
    {
        recordFailure(1, clock);
        clock.Now += Window;
        shouldAllow(Window, clock).Should().BeTrue("the open window has elapsed, so the probe is admitted");
        return new StalledFailureAcrossALaterHalfOpenPhase(clock, shouldAllow, recordSuccess, recordFailureReportingTrip);
    }

    /// <summary>What the other callers do while the failure is stalled.</summary>
    public void Others()
    {
        _recordSuccess();
        _clock.Now += TimeSpan.FromSeconds(1);
        TrippedAt = _clock.Now;
        Tripped = _recordFailureReportingTrip(1, _clock);
        _clock.Now += Window;
        NewProbeAt = _clock.Now;
        NewProbeAdmitted = _shouldAllow(Window, _clock);
    }
}
