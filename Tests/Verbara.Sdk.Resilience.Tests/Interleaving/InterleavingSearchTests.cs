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
    private const long ClosedThresholdOne = 326_281;
    private const long ClosedThresholdTwo = 76_820;
    private const long TrippedThresholdOne = 1_351_999;
    private const long TrippedThresholdTwo = 1_216_576;
    private const long HalfOpenThresholdOne = 851_556;
    private const long HalfOpenThresholdTwo = 717_513;
    private const long ThreeThreads = 4_857_799;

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
        var result = InterleavingChecker.Search(Snapshot, InterleavingChecker.ThreeThreadScenarios(), threshold: 1);
        output.WriteLine(result.ToString());

        result.Violations.Should().BeEmpty(result.ToString());
        result.Runs.Should().Be(192);
        result.States.Should().Be(ThreeThreads, "the port reaches exactly the reference implementation's states");
    }

    [Fact]
    public void PortTarget_ShouldEqualThePublishedSeries_WhenThePerStartStateCountsAreSummed()
    {
        (ClosedThresholdOne + TrippedThresholdOne + HalfOpenThresholdOne).Should().Be(2_529_836);
        (ClosedThresholdTwo + TrippedThresholdTwo + HalfOpenThresholdTwo).Should().Be(2_010_909);
        InterleavingChecker.TwoThreadScenarios().Should().HaveCount(489);
        InterleavingChecker.ThreeThreadScenarios().Should().HaveCount(192);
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
