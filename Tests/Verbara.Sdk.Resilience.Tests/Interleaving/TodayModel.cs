using static Verbara.Sdk.Resilience.Tests.Interleaving.ModelSteps;

namespace Verbara.Sdk.Resilience.Tests.Interleaving;

/// <summary>Defects put back into <see cref="TodayModel"/> as negative controls.</summary>
[Flags]
internal enum TodayDefect
{
    None = 0,

    /// <summary>The closed trip swaps the phase before it reads the clock (the order before the clock-throw fix).</summary>
    ClockAfterSwap = 1,

    /// <summary>The closed trip writes the opening time before it swaps the phase.</summary>
    TimeFirst = 2,

    /// <summary>A half-open failure with no probe time still raises the opening time.</summary>
    NoProbeTimeGuard = 4,

    /// <summary>A probe slot never expires.</summary>
    NoSlotExpiry = 8,
}

/// <summary>
/// The four-word breaker of the branch base, one step per shared access, transcribed from
/// <c>src/Verbara.Sdk.Resilience/CircuitBreakerState.cs</c> (phase, opening time, probe time and failure count, each its
/// own interlocked word). The step numbers are the reference implementation's, so traces read the same.
/// </summary>
internal sealed class TodayModel(TodayDefect defect = TodayDefect.None) : IBreakerModel
{
    private const int OpenedRead = Slot.ModelLocals;
    private const int Held = Slot.ModelLocals + 1;
    private const int ProbeRead = Slot.ModelLocals + 2;
    private const int Current = Slot.ModelLocals + 3;

    public string Name => defect switch
    {
        TodayDefect.None => "now",
        TodayDefect.ClockAfterSwap => "now-clock-after-cas",
        TodayDefect.TimeFirst => "now-time-first",
        TodayDefect.NoProbeTimeGuard => "now-no-r5",
        TodayDefect.NoSlotExpiry => "now-no-expiry",
        _ => "now-" + defect,
    };

    public void Initialize(StartState start, ref ModelState state)
    {
        state[Slot.Phase] = Phase.Closed;
        state[Slot.OpenedAt] = Value.None;
        state[Slot.ProbeAt] = Value.None;
        switch (start)
        {
            case StartState.Tripped:
                state[Slot.Clock] = OpenWindow;
                state[Slot.Failures] = 1;
                state[Slot.Phase] = Phase.Open;
                state[Slot.OpenedAt] = 0;
                break;
            case StartState.HalfOpen:
                state[Slot.Clock] = OpenWindow;
                state[Slot.Failures] = 1;
                state[Slot.Phase] = Phase.HalfOpen;
                state[Slot.OpenedAt] = 0;
                state[Slot.ProbeAt] = OpenWindow;
                break;
        }
    }

    public bool IsClockStep(char operation, int step) => operation switch
    {
        'A' => step is 2 or 11 or 20,
        'F' => step is 3 or 31 or 51,
        _ => false,
    };

    public (sbyte Phase, sbyte OpenedAt, sbyte ProbeAt) View(in ModelState state) =>
        (state[Slot.Phase], state[Slot.OpenedAt], state[Slot.ProbeAt]);

    public int Step(char operation, ref ModelState state, int thread, sbyte self, bool clockThrows, int threshold, out Outcome outcome)
    {
        outcome = default;
        return operation switch
        {
            'A' => Admit(ref state, thread, clockThrows, out outcome),
            'S' => Succeed(ref state, thread, out outcome),
            _ => Fail(ref state, thread, self, clockThrows, threshold, out outcome),
        };
    }

