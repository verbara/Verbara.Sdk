using Verbara.Sdk.Resilience.Diagnostics;

namespace Verbara.Sdk.Resilience;

/// <summary>
/// Per-key circuit breaker state. Thread-safe via <see cref="Interlocked"/> primitives
/// and <see cref="Volatile"/> reads/writes — no <c>lock</c>s are taken.
/// </summary>
/// <remarks>
/// State transitions follow the classic closed → open → half-open → closed cycle:
/// <list type="bullet">
///   <item><c>RecordFailure</c> increments the failure counter; when the threshold is
///     reached, a closed circuit opens and <see cref="OpenedAt"/> is set from the injected
///     <see cref="TimeProvider"/>.</item>
///   <item>Once the open window has elapsed, the first <c>ShouldAllow</c> returns <see langword="true"/>
///     and takes the circuit's one probe: the circuit is half-open, and every other <c>ShouldAllow</c>
///     returns <see langword="false"/> until a result is recorded or a further open window has passed
///     since the probe was admitted.</item>
///   <item>A failure recorded while half-open re-opens the circuit at once, whatever the threshold,
///     for a full open window from that failure.</item>
///   <item><c>RecordSuccess</c> resets the failure counter and closes the circuit, from open or half-open.</item>
/// </list>
/// A result does not carry the identity of the call that was admitted: whichever failure or success is
/// recorded while the circuit is half-open decides it.
/// </remarks>
public sealed class CircuitBreakerState
{
    private const int Closed = 0;
    private const int Open = 1;
    private const int HalfOpen = 2;

    // Ticks (UTC) with long.MinValue as "none".
    private const long NullTicksSentinel = long.MinValue;

    // The phase, the last opening time and the probe's admission time, which only change together: every transition
    // installs a new snapshot by one compare-exchange from the exact snapshot it read, so a phase never exists without
    // its time, and a call that read an earlier open or half-open phase cannot act on a later one, even one with the
    // same phase (every open and half-open snapshot is a new object). One shared closed snapshot keeps a close, and
    // the closed path, free of allocation.
    private sealed class Snapshot(int phase, long openedAtTicks, long probeAtTicks)
    {
        public readonly int Phase = phase;
        public readonly long OpenedAtTicks = openedAtTicks;
        public readonly long ProbeAtTicks = probeAtTicks;
    }

    private static readonly Snapshot ClosedSnapshot = new(Closed, NullTicksSentinel, NullTicksSentinel);

    // Separate from the snapshot: it changes on every failure, and folding it in would allocate on the closed path.
    private int _consecutiveFailures;
    private Snapshot _snapshot = ClosedSnapshot;

    /// <summary>
    /// Creates a new circuit state for the given logical key (node id, provider name, etc.).
    /// </summary>
    /// <param name="key">Non-null key used for metrics tagging and log context.</param>
    public CircuitBreakerState(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Key = key;
    }

    /// <summary>The logical key this state represents.</summary>
    public string Key { get; }

    /// <summary>Current consecutive failure count (atomic read). Only a success clears it.</summary>
    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    /// <summary>
    /// Whether the circuit is open. A half-open circuit, whose probe has been admitted, is not open, so a caller
    /// comparing this around <see cref="RecordFailure"/> sees a failed probe as an opening.
    /// </summary>
    public bool IsOpen => Volatile.Read(ref _snapshot).Phase == Open;

