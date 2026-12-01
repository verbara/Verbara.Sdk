using System.Globalization;
using System.Text;

namespace Verbara.Sdk.Resilience.Tests.Interleaving;

/// <summary>The invariants the search checks, each the negation of a defect this type has had.</summary>
internal static class Invariant
{
    /// <summary>Quiescent: open with no opening time.</summary>
    public const string Dead = "dead";

    /// <summary>Quiescent: half-open with no probe time.</summary>
    public const string HalfOpenWithoutProbeTime = "halfopen-without-probe-time";

    /// <summary>Quiescent: <c>ShouldAllow</c> alone, two and four windows later, both reject.</summary>
    public const string Stuck = "stuck";

    /// <summary>An operation moved the opening time, the circuit is open at it, and the operation did not report a trip.</summary>
    public const string UncountedReopening = "uncounted-reopening";

    /// <summary>A trip left an opening time whose window has elapsed and that it did not read itself.</summary>
    public const string ReopenedWithAnElapsedWindow = "reopened-with-an-elapsed-window-it-did-not-read";

    /// <summary>An admission returned a reading older than the clock when its slot was taken.</summary>
    public const string AdmittedOnAReadingOlderThanItsSlot = "admitted-on-a-reading-older-than-its-slot";

    /// <summary>Two probe admissions less than a window apart with no close or counted re-open between.</summary>
    public const string TwoProbesInOneWindow = "two-probes-in-one-window";

    /// <summary>The same, on a trace in which a lost confirm admitted a call.</summary>
    public const string TwoProbesInOneWindowViaClearedConfirm = "two-probes-in-one-window/via-cleared-confirm";
}

/// <summary>How the two-probes ghost counts an admission returned while the circuit is closed.</summary>
internal enum ProbeCounting
{
    /// <summary>An admission returned on a closed circuit is not a probe: every call is admitted there.</summary>
    NonClosedOnly,

    /// <summary>Every admission is a probe, the closed-circuit ones included (the control for the rule above).</summary>
    EveryAdmission,
}

/// <summary>One bounded search: a start state, one operation sequence per thread, and the environment's budget.</summary>
internal sealed record Scenario(StartState Start, string[] Threads, int Ticks, int Throws)
{
    public override string ToString() =>
        StartName(Start) + " " + string.Join('|', Threads);

    public static string StartName(StartState start) => start switch
    {
        StartState.Closed => "closed",
        StartState.Tripped => "tripped",
        _ => "halfopen",
    };
}

/// <summary>A violated invariant's first (shortest) trace in one run.</summary>
internal readonly record struct Violation(int Length, string Trace);

/// <summary>The result of one run.</summary>
internal sealed record RunResult(long States, IReadOnlyDictionary<string, Violation> Violations);

/// <summary>A violated invariant across a set of runs: how many runs report it, and the shortest trace among them.</summary>
internal sealed record ViolationSummary(int Runs, Scenario Shortest, Violation Trace);

/// <summary>The result of a set of runs.</summary>
internal sealed record SearchResult(string Model, string Bounds, int Runs, long States, IReadOnlyDictionary<string, ViolationSummary> Violations)
{
    /// <summary>The run count per violated invariant.</summary>
    public IReadOnlyDictionary<string, int> RunsPerInvariant =>
        Violations.ToDictionary(v => v.Key, v => v.Value.Runs, StringComparer.Ordinal);

    public override string ToString()
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"== {Model} ({Bounds}): {Runs} runs, {States} states");
        if (Violations.Count == 0)
            text.Append("\n   no violation");
        foreach (var (name, summary) in Violations.OrderBy(v => v.Key, StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture, $"\n   {name,-28} {summary.Runs,4} runs; shortest: {summary.Shortest}");
            text.Append("\n      ").Append(summary.Trace.Trace);
        }

        return text.ToString();
    }
}

/// <summary>
/// Explicit-state interleaving search over an <see cref="IBreakerModel"/>. Breadth-first over (shared words, ghosts,
/// clock ticks and faults left, each thread's operation index, step and locals), each state expanded once, so every
/// interleaving within the bounds is covered and the first violation found per invariant has a shortest trace. A port
/// of an independent reference implementation: the same moves in the same order and the same state content, so the
/// same states, the same violations and the same first traces.
/// </summary>
internal static class InterleavingChecker
{
    /// <summary>The bounds of every search; a widening is a change to these constants.</summary>
    internal static class Bounds
    {
        /// <summary>Two threads: up to this many operations per thread.</summary>
        public const int TwoThreadOperationsPerThread = 3;

