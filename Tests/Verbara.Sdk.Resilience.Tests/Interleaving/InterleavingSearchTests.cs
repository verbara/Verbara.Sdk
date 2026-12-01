using FluentAssertions;
using Xunit;

namespace Verbara.Sdk.Resilience.Tests.Interleaving;

/// <summary>
/// The exhaustive interleaving check of the breaker's one-snapshot design within the bounds of
/// <see cref="InterleavingChecker.Bounds"/>: no invariant breaks from any start state, at two threads (thresholds 1 and 2)
/// or three, and the search reaches exactly the reference implementation's states, so the port explores the same space. The
/// model of the branch base's four-word code reports exactly its four known classes, so the check can see them.
/// </summary>
public sealed class InterleavingSearchTests(ITestOutputHelper output)
{
    // The reference implementation's state counts, per start state (their sums are asserted in PortTarget_*).
    private const long ClosedThresholdOne = 362_381;
    private const long ClosedThresholdTwo = 80_440;
    private const long TrippedThresholdOne = 1_461_656;
    private const long TrippedThresholdTwo = 1_306_679;
    private const long HalfOpenThresholdOne = 974_609;
    private const long HalfOpenThresholdTwo = 813_475;
    private const long ClosedThreeThreads = 461_501;
    private const long TrippedThreeThreads = 3_233_373;
    private const long HalfOpenThreeThreads = 2_324_213;

    private static readonly SnapshotModel Snapshot = new();

    [Fact]
    public void Search_ShouldFindNoViolation_WhenTwoThreadsStartFromAClosedCircuit() =>
        AssertTwoThreadsHoldEveryInvariant(StartState.Closed, ClosedThresholdOne, ClosedThresholdTwo);

    [Fact]
    public void Search_ShouldFindNoViolation_WhenTwoThreadsStartFromATrippedCircuit() =>
        AssertTwoThreadsHoldEveryInvariant(StartState.Tripped, TrippedThresholdOne, TrippedThresholdTwo);

    [Fact]
    public void Search_ShouldFindNoViolation_WhenTwoThreadsStartFromAHalfOpenCircuit() =>
        AssertTwoThreadsHoldEveryInvariant(StartState.HalfOpen, HalfOpenThresholdOne, HalfOpenThresholdTwo);

    [Fact]
    public void Search_ShouldFindNoViolation_WhenThreeThreadsStartFromEveryState()
    {
        long states = 0;
        foreach (var (start, expected) in new[]
                 {
                     (StartState.Closed, ClosedThreeThreads),
                     (StartState.Tripped, TrippedThreeThreads),
                     (StartState.HalfOpen, HalfOpenThreeThreads),
                 })
        {
            var result = InterleavingChecker.Search(Snapshot, InterleavingChecker.ThreeThreadScenarios(start), threshold: 1);
            output.WriteLine(result.ToString());

            result.Violations.Should().BeEmpty(result.ToString());
            result.Runs.Should().Be(64);
            result.States.Should().Be(expected, "the port reaches exactly the reference implementation's states");
            states += result.States;
        }

        states.Should().Be(6_019_087);
    }

    [Fact]
    public void PortTarget_ShouldEqualThePublishedSeries_WhenThePerStartStateCountsAreSummed()
    {
        (ClosedThresholdOne + TrippedThresholdOne + HalfOpenThresholdOne).Should().Be(2_798_646);
        (ClosedThresholdTwo + TrippedThresholdTwo + HalfOpenThresholdTwo).Should().Be(2_200_594);
        (ClosedThreeThreads + TrippedThreeThreads + HalfOpenThreeThreads).Should().Be(6_019_087);
        InterleavingChecker.TwoThreadScenarios().Should().HaveCount(489);
        InterleavingChecker.ThreeThreadScenarios().Should().HaveCount(192);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void RecordFailure_ShouldReopenTheCircuitAtItsNewReading_WhenAnotherCallTakesTheProbeDuringItsClockRead(int threshold)
    {
        // Thread 0's failure counts, reads open and reads the clock; thread 1 takes the probe and confirms; thread 0
        // re-reads, finds half-open, reads the clock again and re-opens the circuit.
        var scenario = new Scenario(StartState.Tripped, ["F", "A"], Ticks: 0, Throws: 0);
        int[] schedule = [0, 0, 0, 1, 1, 1, 1, 1, 0, 0, 0, 0];

        var labels = InterleavingChecker.Replay(Snapshot, scenario, threshold, out var final, schedule);

        labels.Should().Contain("1:A@4=adm/2").And.HaveElementAt(labels.Count - 1, "0:F@3=trip");
        Snapshot.View(final).Should().Be((Phase.Open, (sbyte)2, Value.None));
        final[Slot.Failures].Should().Be(2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void RecordFailure_ShouldTripTheCircuitWithTheCountAtZero_WhenASuccessClosesItDuringTheFailuresClockRead(int threshold)
    {
        // The model of the #512 case: thread 0's failure reads open and the clock; thread 1's success resets the count and
        // closes; thread 0 re-reads, finds closed and trips it at a new reading, with the count the success reset.
        var scenario = new Scenario(StartState.Tripped, ["F", "S"], Ticks: 0, Throws: 0);
        int[] schedule = [0, 0, 0, 1, 1, 1, 0, 0, 0, 0];

        var labels = InterleavingChecker.Replay(Snapshot, scenario, threshold, out var final, schedule);

        labels.Should().Contain("1:S@2=close").And.HaveElementAt(labels.Count - 1, "0:F@5=trip");
        Snapshot.View(final).Should().Be((Phase.Open, (sbyte)2, Value.None));
        final[Slot.Failures].Should().Be(0);
    }

    [Fact]
    public void RecordFailure_ShouldMoveNothing_WhenTheOpenCircuitIsUnchangedAfterItsClockRead()
    {
        var scenario = new Scenario(StartState.Tripped, ["F"], Ticks: 0, Throws: 0);

        var labels = InterleavingChecker.Replay(Snapshot, scenario, 1, out var final, 0, 0, 0, 0);

        labels[^1].Should().Be("0:F@7=noop");
        Snapshot.View(final).Should().Be((Phase.Open, (sbyte)0, Value.None));
    }

    [Fact]
    public void Search_ShouldReportExactlyTheFourKnownClasses_WhenTheBaseCodeRunsTwoThreadsAtThresholdOne()
    {
        var result = InterleavingChecker.Search(new TodayModel(), InterleavingChecker.TwoThreadScenarios(), threshold: 1);
        output.WriteLine(result.ToString());

        result.Runs.Should().Be(489);
        result.RunsPerInvariant.Should().BeEquivalentTo(
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [Invariant.ReopenedWithAnElapsedWindow] = 3,
                [Invariant.TwoProbesInOneWindow] = 6,
                [Invariant.TwoProbesInOneWindowViaClearedConfirm] = 84,
                [Invariant.UncountedReopening] = 1,
            },
            result.ToString());
    }

    private void AssertTwoThreadsHoldEveryInvariant(StartState start, long statesAtThresholdOne, long statesAtThresholdTwo)
    {
        var scenarios = InterleavingChecker.TwoThreadScenarios(start);
        foreach (var (threshold, expected) in new[] { (1, statesAtThresholdOne), (2, statesAtThresholdTwo) })
        {
            var result = InterleavingChecker.Search(Snapshot, scenarios, threshold);
            output.WriteLine(result.ToString());

            result.Violations.Should().BeEmpty(result.ToString());
            result.Runs.Should().Be(163);
            result.States.Should().Be(expected, "the port reaches exactly the reference implementation's states");
        }
    }
}
