namespace Verbara.Sdk.Resilience.Tests.Interleaving;

/// <summary>The state a search starts from.</summary>
internal enum StartState
{
    /// <summary>Closed, no failures, clock 0.</summary>
    Closed,

    /// <summary>Open since 0 with one failure, clock one open window later.</summary>
    Tripped,

    /// <summary>Half-open with a probe admitted at the current clock, one open window after it opened.</summary>
    HalfOpen,
}

/// <summary>What an operation returned.</summary>
internal enum OutcomeKind
{
    /// <summary>The operation has not returned (a step inside it).</summary>
    None = 0,

    /// <summary><c>ShouldAllow</c> on a closed circuit: admitted, not a probe.</summary>
    Closed,

    /// <summary><c>ShouldAllow</c> found open with no opening time (today's model only).</summary>
    DeadAdmit,

    /// <summary>The clock threw at this step; the exception propagates.</summary>
    Throw,

    /// <summary><c>ShouldAllow</c> rejected the call.</summary>
    Reject,

    /// <summary><c>ShouldAllow</c> admitted the call as a probe, at <see cref="Outcome.At"/>.</summary>
    Admit,

    /// <summary>A result that moved nothing it reports.</summary>
    Noop,

    /// <summary><c>RecordSuccess</c> moved the circuit to closed.</summary>
    Close,

    /// <summary><c>RecordFailure</c> moved the circuit to open.</summary>
    Trip,
}

/// <summary>An operation's return: its kind, the admission's clock reading and whether a lost confirm admitted it.</summary>
internal readonly record struct Outcome(OutcomeKind Kind, int At = 0, bool Cleared = false);

/// <summary>
/// A transcription of the breaker as atomic steps. Each step is one shared read, write, exchange or compare-exchange, or
/// one clock read; <c>A</c> is <c>ShouldAllow</c>, <c>S</c> is <c>RecordSuccess</c>, <c>F</c> is <c>RecordFailure</c>.
/// Implementations are stateless, so one instance serves every search in parallel.
/// </summary>
internal interface IBreakerModel
{
    /// <summary>The variant's name, as the reference implementation of the search spells it.</summary>
    string Name { get; }

    /// <summary>Writes the start state's shared words.</summary>
    void Initialize(StartState start, ref ModelState state);

    /// <summary>Whether the step <paramref name="step"/> of <paramref name="operation"/> reads the clock (and may throw).</summary>
    bool IsClockStep(char operation, int step);

    /// <summary>
    /// Runs one step of <paramref name="operation"/> for the thread whose slots start at <paramref name="thread"/>.
    /// Returns the next step, or -1 when the operation returned, with <paramref name="outcome"/> set.
    /// </summary>
    int Step(char operation, ref ModelState state, int thread, sbyte self, bool clockThrows, int threshold, out Outcome outcome);

    /// <summary>The phase, opening time and probe time the circuit shows.</summary>
    (sbyte Phase, sbyte OpenedAt, sbyte ProbeAt) View(in ModelState state);
}

/// <summary>Shared by both models.</summary>
internal static class ModelSteps
{
    /// <summary>The open window, in clock units.</summary>
    public const int OpenWindow = 2;

    public static int Return(out Outcome outcome, OutcomeKind kind, int at = 0, bool cleared = false)
    {
        outcome = new Outcome(kind, at, cleared);
        return -1;
    }
}