    /// <summary>
    /// The <see cref="TimeProvider"/>-based timestamp when the circuit was last opened. A half-open circuit keeps
    /// it; a success clears it.
    /// </summary>
    public DateTimeOffset? OpenedAt
    {
        get
        {
            var ticks = Volatile.Read(ref _snapshot).OpenedAtTicks;
            return ticks == NullTicksSentinel
                ? null
                : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Admits a call: returns <see langword="true"/> when the circuit is closed, and, once the open window has
    /// elapsed, to exactly one caller, whose call becomes the circuit's probe. A <see langword="true"/> past the
    /// window is not a question: it takes the probe, and every other call is rejected until that call's result
    /// is recorded through <see cref="RecordSuccess"/> or <see cref="RecordFailure"/>, or until a further
    /// <paramref name="openDuration"/> has passed since the probe was admitted. A caller that records nothing
    /// therefore leaves the circuit rejecting for up to one more window. Returns <see langword="false"/> while
    /// the circuit is open within <paramref name="openDuration"/> and while a probe holds the slot.
    /// </summary>
    /// <remarks>
    /// A call that takes the slot reads the clock once more before it returns, and its probe's window runs from that
    /// reading. When the circuit has moved in between, the call is decided by what it finds: a circuit a success
    /// closed admits it, as it admits every call; a circuit a failure re-opened, or a slot another call has taken
    /// over, rejects it.
    /// </remarks>
    public bool ShouldAllow(TimeSpan openDuration, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);

        var seen = Volatile.Read(ref _snapshot);
        if (seen.Phase == Closed)
            return true;

        // The clock is read before the swap: a clock that throws leaves the circuit as it was. Open: the window runs from
        // the opening; half-open: from the probe's admission, and a probe that has reported nothing for a whole window
        // hands its slot on, to one winner.
        var nowTicks = time.GetUtcNow().UtcTicks;
        var sinceTicks = seen.Phase == Open ? seen.OpenedAtTicks : seen.ProbeAtTicks;
        if (!WindowHasElapsed(sinceTicks, openDuration, nowTicks))
            return false;

        var claimed = new Snapshot(HalfOpen, seen.OpenedAtTicks, nowTicks);
        if (Interlocked.CompareExchange(ref _snapshot, claimed, seen) != seen)
            return false;

        return ConfirmProbe(claimed, time);
    }

    // The probe's window runs from the last clock reading its admission took. The reading that passed the window test
    // was taken before the slot was won, and a caller stalled in between would hold a slot that is already old; so the
    // clock is read again once the slot is held, and the probe time moves to that reading. The slot already carries the
    // earlier reading: a clock that throws here leaves a slot that expires, never half-open with no probe time. A lost
    // swap is read as it stands: a success closed the circuit, and this call runs on a closed circuit, admitted as every
    // call there is; a failure re-opened it, or another call took the slot over, and this call is rejected.
    private bool ConfirmProbe(Snapshot claimed, TimeProvider time)
    {
        var admittedAtTicks = time.GetUtcNow().UtcTicks;
        var confirmed = new Snapshot(HalfOpen, claimed.OpenedAtTicks, admittedAtTicks);
        var found = Interlocked.CompareExchange(ref _snapshot, confirmed, claimed);
        return found == claimed || found.Phase == Closed;
    }

    /// <summary>
    /// Reads the state of the circuit now, without changing it: <see cref="ResilienceMetrics.CircuitStateValue.Closed"/>
    /// when it is closed, <see cref="ResilienceMetrics.CircuitStateValue.Open"/> while it is open within its window, and
    /// <see cref="ResilienceMetrics.CircuitStateValue.HalfOpen"/> from the end of that window until a probe's result is
    /// recorded, for the whole time a probe is in flight.
    /// </summary>
    /// <remarks>
    /// Only <see cref="ShouldAllow"/> admits and takes the probe. This read never does, so any number of reads leaves
    /// the failure count, <see cref="IsOpen"/>, <see cref="OpenedAt"/> and the admission of the next call as they were.
    /// </remarks>
    internal ResilienceMetrics.CircuitStateValue ReadState(TimeSpan openDuration, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);

        var seen = Volatile.Read(ref _snapshot);
        if (seen.Phase == Closed)
            return ResilienceMetrics.CircuitStateValue.Closed;

        if (seen.Phase == HalfOpen)
            return ResilienceMetrics.CircuitStateValue.HalfOpen;

        return WindowHasElapsed(seen.OpenedAtTicks, openDuration, time.GetUtcNow().UtcTicks)
            ? ResilienceMetrics.CircuitStateValue.HalfOpen
            : ResilienceMetrics.CircuitStateValue.Open;
    }