        /// <summary>Up to this many operations in all, two threads or three.</summary>
        public const int OperationsInAll = 4;

        /// <summary>Clock ticks for the two-thread pairs.</summary>
        public const int TwoThreadTicks = 4;

        /// <summary>Clock ticks for the longer two-thread scenarios, which have no clock fault.</summary>
        public const int LongScenarioTicks = 5;

        /// <summary>Three threads: up to this many operations per thread.</summary>
        public const int ThreeThreadOperationsPerThread = 2;

        /// <summary>Clock ticks for the three-thread sets.</summary>
        public const int ThreeThreadTicks = 3;

        /// <summary>Clock reads that may throw, per run.</summary>
        public const int ClockFaults = 1;

        /// <summary>The longer two-thread scenarios, run from every start state.</summary>
        public static readonly string[][] LongScenarios =
        [
            ["F", "SFA"],
            ["F", "SFAA"],
            ["A", "FSFA"],
            ["F", "AFA"],
        ];
    }

    private const string Operations = "ASF";
    private const int TickMove = -1;

    private static readonly StartState[] StartStates = [StartState.Closed, StartState.Tripped, StartState.HalfOpen];

    /// <summary>The two-thread runs from one start state: 159 pairs and the four longer scenarios.</summary>
    public static IReadOnlyList<Scenario> TwoThreadScenarios(StartState start)
    {
        var sequences = Sequences(Bounds.TwoThreadOperationsPerThread);
        var scenarios = new List<Scenario>();
        for (var a = 0; a < sequences.Count; a++)
        {
            for (var b = a; b < sequences.Count; b++)
            {
                if (sequences[a].Length + sequences[b].Length <= Bounds.OperationsInAll)
                    scenarios.Add(new Scenario(start, [sequences[a], sequences[b]], Bounds.TwoThreadTicks, Bounds.ClockFaults));
            }
        }

        foreach (var threads in Bounds.LongScenarios)
            scenarios.Add(new Scenario(start, threads, Bounds.LongScenarioTicks, 0));
        return scenarios;
    }

    /// <summary>The two-thread runs from every start state.</summary>
    public static IReadOnlyList<Scenario> TwoThreadScenarios() => [.. StartStates.SelectMany(TwoThreadScenarios)];

    /// <summary>The three-thread runs from one start state: 64 sets.</summary>
    public static IReadOnlyList<Scenario> ThreeThreadScenarios(StartState start)
    {
        var sequences = Sequences(Bounds.ThreeThreadOperationsPerThread);
        var scenarios = new List<Scenario>();
        for (var a = 0; a < sequences.Count; a++)
        {
            for (var b = a; b < sequences.Count; b++)
            {
                for (var c = b; c < sequences.Count; c++)
                {
                    if (sequences[a].Length + sequences[b].Length + sequences[c].Length <= Bounds.OperationsInAll)
                    {
                        scenarios.Add(new Scenario(
                            start, [sequences[a], sequences[b], sequences[c]], Bounds.ThreeThreadTicks, Bounds.ClockFaults));
                    }
                }
            }
        }

        return scenarios;
    }

    /// <summary>The three-thread runs from every start state.</summary>
    public static IReadOnlyList<Scenario> ThreeThreadScenarios() => [.. StartStates.SelectMany(ThreeThreadScenarios)];

    /// <summary>Runs every scenario (in parallel; each run is independent) and sums them in scenario order.</summary>
    public static SearchResult Search(
        IBreakerModel model,
        IReadOnlyList<Scenario> scenarios,
        int threshold,
        ProbeCounting counting = ProbeCounting.NonClosedOnly)
    {
        var results = new RunResult[scenarios.Count];
        Parallel.For(0, scenarios.Count, i => results[i] = Explore(model, scenarios[i], threshold, counting));

        long states = 0;
        var violations = new Dictionary<string, ViolationSummary>(StringComparer.Ordinal);
        for (var i = 0; i < results.Length; i++)
        {
            states += results[i].States;
            foreach (var (name, trace) in results[i].Violations)
            {
                violations[name] = violations.TryGetValue(name, out var seen)
                    ? seen with
                    {
                        Runs = seen.Runs + 1,
                        Shortest = trace.Length < seen.Trace.Length ? scenarios[i] : seen.Shortest,
                        Trace = trace.Length < seen.Trace.Length ? trace : seen.Trace,
                    }
                    : new ViolationSummary(1, scenarios[i], trace);
            }
        }

        var threads = scenarios.Count == 0 ? 0 : scenarios.Max(s => s.Threads.Length);
        var bounds = string.Create(
            CultureInfo.InvariantCulture,
            $"{threads} threads, threshold {threshold}{(counting == ProbeCounting.EveryAdmission ? ", every admission a probe" : string.Empty)}");
        return new SearchResult(model.Name, bounds, scenarios.Count, states, violations);
    }

