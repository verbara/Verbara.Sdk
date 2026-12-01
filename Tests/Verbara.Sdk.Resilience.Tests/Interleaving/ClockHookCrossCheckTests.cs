using System.Text;
using FluentAssertions;
using Verbara.Sdk.Resilience.Diagnostics;
using Xunit;

namespace Verbara.Sdk.Resilience.Tests.Interleaving;

/// <summary>
/// The drift guard between <see cref="SnapshotModel"/> and <see cref="CircuitBreakerState"/>. Every read-to-swap gap of
/// <c>ShouldAllow</c> and <c>RecordFailure</c> holds a clock read, so a clock whose reading runs other operations reaches
/// those gaps on the real type. Each schedule chooses, at every clock read, how far the clock moves, and whether the read
/// throws or runs a sequence of operations before or after it takes its reading, nested up to two levels. The same choices
/// drive the model, stepped one atomic step at a time, and the two must agree on where the clock reads fall, on every
/// return, on the final phase, opening time and probe time, and on the failure count. A schedule the model cannot
/// reproduce fails the test, so the model cannot drift from the code silently.
/// </summary>
public sealed class ClockHookCrossCheckTests(ITestOutputHelper output)
{
    // The schedule bounds: operations besides the one under test, clock units the schedule may move, clock faults.
    private const int InnerOperations = 3;
    private const int Ticks = 4;
    private const int Throws = 1;

    // An operation running at this depth inside clock reads runs no further operations from its own reads.
    private const int MaxDepth = 2;

    private const int MaxMismatchesReported = 5;

    private static readonly SnapshotModel Model = new();

    private static readonly string[] Sequences = ["A", "S", "F", "AA", "AS", "AF", "SA", "SS", "SF", "FA", "FS", "FF"];

    [Fact]
    public void CrossCheck_ShouldMatchTheModel_WhenNestedSchedulesStartFromAClosedCircuit()
    {
        var result = CrossCheckAll(StartState.Closed);

        result.Schedules.Should().Be(result.Matched, result.Report);
    }

    [Fact]
    public void CrossCheck_ShouldMatchTheModel_WhenNestedSchedulesStartFromATrippedCircuit()
    {
        var result = CrossCheckAll(StartState.Tripped);

        result.Schedules.Should().Be(result.Matched, result.Report);
        result.OpenRowFoundClosed.Should().BePositive("the schedules reach a success closing the circuit during an open-circuit failure's clock read");
        result.OpenRowFoundHalfOpen.Should().BePositive("the schedules reach a call taking the probe during an open-circuit failure's clock read");
    }