    // The one window test: ShouldAllow and ReadState must agree at the boundary.
    private static bool WindowHasElapsed(long sinceTicks, TimeSpan openDuration, long nowTicks) =>
        nowTicks - sinceTicks >= openDuration.Ticks;

    /// <summary>Resets the failure counter and closes the circuit, from open or half-open.</summary>
    public void RecordSuccess() => RecordSuccessReportingClose();

    /// <summary>
    /// Does what <see cref="RecordSuccess"/> does, and returns <see langword="true"/> only for the one call that
    /// moved the circuit out of open or half-open, so that a close can be counted once.
    /// </summary>
    internal bool RecordSuccessReportingClose()
    {
        Interlocked.Exchange(ref _consecutiveFailures, 0);

        while (true)
        {
            var seen = Volatile.Read(ref _snapshot);
            if (seen.Phase == Closed)
                return false;

            if (Interlocked.CompareExchange(ref _snapshot, ClosedSnapshot, seen) == seen)
                return true;
        }
    }

    /// <summary>
    /// Records a failure. A failure recorded while the circuit is half-open re-opens it at once, whatever
    /// <paramref name="threshold"/>, and stores <see cref="OpenedAt"/> via the provided clock. Otherwise, if the
    /// cumulative failure count meets or exceeds <paramref name="threshold"/> and the circuit is closed, it opens
    /// and stores <see cref="OpenedAt"/>.
    /// </summary>
    public void RecordFailure(int threshold, TimeProvider time) => RecordFailureReportingTrip(threshold, time);

    /// <summary>
    /// Does what <see cref="RecordFailure"/> does, and returns <see langword="true"/> only for the one call
    /// that moved the circuit to open, from closed or from half-open, so that an opening is counted once
    /// however many failures land together. A failure on a circuit that is already open returns
    /// <see langword="false"/>. A failure that read the circuit open and finds it moved after its clock read acts on
    /// what it finds, with a new clock reading: a circuit a success closed is tripped (with the failure's own count,
    /// taken before that success reset it), and a circuit another call moved to half-open is re-opened for a full
    /// window, each returning <see langword="true"/> when its own swap wins; a circuit it finds open again returns
    /// <see langword="false"/>.
    /// </summary>
    /// <param name="threshold">Consecutive failures that open a closed circuit; at least 1.</param>
    /// <param name="time">The clock the opening time is read from.</param>
    /// <returns><see langword="true"/> when this failure opened the circuit.</returns>
    public bool RecordFailureReportingTrip(int threshold, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        if (threshold < 1)
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "Threshold must be >= 1.");

        var failures = Interlocked.Increment(ref _consecutiveFailures);

        while (true)
        {
            var seen = Volatile.Read(ref _snapshot);

            // Every clock read below precedes the swap that publishes it: a clock that throws leaves the circuit as it was.
            if (seen.Phase == HalfOpen)
            {
                // Re-open the half-open phase this failure read, for a full window from a reading taken after it read
                // that phase, and never earlier than its opening. A failure whose read is out of date, after a re-open, a
                // new claim, a hand-over or a close, loses the swap and acts on what it reads next, with a new reading.
                var reopenedAtTicks = time.GetUtcNow().UtcTicks;
                var reopened = new Snapshot(Open, Math.Max(seen.OpenedAtTicks, reopenedAtTicks), NullTicksSentinel);
                if (Interlocked.CompareExchange(ref _snapshot, reopened, seen) == seen)
                    return true;

                continue;
            }

            if (failures < threshold)
                return false;

            var openedAtTicks = time.GetUtcNow().UtcTicks;

            // An open circuit stays as it is; the reading is still taken, so a clock that throws here propagates. If the
            // circuit moved during that reading (a success closed it, or another call took the probe), act on what is
            // there now, with a new reading.
            if (seen.Phase == Open)
            {
                if (Volatile.Read(ref _snapshot) != seen)
                    continue;
                return false;
            }

            // Closed → open, by one winner, from the closed circuit this failure read.
            var opened = new Snapshot(Open, openedAtTicks, NullTicksSentinel);
            return Interlocked.CompareExchange(ref _snapshot, opened, seen) == seen;
        }
    }
}