    /// <summary>One run: every interleaving of <paramref name="scenario"/> within its bounds, breadth-first.</summary>
    public static RunResult Explore(IBreakerModel model, Scenario scenario, int threshold, ProbeCounting counting)
    {
        var threads = scenario.Threads;
        if (threads.Length > Slot.MaxThreads)
            throw new ArgumentException("At most three threads.", nameof(scenario));

        var start = Start(model, scenario);
        var seen = new HashSet<ModelState>(ModelStateComparer.Instance) { start };
        var states = new List<ModelState> { start };
        var parents = new List<int> { -1 };
        var moves = new List<int> { 0 }; // the move that first reached each state
        var viaCleared = new List<bool> { false }; // whether that first path holds a lost confirm that admitted
        var violations = new Dictionary<string, (int Parent, int Move, int Length)>(StringComparer.Ordinal);
        var depths = new List<int> { 0 };
        Span<int> next = stackalloc int[(2 * Slot.MaxThreads) + 1];

        for (var index = 0; index < states.Count; index++)
        {
            var current = states[index];
            var count = 0;
            for (var t = 0; t < threads.Length; t++)
            {
                var slots = Slot.Thread(t);
                int op = current[slots + Slot.OperationIndex];
                if (op < threads[t].Length)
                {
                    next[count++] = t << 1;
                    if (current[Slot.ThrowsLeft] > 0 && model.IsClockStep(threads[t][op], current[slots + Slot.Step]))
                        next[count++] = (t << 1) | 1;
                }
            }

            if (count == 0)
            {
                CheckQuiescent(model, current, index, depths[index], violations);
                continue;
            }

            if (current[Slot.TicksLeft] > 0)
                next[count++] = TickMove;

            foreach (var move in next[..count])
            {
                var successor = current;
                int code;
                if (move == TickMove)
                {
                    successor[Slot.Clock]++;
                    successor[Slot.TicksLeft]--;
                    code = MoveCode.Tick;
                }
                else
                {
                    code = Apply(model, threads, threshold, counting, ref successor, move, index, depths[index], viaCleared[index], violations);
                }

                if (seen.Add(successor))
                {
                    states.Add(successor);
                    parents.Add(index);
                    moves.Add(code);
                    viaCleared.Add(viaCleared[index] || MoveCode.Cleared(code));
                    depths.Add(depths[index] + 1);
                }
            }
        }

        var traces = violations.ToDictionary(
            v => v.Key,
            v => new Violation(v.Value.Length, Trace(parents, moves, v.Value.Parent, v.Value.Move)),
            StringComparer.Ordinal);
        return new RunResult(states.Count, traces);
    }

    /// <summary>
    /// Runs one schedule (a thread index per step, <c>-1</c> for a clock tick; a thread index plus 10 for a step whose
    /// clock read throws) and returns each step's label, as the traces spell them.
    /// </summary>
    public static IReadOnlyList<string> Replay(IBreakerModel model, Scenario scenario, int threshold, params int[] schedule) =>
        Replay(model, scenario, threshold, out _, schedule);

    /// <summary>As <see cref="Replay(IBreakerModel, Scenario, int, int[])"/>, also returning the state the schedule ends in.</summary>
    public static IReadOnlyList<string> Replay(
        IBreakerModel model, Scenario scenario, int threshold, out ModelState final, params int[] schedule)
    {
        var state = Start(model, scenario);
        var labels = new List<string>();
        var violations = new Dictionary<string, (int Parent, int Move, int Length)>(StringComparer.Ordinal);
        foreach (var entry in schedule)
        {
            if (entry == TickMove)
            {
                state[Slot.Clock]++;
                labels.Add("tick");
                continue;
            }

            var move = entry >= 10 ? ((entry - 10) << 1) | 1 : entry << 1;
            var code = Apply(model, scenario.Threads, threshold, ProbeCounting.NonClosedOnly, ref state, move, 0, 0, false, violations);
            labels.Add(MoveCode.Label(code));
        }

        final = state;
        return labels;
    }