    [Fact]
    public void CrossCheck_ShouldMatchTheModel_WhenNestedSchedulesStartFromAHalfOpenCircuit()
    {
        var result = CrossCheckAll(StartState.HalfOpen);

        result.Schedules.Should().Be(result.Matched, result.Report);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CrossCheck_ShouldTripTheClosedCircuitOnBoth_WhenASuccessClosesItDuringAnOpenCircuitFailuresClockRead(int threshold)
    {
        // The failure reads open; its clock read runs a success (closed), then the failure re-reads and trips.
        var real = RunReal(StartState.Tripped, threshold, 'F', [BeforeChoice("S")]);
        var model = RunModel(StartState.Tripped, threshold, 'F', [BeforeChoice("S")]);

        real.ToString().Should().Be(model.ToString());
        model.Returns.Should().Be("1S=T 0F=T");
        model.Final.Should().Be("O@2 probe- failures=0");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CrossCheck_ShouldReopenTheCircuitOnBoth_WhenAnotherCallTakesTheProbeDuringAnOpenCircuitFailuresClockRead(int threshold)
    {
        // The failure reads open; its clock read runs a call that takes the probe (half-open), then the failure re-reads
        // and re-opens the circuit for a full window from a new reading.
        var real = RunReal(StartState.Tripped, threshold, 'F', [BeforeChoice("A")]);
        var model = RunModel(StartState.Tripped, threshold, 'F', [BeforeChoice("A")]);

        real.ToString().Should().Be(model.ToString());
        model.Returns.Should().Be("1A=T 0F=T");
        model.Final.Should().Be("O@2 probe- failures=2");
    }

    private CrossCheckResult CrossCheckAll(StartState start)
    {
        var total = new CrossCheckResult();
        foreach (var threshold in new[] { 1, 2 })
        {
            foreach (var operation in new[] { 'A', 'S', 'F' })
            {
                var result = CrossCheck(start, threshold, operation);
                output.WriteLine(
                    $"{start} threshold {threshold} {operation}: {result.Schedules} schedules, {result.Matched} matched, " +
                    $"open row moved to closed {result.OpenRowFoundClosed}, to half-open {result.OpenRowFoundHalfOpen}");
                total.Add(result);
            }
        }

        output.WriteLine($"{start}: {total.Schedules} schedules");
        return total;
    }

    // Every schedule within the bounds, depth first: run the real type with a prefix of choices (later reads take choice
    // 0), then advance the last choice that has a successor.
    private static CrossCheckResult CrossCheck(StartState start, int threshold, char operation)
    {
        var result = new CrossCheckResult();
        var prefix = new List<int>();
        while (true)
        {
            var real = RunReal(start, threshold, operation, prefix);
            var model = RunModel(start, threshold, operation, prefix);
            result.Schedules++;
            result.OpenRowFoundClosed += model.OpenRowFoundClosed;
            result.OpenRowFoundHalfOpen += model.OpenRowFoundHalfOpen;
            if (real == model)
                result.Matched++;
            else if (result.Mismatches.Count < MaxMismatchesReported)
                result.Mismatches.Add($"{start} threshold {threshold} {operation} [{string.Join(',', real.Taken)}]: real {real} model {model}");

            var i = real.Taken.Count - 1;
            while (i >= 0 && real.Taken[i] + 1 >= real.Widths[i])
                i--;
            if (i < 0)
                return result;

            prefix = [.. real.Taken.Take(i), real.Taken[i] + 1];
        }
    }

    private static RunResult RunReal(StartState start, int threshold, char operation, IReadOnlyList<int> prefix)
    {
        var run = new RealRun(start, threshold, new ChoiceCursor(prefix));
        run.Run(operation);
        return run.Result();
    }

    private static RunResult RunModel(StartState start, int threshold, char operation, IReadOnlyList<int> prefix)
    {
        var run = new ModelRun(start, threshold, new ChoiceCursor(prefix));
        run.Run(operation, depth: 0);
        return run.Result();
    }

    // The index, in the first clock read's options, of "move nothing and run this sequence before the reading".
    private static int BeforeChoice(string sequence) =>
        ChoiceCursor.Options(0, InnerOperations, Ticks, Throws).FindIndex(c => c is { Advance: 0, Kind: HookKind.Before } && c.Sequence == sequence);

    private enum HookKind
    {
        Read,
        Throw,
        Before,
        After,
    }

    private readonly record struct ClockChoice(int Advance, HookKind Kind, string Sequence);

    // The choices a schedule makes at its clock reads, in order, with the budgets they consume. The real run and the
    // model run each get their own cursor over the same prefix, so they consume the same choices only if their clock
    // reads fall at the same places.
    private sealed class ChoiceCursor(IReadOnlyList<int> prefix)
    {
        private int _operationsLeft = InnerOperations;
        private int _ticksLeft = Ticks;
        private int _throwsLeft = Throws;

        public List<int> Taken { get; } = [];

        public List<int> Widths { get; } = [];

        public static List<ClockChoice> Options(int depth, int operationsLeft, int ticksLeft, int throwsLeft)
        {
            var options = new List<ClockChoice>();
            for (var advance = 0; advance <= Math.Min(2, ticksLeft); advance++)
            {
                options.Add(new ClockChoice(advance, HookKind.Read, ""));
                if (throwsLeft > 0)
                    options.Add(new ClockChoice(advance, HookKind.Throw, ""));
                if (depth >= MaxDepth)
                    continue;
                foreach (var sequence in Sequences)
                {
                    if (sequence.Length > operationsLeft)
                        continue;
                    options.Add(new ClockChoice(advance, HookKind.Before, sequence));
                    options.Add(new ClockChoice(advance, HookKind.After, sequence));
                }
            }

            return options;
        }

        public ClockChoice Next(int depth)
        {
            var options = Options(depth, _operationsLeft, _ticksLeft, _throwsLeft);
            var index = Taken.Count < prefix.Count ? prefix[Taken.Count] : 0;
            Taken.Add(index);
            Widths.Add(options.Count);
            var choice = options[index];
            _ticksLeft -= choice.Advance;
            _operationsLeft -= choice.Sequence.Length;
            if (choice.Kind == HookKind.Throw)
                _throwsLeft--;
            return choice;
        }
    }

    // What a run shows: where its clock reads fell (depth and operation), each operation's return in the order the
    // operations returned, and the final circuit. Equality is on those three; the choices taken and the open-row counters
    // (the model's, read only to show coverage) are not compared.
    private sealed record RunResult(
        string Reads, string Returns, string Final, IReadOnlyList<int> Taken, IReadOnlyList<int> Widths, int OpenRowFoundClosed = 0, int OpenRowFoundHalfOpen = 0)
    {
        public bool Equals(RunResult? other) =>
            other is not null && Reads == other.Reads && Returns == other.Returns && Final == other.Final;

        public override int GetHashCode() => HashCode.Combine(Reads, Returns, Final);

        public override string ToString() => $"reads [{Reads}] returns [{Returns}] final [{Final}]";
    }

    private static string Describe(int phase, int openedAt, int probeAt, int failures) =>
        $"{"COH"[phase]}@{(openedAt < 0 ? "-" : openedAt.ToString(System.Globalization.CultureInfo.InvariantCulture))} " +
        $"probe{(probeAt < 0 ? "-" : probeAt.ToString(System.Globalization.CultureInfo.InvariantCulture))} failures={failures}";

    private sealed class ClockFault() : InvalidOperationException("clock");

    // The real type, under a clock whose every reading consumes the schedule's next choice.
    private sealed class RealRun : TimeProvider
    {
        private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private static readonly TimeSpan Unit = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan Window = Unit * ModelSteps.OpenWindow;

        private readonly CircuitBreakerState _state = new("cross-check");
        private readonly int _threshold;
        private readonly ChoiceCursor _cursor;
        private readonly Stack<char> _running = new();
        private readonly StringBuilder _reads = new();
        private readonly StringBuilder _returns = new();
        private int _units;

        public RealRun(StartState start, int threshold, ChoiceCursor cursor)
        {
            _threshold = threshold;
            _cursor = cursor;
            var setup = new FakeTimeProvider(Epoch);
            if (start == StartState.Closed)
                return;

            _state.RecordFailureReportingTrip(1, setup).Should().BeTrue();
            setup.Advance(Window);
            _units = ModelSteps.OpenWindow;
            if (start == StartState.HalfOpen)
                _state.ShouldAllow(Window, setup).Should().BeTrue();
        }

        public override DateTimeOffset GetUtcNow()
        {
            var depth = _running.Count - 1;
            _reads.Append(depth).Append(_running.Peek()).Append(' ');
            var choice = _cursor.Next(depth);
            _units += choice.Advance;
            var now = Epoch + (Unit * _units);
            switch (choice.Kind)
            {
                case HookKind.Throw:
                    throw new ClockFault();
                case HookKind.Before:
                    RunAll(choice.Sequence);
                    return Epoch + (Unit * _units);
                case HookKind.After:
                    RunAll(choice.Sequence);
                    return now;
                default:
                    return now;
            }
        }

        public void Run(char operation)
        {
            var depth = _running.Count;
            _running.Push(operation);
            string returned;
            try
            {
                var value = operation switch
                {
                    'A' => _state.ShouldAllow(Window, this),
                    'S' => _state.RecordSuccessReportingClose(),
                    _ => _state.RecordFailureReportingTrip(_threshold, this),
                };
                returned = value ? "T" : "F";
            }
            catch (ClockFault)
            {
                returned = "X";
            }

            _running.Pop();
            _returns.Append(depth).Append(operation).Append('=').Append(returned).Append(' ');
        }

        public RunResult Result()
        {
            var failures = _state.ConsecutiveFailures;
            var phase = _state.IsOpen ? Phase.Open
                : _state.ReadState(Window, Fixed(_units)) == ResilienceMetrics.CircuitStateValue.Closed ? Phase.Closed
                : Phase.HalfOpen;
            var openedAt = _state.OpenedAt is { } opened ? (int)((opened - Epoch).Ticks / Unit.Ticks) : Value.None;
            return new RunResult(
                _reads.ToString().TrimEnd(),
                _returns.ToString().TrimEnd(),
                Describe(phase, openedAt, phase == Phase.HalfOpen ? ProbeTime() : Value.None, failures),
                _cursor.Taken,
                _cursor.Widths);
        }

        // The probe time of a half-open circuit, read through the public contract: ShouldAllow rejects, and moves nothing,
        // until a full window after the probe's admission, so the first reading it admits at is one window after it. The
        // circuit is not used again.
        private int ProbeTime()
        {
            for (var units = 0; ; units++)
            {
                if (_state.ShouldAllow(Window, Fixed(units)))
                    return units - ModelSteps.OpenWindow;
            }
        }

        private void RunAll(string sequence)
        {
            foreach (var operation in sequence)
                Run(operation);
        }

        private static FixedClock Fixed(int units) => new(Epoch + (Unit * units));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // The model, one atomic step at a time: at each clock step the same choice is taken, the clock moves, and the
    // sequence runs on the next thread to completion before (or after) the step that reads the clock.
    private sealed class ModelRun
    {
        private readonly int _threshold;
        private readonly ChoiceCursor _cursor;
        private readonly StringBuilder _reads = new();
        private readonly StringBuilder _returns = new();
        private ModelState _state;
        private int _openRowFoundClosed;
        private int _openRowFoundHalfOpen;

        public ModelRun(StartState start, int threshold, ChoiceCursor cursor)
        {
            _threshold = threshold;
            _cursor = cursor;
            Model.Initialize(start, ref _state);
            _state[Slot.LastProbeReading] = Value.None;
            _state[Slot.OpeningWriter] = Value.None;
        }

        public void Run(char operation, int depth)
        {
            var slots = Slot.Thread(depth);
            _state[slots + Slot.OperationIndex] = 0;
            _state[slots + Slot.Step] = 0;
            for (var i = Slot.Now; i < Slot.ThreadSize; i++)
                _state[slots + i] = Value.Absent;

            while (true)
            {
                int step = _state[slots + Slot.Step];
                var throws = false;
                var after = "";
                if (Model.IsClockStep(operation, step))
                {
                    _reads.Append(depth).Append(operation).Append(' ');
                    var choice = _cursor.Next(depth);
                    _state[Slot.Clock] += (sbyte)choice.Advance;
                    throws = choice.Kind == HookKind.Throw;
                    if (choice.Kind == HookKind.Before)
                        RunAll(choice.Sequence, depth + 1);
                    else if (choice.Kind == HookKind.After)
                        after = choice.Sequence;
                }

                var next = Model.Step(operation, ref _state, slots, Value.None, throws, _threshold, out var outcome);
                RunAll(after, depth + 1);
                if (operation == 'F' && step == 7 && next == 1)
                {
                    if (_state[Slot.Snapshot] == Phase.Closed)
                        _openRowFoundClosed++;
                    else if (_state[Slot.Snapshot] == Phase.HalfOpen)
                        _openRowFoundHalfOpen++;
                }

                if (next >= 0)
                {
                    _state[slots + Slot.Step] = (sbyte)next;
                    continue;
                }

                var returned = outcome.Kind switch
                {
                    OutcomeKind.Throw => "X",
                    OutcomeKind.Closed or OutcomeKind.Admit or OutcomeKind.Close or OutcomeKind.Trip => "T",
                    _ => "F",
                };
                _returns.Append(depth).Append(operation).Append('=').Append(returned).Append(' ');
                return;
            }
        }

        public RunResult Result()
        {
            var (phase, openedAt, probeAt) = Model.View(_state);
            return new RunResult(
                _reads.ToString().TrimEnd(),
                _returns.ToString().TrimEnd(),
                Describe(phase, openedAt, probeAt, _state[Slot.Failures]),
                _cursor.Taken,
                _cursor.Widths,
                _openRowFoundClosed,
                _openRowFoundHalfOpen);
        }

        private void RunAll(string sequence, int depth)
        {
            foreach (var operation in sequence)
                Run(operation, depth);
        }
    }

    private sealed class CrossCheckResult
    {
        public long Schedules { get; set; }

        public long Matched { get; set; }

        public long OpenRowFoundClosed { get; set; }

        public long OpenRowFoundHalfOpen { get; set; }

        public List<string> Mismatches { get; } = [];

        public string Report => string.Join(Environment.NewLine, Mismatches);

        public void Add(CrossCheckResult other)
        {
            Schedules += other.Schedules;
            Matched += other.Matched;
            OpenRowFoundClosed += other.OpenRowFoundClosed;
            OpenRowFoundHalfOpen += other.OpenRowFoundHalfOpen;
            foreach (var mismatch in other.Mismatches.Take(MaxMismatchesReported - Mismatches.Count))
                Mismatches.Add(mismatch);
        }
    }
}