    // ShouldAllow: TryClaimProbe (steps 1-6), TryTakeExpiredProbe (10-12), ConfirmProbe (20-21).
    private int Admit(ref ModelState s, int t, bool clockThrows, out Outcome o)
    {
        o = default;
        switch (s[t + Slot.Step])
        {
            case 0:
                {
                    var phase = s[Slot.Phase];
                    if (phase == Phase.Closed)
                        return Return(out o, OutcomeKind.Closed);
                    return phase == Phase.Open ? 1 : 10;
                }
            case 1:
                s[t + OpenedRead] = s[Slot.OpenedAt];
                if (s[t + OpenedRead] == Value.None)
                    return Return(out o, OutcomeKind.DeadAdmit);
                return 2;
            case 2:
                if (clockThrows)
                    return Return(out o, OutcomeKind.Throw);
                s[t + Slot.Now] = s[Slot.Clock];
                if (s[t + Slot.Now] - s[t + OpenedRead] < OpenWindow)
                    return Return(out o, OutcomeKind.Reject);
                return 3;
            case 3:
                if (s[Slot.Phase] != Phase.Open)
                    return Return(out o, OutcomeKind.Reject);
                s[Slot.Phase] = Phase.HalfOpen;
                s[t + Slot.Take] = s[Slot.Clock];
                return 4;
            case 4:
                return s[Slot.OpenedAt] != s[t + OpenedRead] ? 5 : 6;
            case 5:
                if (s[Slot.Phase] == Phase.HalfOpen)
                    s[Slot.Phase] = Phase.Open;
                return Return(out o, OutcomeKind.Reject);
            case 6:
                s[Slot.ProbeAt] = s[t + Slot.Now];
                s[t + Held] = s[t + Slot.Now];
                return 20;
            case 10:
                s[t + ProbeRead] = s[Slot.ProbeAt];
                if (s[t + ProbeRead] == Value.None)
                    return Return(out o, OutcomeKind.Reject);
                return 11;
            case 11:
                if (clockThrows)
                    return Return(out o, OutcomeKind.Throw);
                s[t + Slot.Now] = s[Slot.Clock];
                if (defect.HasFlag(TodayDefect.NoSlotExpiry) || s[t + Slot.Now] - s[t + ProbeRead] < OpenWindow)
                    return Return(out o, OutcomeKind.Reject);
                return 12;
            case 12:
                if (s[Slot.ProbeAt] != s[t + ProbeRead])
                    return Return(out o, OutcomeKind.Reject);
                s[Slot.ProbeAt] = s[t + Slot.Now];
                s[t + Held] = s[t + Slot.Now];
                s[t + Slot.Take] = s[Slot.Clock];
                return 20;
            case 20:
                if (clockThrows)
                    return Return(out o, OutcomeKind.Throw);
                s[t + Slot.AdmittedAt] = s[Slot.Clock];
                return 21;
            case 21:
                {
                    var seen = s[Slot.ProbeAt];
                    int admittedAt = s[t + Slot.AdmittedAt];
                    if (seen == s[t + Held])
                    {
                        s[Slot.ProbeAt] = (sbyte)admittedAt;
                        return Return(out o, OutcomeKind.Admit, admittedAt);
                    }

                    if (seen == Value.None && !(admittedAt - s[t + Held] >= OpenWindow))
                        return Return(out o, OutcomeKind.Admit, admittedAt, cleared: true);
                    return Return(out o, OutcomeKind.Reject);
                }
            default:
                throw new InvalidOperationException("No such step of ShouldAllow.");
        }
    }

    // RecordSuccessReportingClose: four exchanges, the phase last.
    private static int Succeed(ref ModelState s, int t, out Outcome o)
    {
        o = default;
        switch (s[t + Slot.Step])
        {
            case 0:
                s[Slot.OpenedAt] = Value.None;
                return 1;
            case 1:
                s[Slot.ProbeAt] = Value.None;
                return 2;
            case 2:
                s[Slot.Failures] = 0;
                return 3;
            case 3:
                {
                    var old = s[Slot.Phase];
                    s[Slot.Phase] = Phase.Closed;
                    return Return(out o, old != Phase.Closed ? OutcomeKind.Close : OutcomeKind.Noop);
                }
            default:
                throw new InvalidOperationException("No such step of RecordSuccess.");
        }
    }

