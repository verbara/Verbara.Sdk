using static Verbara.Sdk.Resilience.Tests.Interleaving.ModelSteps;

namespace Verbara.Sdk.Resilience.Tests.Interleaving;

/// <summary>What a confirm that lost its swap returns.</summary>
internal enum ConfirmRule
{
    /// <summary>The redesign's rule: admitted only when it finds the circuit closed (a success decided); open or half-open rejects.</summary>
    ClosedOnly,

    /// <summary>The first draft: every lost confirm rejects.</summary>
    Strict,

    /// <summary>Today's lenient rule: admitted unless it finds half-open, while less than a window has passed since the slot.</summary>
    Lenient,
}

/// <summary>Defects put back into <see cref="SnapshotModel"/> as negative controls.</summary>
[Flags]
internal enum SnapshotDefect
{
    None = 0,

    /// <summary>The claim admits at the reading it swapped with; no confirm.</summary>
    NoConfirm = 1,

    /// <summary>The half-open failure's swap compares the phase only (the ABA).</summary>
    PhaseOnlyFailureSwap = 2,

    /// <summary>The claim publishes half-open first and its probe time in a second write.</summary>
    TwoStepClaim = 4,

    /// <summary>The claim swaps without comparing.</summary>
    BlindClaim = 8,
}