    private static ModelState Start(IBreakerModel model, Scenario scenario)
    {
        var start = default(ModelState);
        model.Initialize(scenario.Start, ref start);
        start[Slot.LastProbeReading] = Value.None;
        start[Slot.OpeningWriter] = Value.None;
        start[Slot.TicksLeft] = (sbyte)scenario.Ticks;
        start[Slot.ThrowsLeft] = (sbyte)scenario.Throws;
        for (var t = 0; t < Slot.MaxThreads; t++)
            ResetThread(ref start, Slot.Thread(t), 0);
        return start;
    }

    private static void ResetThread(ref ModelState state, int slots, int operationIndex)
    {
        state[slots + Slot.OperationIndex] = (sbyte)operationIndex;
        state[slots + Slot.Step] = 0;
        for (var i = Slot.Now; i < Slot.ThreadSize; i++)
            state[slots + i] = Value.Absent;
    }

    // One thread's step, and the invariants checked at an operation's return.
    private static int Apply(
        IBreakerModel model,
        string[] threads,
        int threshold,
        ProbeCounting counting,
        ref ModelState s,
        int move,
        int parent,
        int depth,
        bool pathCleared,
        Dictionary<string, (int Parent, int Move, int Length)> violations)
    {
        var t = move >> 1;
        var clockThrows = (move & 1) != 0;
        var slots = Slot.Thread(t);
        int op = s[slots + Slot.OperationIndex];
        var operation = threads[t][op];
        int step = s[slots + Slot.Step];
        if (clockThrows)
            s[Slot.ThrowsLeft]--;

        var self = (sbyte)((t * 4) + op);
        var nextStep = model.Step(operation, ref s, slots, self, clockThrows, threshold, out var outcome);
        if (nextStep >= 0)
        {
            s[slots + Slot.Step] = (sbyte)nextStep;
            return MoveCode.Of(t, operation, step, clockThrows, default);
        }

        var code = MoveCode.Of(t, operation, step, clockThrows, outcome);
        var (phase, openedAt, _) = model.View(s);

        if (outcome.Kind == OutcomeKind.Trip
            && openedAt != Value.None
            && s[Slot.Clock] - openedAt >= ModelSteps.OpenWindow
            && openedAt != s[slots + Slot.Now]
            && openedAt != s[slots + Slot.Now2])
        {
            Note(violations, Invariant.ReopenedWithAnElapsedWindow, parent, code, depth + 1);
        }

        if (outcome.Kind is OutcomeKind.Trip or OutcomeKind.Close)
            s[Slot.LastProbeReading] = Value.None;

        if (outcome.Kind != OutcomeKind.Trip
            && s[slots + Slot.Wrote] != Value.Absent
            && phase == Phase.Open
            && openedAt == s[slots + Slot.Wrote]
            && s[Slot.OpeningWriter] == self)
        {
            Note(violations, Invariant.UncountedReopening, parent, code, depth + 1);
        }

        if (outcome.Kind == OutcomeKind.Admit
            && s[slots + Slot.Take] != Value.Absent
            && outcome.At < s[slots + Slot.Take])
        {
            Note(violations, Invariant.AdmittedOnAReadingOlderThanItsSlot, parent, code, depth + 1);
        }

        // An admission returned on a closed circuit is not a probe: every call is admitted there.
        if (outcome.Kind == OutcomeKind.Admit && (counting == ProbeCounting.EveryAdmission || phase != Phase.Closed))
        {
            var last = s[Slot.LastProbeReading];
            if (last != Value.None && Math.Abs(outcome.At - last) < ModelSteps.OpenWindow)
            {
                var name = pathCleared || outcome.Cleared
                    ? Invariant.TwoProbesInOneWindowViaClearedConfirm
                    : Invariant.TwoProbesInOneWindow;
                Note(violations, name, parent, code, depth + 1);
            }

            s[Slot.LastProbeReading] = (sbyte)outcome.At;
        }

        ResetThread(ref s, slots, op + 1);
        return code;
    }