    // RecordFailureReportingTrip: the half-open loop (1-8, RaiseOpenedAt one compare-exchange per step 6), the closed
    // rule (30-33), and the defects' orders (40-41, 50-51).
    private int Fail(ref ModelState s, int t, sbyte self, bool clockThrows, int threshold, out Outcome o)
    {
        o = default;
        switch (s[t + Slot.Step])
        {
            case 0:
                s[Slot.Failures]++;
                s[t + Slot.FailureCount] = s[Slot.Failures];
                return 1;
            case 1:
                return s[Slot.Phase] == Phase.HalfOpen ? 2 : 30;
            case 2:
                s[t + ProbeRead] = s[Slot.ProbeAt];
                if (s[t + ProbeRead] == Value.None && !defect.HasFlag(TodayDefect.NoProbeTimeGuard))
                    return 30;
                return 3;
            case 3:
                if (clockThrows)
                    return Return(out o, OutcomeKind.Throw);
                s[t + Slot.Now] = s[Slot.Clock];
                return 4;
            case 4:
                if (s[Slot.ProbeAt] != s[t + ProbeRead])
                    return 1;
                s[Slot.ProbeAt] = Value.None;
                s[t + Current] = Value.None;
                return 5;
            case 5:
                s[t + Current] = s[Slot.OpenedAt];
                return 6;
            case 6:
                {
                    var current = s[t + Current];
                    if (current == Value.None || current >= s[t + Slot.Now])
                        return 8;
                    if (s[Slot.OpenedAt] == current)
                    {
                        s[Slot.OpenedAt] = s[t + Slot.Now];
                        s[t + Slot.Wrote] = s[t + Slot.Now];
                        s[Slot.OpeningWriter] = self;
                        return 8;
                    }

                    s[t + Current] = s[Slot.OpenedAt];
                    return 6;
                }
            case 8:
                if (s[Slot.Phase] == Phase.HalfOpen)
                {
                    s[Slot.Phase] = Phase.Open;
                    return Return(out o, OutcomeKind.Trip);
                }

                return 30;
            case 30:
                if (s[t + Slot.FailureCount] < threshold)
                    return Return(out o, OutcomeKind.Noop);
                return defect.HasFlag(TodayDefect.ClockAfterSwap) ? 50 : 31;
            case 31:
                if (clockThrows)
                    return Return(out o, OutcomeKind.Throw);
                s[t + Slot.Now2] = s[Slot.Clock];
                return defect.HasFlag(TodayDefect.TimeFirst) ? 40 : 32;
            case 32:
                if (s[Slot.Phase] != Phase.Closed)
                    return Return(out o, OutcomeKind.Noop);
                s[Slot.Phase] = Phase.Open;
                return 33;
            case 33:
                s[Slot.OpenedAt] = s[t + Slot.Now2];
                s[t + Slot.Wrote] = s[t + Slot.Now2];
                s[Slot.OpeningWriter] = self;
                return Return(out o, OutcomeKind.Trip);
            case 40:
                s[Slot.OpenedAt] = s[t + Slot.Now2];
                s[t + Slot.Wrote] = s[t + Slot.Now2];
                s[Slot.OpeningWriter] = self;
                return 41;
            case 41:
                if (s[Slot.Phase] != Phase.Closed)
                    return Return(out o, OutcomeKind.Noop);
                s[Slot.Phase] = Phase.Open;
                return Return(out o, OutcomeKind.Trip);
            case 50:
                if (s[Slot.Phase] != Phase.Closed)
                    return Return(out o, OutcomeKind.Noop);
                s[Slot.Phase] = Phase.Open;
                return 51;
            case 51:
                if (clockThrows)
                    return Return(out o, OutcomeKind.Throw);
                s[t + Slot.Now2] = s[Slot.Clock];
                return 33;
            default:
                throw new InvalidOperationException("No such step of RecordFailure.");
        }
    }
}