/// <summary>
/// The redesign: phase, opening time and probe time in one immutable snapshot, every
/// transition one compare-exchange from the snapshot read, the confirm kept, and the open-circuit failure's
/// threshold-qualified clock read kept, followed by a re-read: when the circuit moved during that clock read, the failure
/// acts on what it finds, with a new clock reading. A new snapshot has a new identity, except the closed one, which is one
/// shared instance (identity 0) as in the code; equality is by identity and contents.
/// </summary>
internal sealed class SnapshotModel(ConfirmRule confirm = ConfirmRule.ClosedOnly, SnapshotDefect defect = SnapshotDefect.None)
    : IBreakerModel
{
    // Each a 4-slot snapshot copy (phase, opening time, probe time, identity).
    private const int SnapshotRead = Slot.ModelLocals;
    private const int Installed = Slot.ModelLocals + 4;

    // The identity of the one closed snapshot every close installs (and a closed start holds).
    private const sbyte SharedClosedIdentity = 0;

    public string Name => (confirm, defect) switch
    {
        (ConfirmRule.ClosedOnly, SnapshotDefect.None) => "e2-closed-confirm-static-open-reread",
        (ConfirmRule.Strict, SnapshotDefect.None) => "e2-strict-confirm-sor",
        (ConfirmRule.Lenient, SnapshotDefect.None) => "e2-today-confirm-sor",
        (_, SnapshotDefect.NoConfirm) => "e2-no-confirm-sor",
        (_, SnapshotDefect.PhaseOnlyFailureSwap) => "e2-phase-only-sor",
        (_, SnapshotDefect.TwoStepClaim) => "e2-two-step-sor",
        (_, SnapshotDefect.BlindClaim) => "x-blind-sor",
        _ => "e2-" + confirm + "-" + defect + "-sor",
    };

    public void Initialize(StartState start, ref ModelState state)
    {
        state[Slot.SnapshotCounter] = 0;
        switch (start)
        {
            case StartState.Closed:
                Write(ref state, Slot.Snapshot, Phase.Closed, Value.None, Value.None, SharedClosedIdentity);
                break;
            case StartState.Tripped:
                state[Slot.Clock] = OpenWindow;
                state[Slot.Failures] = 1;
                Write(ref state, Slot.Snapshot, Phase.Open, 0, Value.None, 0);
                break;
            case StartState.HalfOpen:
                state[Slot.Clock] = OpenWindow;
                state[Slot.Failures] = 1;
                Write(ref state, Slot.Snapshot, Phase.HalfOpen, 0, OpenWindow, 0);
                break;
        }
    }

    public bool IsClockStep(char operation, int step) => operation switch
    {
        'A' => step is 1 or 3,
        'F' => step is 2 or 4 or 6,
        _ => false,
    };

    public (sbyte Phase, sbyte OpenedAt, sbyte ProbeAt) View(in ModelState state) =>
        (state[Slot.Snapshot], state[Slot.Snapshot + 1], state[Slot.Snapshot + 2]);

    public int Step(char operation, ref ModelState state, int thread, sbyte self, bool clockThrows, int threshold, out Outcome outcome)
    {
        outcome = default;
        return operation switch
        {
            'A' => Admit(ref state, thread, clockThrows, out outcome),
            'S' => Succeed(ref state, thread, out outcome),
            _ => Fail(ref state, thread, clockThrows, threshold, out outcome),
        };
    }

    // ShouldAllow: read (0), clock and window test (1), claim or hand-over swap (2), confirm's clock (3), confirm (4).
    private int Admit(ref ModelState s, int t, bool clockThrows, out Outcome o)
    {
        o = default;
        var read = t + SnapshotRead;
        var installed = t + Installed;
        switch (s[t + Slot.Step])
        {
            case 0:
                Copy(ref s, Slot.Snapshot, read);
                if (s[read] == Phase.Closed)
                    return Return(out o, OutcomeKind.Closed);
                return 1;
            case 1:
                {
                    if (clockThrows)
                        return Return(out o, OutcomeKind.Throw);
                    s[t + Slot.Now] = s[Slot.Clock];
                    var since = s[read] == Phase.Open ? s[read + 1] : s[read + 2];
                    if (since == Value.None || s[t + Slot.Now] - since < OpenWindow)
                        return Return(out o, OutcomeKind.Reject);
                    return 2;
                }
            case 2:
                if (!Same(ref s, Slot.Snapshot, read) && !defect.HasFlag(SnapshotDefect.BlindClaim))
                    return Return(out o, OutcomeKind.Reject);
                if (defect.HasFlag(SnapshotDefect.TwoStepClaim))
                {
                    Make(ref s, Phase.HalfOpen, s[read + 1], Value.None);
                    Copy(ref s, Slot.Snapshot, installed);
                    return 3;
                }

                Make(ref s, Phase.HalfOpen, s[read + 1], s[t + Slot.Now]);
                Copy(ref s, Slot.Snapshot, installed);
                s[t + Slot.Take] = s[Slot.Clock];
                if (defect.HasFlag(SnapshotDefect.NoConfirm))
                    return Return(out o, OutcomeKind.Admit, s[t + Slot.Now]);
                return 3;
            case 3:
                if (clockThrows)
                    return Return(out o, OutcomeKind.Throw);
                s[t + Slot.AdmittedAt] = s[Slot.Clock];
                return 4;
            case 4:
                {
                    int admittedAt = s[t + Slot.AdmittedAt];
                    if (!Same(ref s, Slot.Snapshot, installed))
                    {
                        var found = s[Slot.Snapshot];
                        var admitted = confirm switch
                        {
                            ConfirmRule.ClosedOnly => found == Phase.Closed,
                            ConfirmRule.Lenient => found != Phase.HalfOpen && admittedAt - s[installed + 2] < OpenWindow,
                            _ => false,
                        };
                        return admitted
                            ? Return(out o, OutcomeKind.Admit, admittedAt, cleared: true)
                            : Return(out o, OutcomeKind.Reject);
                    }

                    Make(ref s, Phase.HalfOpen, s[installed + 1], (sbyte)admittedAt);
                    return Return(out o, OutcomeKind.Admit, admittedAt);
                }
            default:
                throw new InvalidOperationException("No such step of ShouldAllow.");
        }
    }

    // RecordSuccessReportingClose: reset the count (0), then read (1) and swap to the shared closed snapshot (2), looping on a loss.
    private static int Succeed(ref ModelState s, int t, out Outcome o)
    {
        o = default;
        var read = t + SnapshotRead;
        switch (s[t + Slot.Step])
        {
            case 0:
                s[Slot.Failures] = 0;
                return 1;
            case 1:
                if (s[Slot.Snapshot] == Phase.Closed)
                    return Return(out o, OutcomeKind.Noop);
                Copy(ref s, Slot.Snapshot, read);
                return 2;
            case 2:
                if (!Same(ref s, Slot.Snapshot, read))
                    return 1;
                Write(ref s, Slot.Snapshot, Phase.Closed, Value.None, Value.None, SharedClosedIdentity);
                return Return(out o, OutcomeKind.Close);
            default:
                throw new InvalidOperationException("No such step of RecordSuccess.");
        }
    }

    // RecordFailureReportingTrip: count (0), read (1); half-open: clock (2), swap or re-read (3); closed at the threshold:
    // clock (4), swap (5); open at the threshold: clock (6), re-read (7): unchanged, nothing moves; moved, back to the read (1)
    // with the failure's own count, so a closed circuit trips through 4 and 5 and a half-open one re-opens through 2 and 3.
    private int Fail(ref ModelState s, int t, bool clockThrows, int threshold, out Outcome o)
    {
        o = default;
        var read = t + SnapshotRead;
        switch (s[t + Slot.Step])
        {
            case 0:
                s[Slot.Failures]++;
                s[t + Slot.FailureCount] = s[Slot.Failures];
                return 1;
            case 1:
                Copy(ref s, Slot.Snapshot, read);
                if (s[read] == Phase.HalfOpen)
                    return 2;
                if (s[t + Slot.FailureCount] < threshold)
                    return Return(out o, OutcomeKind.Noop);
                return s[read] == Phase.Open ? 6 : 4;
            case 2:
                if (clockThrows)
                    return Return(out o, OutcomeKind.Throw);
                s[t + Slot.Now] = s[Slot.Clock];
                return 3;
            case 3:
                {
                    var phaseOnly = defect.HasFlag(SnapshotDefect.PhaseOnlyFailureSwap);
                    if (phaseOnly ? s[Slot.Snapshot] != s[read] : !Same(ref s, Slot.Snapshot, read))
                        return 1;
                    var openedAt = phaseOnly ? s[Slot.Snapshot + 1] : s[read + 1];
                    Make(ref s, Phase.Open, Math.Max(openedAt, s[t + Slot.Now]), Value.None);
                    return Return(out o, OutcomeKind.Trip);
                }
            case 4:
                if (clockThrows)
                    return Return(out o, OutcomeKind.Throw);
                s[t + Slot.Now] = s[Slot.Clock];
                return 5;
            case 5:
                if (!Same(ref s, Slot.Snapshot, read) || s[Slot.Snapshot] != Phase.Closed)
                    return Return(out o, OutcomeKind.Noop);
                Make(ref s, Phase.Open, s[t + Slot.Now], Value.None);
                return Return(out o, OutcomeKind.Trip);
            case 6:
                return clockThrows ? Return(out o, OutcomeKind.Throw) : 7;
            case 7:
                return Same(ref s, Slot.Snapshot, read) ? Return(out o, OutcomeKind.Noop) : 1;
            default:
                throw new InvalidOperationException("No such step of RecordFailure.");
        }
    }

    // A new snapshot, with a new identity, installed as the shared one.
    private static void Make(ref ModelState s, sbyte phase, sbyte openedAt, sbyte probeAt)
    {
        s[Slot.SnapshotCounter]++;
        Write(ref s, Slot.Snapshot, phase, openedAt, probeAt, s[Slot.SnapshotCounter]);
    }

    private static void Write(ref ModelState s, int at, sbyte phase, sbyte openedAt, sbyte probeAt, sbyte identity)
    {
        s[at] = phase;
        s[at + 1] = openedAt;
        s[at + 2] = probeAt;
        s[at + 3] = identity;
    }

    private static void Copy(ref ModelState s, int from, int to)
    {
        for (var i = 0; i < 4; i++)
            s[to + i] = s[from + i];
    }

    private static bool Same(ref ModelState s, int a, int b) =>
        s[a] == s[b] && s[a + 1] == s[b + 1] && s[a + 2] == s[b + 2] && s[a + 3] == s[b + 3];
}