    private static void CheckQuiescent(
        IBreakerModel model, ModelState s, int index, int depth, Dictionary<string, (int Parent, int Move, int Length)> violations)
    {
        var (phase, openedAt, probeAt) = model.View(s);
        if (phase == Phase.Open && openedAt == Value.None)
            Note(violations, Invariant.Dead, index, -1, depth);
        if (phase == Phase.HalfOpen && probeAt == Value.None)
            Note(violations, Invariant.HalfOpenWithoutProbeTime, index, -1, depth);
        if (Alone(model, s, s[Slot.Clock] + (2 * ModelSteps.OpenWindow)) == OutcomeKind.Reject
            && Alone(model, s, s[Slot.Clock] + (4 * ModelSteps.OpenWindow)) == OutcomeKind.Reject)
        {
            Note(violations, Invariant.Stuck, index, -1, depth);
        }
    }

    // ShouldAllow alone, at the given clock, with nothing else running.
    private static OutcomeKind Alone(IBreakerModel model, ModelState s, int clock)
    {
        s[Slot.Clock] = (sbyte)clock;
        var slots = Slot.Thread(0);
        ResetThread(ref s, slots, 0);
        while (true)
        {
            var next = model.Step('A', ref s, slots, Value.None, clockThrows: false, threshold: 1, out var outcome);
            if (next < 0)
                return outcome.Kind;
            s[slots + Slot.Step] = (sbyte)next;
        }
    }

    // Breadth-first: the first violation of each invariant is a shortest one.
    private static void Note(Dictionary<string, (int Parent, int Move, int Length)> violations, string name, int parent, int move, int length)
    {
        if (!violations.TryGetValue(name, out var seen) || length < seen.Length)
            violations[name] = (parent, move, length);
    }

    private static string Trace(List<int> parents, List<int> moves, int parent, int last)
    {
        var labels = new List<string>();
        if (last != -1)
            labels.Add(MoveCode.Label(last));
        for (var p = parent; p > 0; p = parents[p])
            labels.Add(MoveCode.Label(moves[p]));
        labels.Reverse();
        return string.Join(' ', labels);
    }

    private static List<string> Sequences(int maxLength)
    {
        var all = new List<string>();
        var previous = new List<string> { string.Empty };
        for (var length = 1; length <= maxLength; length++)
        {
            var current = new List<string>();
            foreach (var prefix in previous)
            {
                foreach (var operation in Operations)
                    current.Add(prefix + operation);
            }

            all.AddRange(current);
            previous = current;
        }

        return all;
    }

    // A move packed in an int: thread, operation, step, clock fault, and the return when the step returned.
    private static class MoveCode
    {
        public const int Tick = 1 << 30;

        public static int Of(int thread, char operation, int step, bool clockThrows, Outcome outcome) =>
            thread
            | (Operations.IndexOf(operation, StringComparison.Ordinal) << 2)
            | (step << 4)
            | ((clockThrows ? 1 : 0) << 10)
            | ((int)outcome.Kind << 11)
            | ((outcome.At & 0x1F) << 15)
            | ((outcome.Cleared ? 1 : 0) << 20);

        public static bool Cleared(int code) => code != Tick && ((code >> 20) & 1) != 0;

        public static string Label(int code)
        {
            if (code == Tick)
                return "tick";
            var thread = code & 3;
            var operation = Operations[(code >> 2) & 3];
            var step = (code >> 4) & 0x3F;
            var label = string.Create(
                CultureInfo.InvariantCulture, $"{thread}:{operation}@{step}{(((code >> 10) & 1) != 0 ? "!" : string.Empty)}");
            var kind = (OutcomeKind)((code >> 11) & 0xF);
            if (kind == OutcomeKind.None)
                return label;
            var at = (code >> 15) & 0x1F;
            var result = kind switch
            {
                OutcomeKind.Closed => "closed",
                OutcomeKind.DeadAdmit => "deadadmit",
                OutcomeKind.Throw => "throw",
                OutcomeKind.Reject => "rej",
                OutcomeKind.Admit => string.Create(CultureInfo.InvariantCulture, $"adm/{at}") + (Cleared(code) ? "/cleared" : string.Empty),
                OutcomeKind.Noop => "noop",
                OutcomeKind.Close => "close",
                _ => "trip",
            };
            return label + "=" + result;
        }
    }
}
