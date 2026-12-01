using BenchmarkDotNet.Attributes;
using Verbara.Sdk.Resilience;

namespace Verbara.Sdk.Benchmarks;

/// <summary>
/// What <see cref="CircuitBreakerState"/> costs per call (<c>OperationsPerInvoke</c>). <see cref="ClosedPath"/> is the
/// path every call on a healthy dependency takes: <see cref="CircuitBreakerState.ShouldAllow"/> then
/// <see cref="CircuitBreakerState.RecordSuccess"/> on a closed circuit. <see cref="OpenCloseCycle"/> is one whole cycle
/// with a zero open window: a failure trips the circuit, the next call is admitted as its probe, and a success closes it;
/// its allocation per operation is what one cycle allocates. The clock advances one tick per reading and allocates
/// nothing, so both rows measure the breaker alone. Setup runs one cycle and fails if any step does not take the path
/// the row is named for.
/// </summary>
[MemoryDiagnoser]
public class CircuitBreakerBenchmark
{
    private const int N = 1000;
    private static readonly TimeSpan NoWindow = TimeSpan.Zero;
    private readonly SteppingClock _clock = new();
    private CircuitBreakerState _closed = null!;
    private CircuitBreakerState _cycling = null!;

    [GlobalSetup]
    public void Setup()
    {
        _closed = new CircuitBreakerState("closed");
        _cycling = new CircuitBreakerState("cycling");

        if (!_closed.ShouldAllow(NoWindow, _clock) || _closed.IsOpen)
            throw new InvalidOperationException("A closed circuit did not admit the call.");

        if (!_cycling.RecordFailureReportingTrip(1, _clock))
            throw new InvalidOperationException("The failure did not trip the circuit.");
        if (!_cycling.ShouldAllow(NoWindow, _clock))
            throw new InvalidOperationException("The probe was not admitted once the window had elapsed.");
        _cycling.RecordSuccess();
        if (_cycling.IsOpen || _cycling.OpenedAt is not null || !_cycling.ShouldAllow(NoWindow, _clock))
            throw new InvalidOperationException("The success did not close the circuit.");
    }

    /// <summary>One admission check and one success on a closed circuit.</summary>
    [Benchmark(Baseline = true, OperationsPerInvoke = N)]
    public int ClosedPath()
    {
        var admitted = 0;
        for (var i = 0; i < N; i++)
        {
            if (_closed.ShouldAllow(NoWindow, _clock))
                admitted++;
            _closed.RecordSuccess();
        }

        return admitted;
    }

    /// <summary>Trip, probe admission (claim and confirm) and close, once per operation.</summary>
    [Benchmark(OperationsPerInvoke = N)]
    public int OpenCloseCycle()
    {
        var moved = 0;
        for (var i = 0; i < N; i++)
        {
            if (_cycling.RecordFailureReportingTrip(1, _clock))
                moved++;
            if (_cycling.ShouldAllow(NoWindow, _clock))
                moved++;
            _cycling.RecordSuccess();
        }

        return moved;
    }

    // A clock that moves forward one tick per reading, so a zero open window has always elapsed, without allocating.
    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UnixEpoch.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(++_ticks, TimeSpan.Zero);
    }
}
