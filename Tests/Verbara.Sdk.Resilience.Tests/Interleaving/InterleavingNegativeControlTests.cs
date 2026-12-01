using FluentAssertions;
using Xunit;

namespace Verbara.Sdk.Resilience.Tests.Interleaving;

/// <summary>
/// The checker's negative controls: each model puts one known defect back and the search must report the invariant
/// that defect breaks, in the reference implementation's run counts. A control that turns green without its finding means an
/// invariant stopped seeing what it stands for. The two-probes controls also run with every admission counted as a
/// probe, so the closed-circuit counting rule is shown to hide no admission on an open or half-open circuit. As in the
/// reference implementation, the snapshot model's defects are put back on the strict confirm (every lost confirm rejects).
/// </summary>
public sealed class InterleavingNegativeControlTests(ITestOutputHelper output)
{
    [Fact]
    public void Search_ShouldReportADeadCircuit_WhenTheTripSwapsThePhaseBeforeItReadsTheClock()
    {
        var result = Search(new TodayModel(TodayDefect.ClockAfterSwap), InterleavingChecker.TwoThreadScenarios(), 1);

        result.RunsPerInvariant.Should().Contain(Invariant.Dead, 243, result.ToString());
    }

    [Fact]
    public void Search_ShouldReportADeadCircuit_WhenTheTripWritesTheOpeningTimeBeforeItsSwap()
    {
        var result = Search(new TodayModel(TodayDefect.TimeFirst), InterleavingChecker.TwoThreadScenarios(), 1);

        result.RunsPerInvariant.Should().Contain(Invariant.Dead, 160, result.ToString());
    }

    [Fact]
    public void Search_ShouldReportAnUncountedReopening_WhenAFailureThatReadNoProbeTimeStillRaisesTheOpeningTime()
    {
        var result = Search(new TodayModel(TodayDefect.NoProbeTimeGuard), InterleavingChecker.TwoThreadScenarios(), 1);

        result.RunsPerInvariant.Should().Contain(Invariant.UncountedReopening, 137, result.ToString());
    }

    [Fact]
    public void Search_ShouldReportAStuckCircuit_WhenAProbeSlotNeverExpires()
    {
        var result = Search(new TodayModel(TodayDefect.NoSlotExpiry), InterleavingChecker.TwoThreadScenarios(), 1);

        result.RunsPerInvariant.Should().Contain(Invariant.Stuck, 194, result.ToString());
    }

    [Theory]
    [InlineData(1, 321, 1_235_184)]
    [InlineData(2, 260, 848_219)]
    public void Search_ShouldReportAnAdmissionOnAReadingOlderThanItsSlot_WhenTheClaimHasNoConfirm(int threshold, int runs, long states)
    {
        var result = Search(
            new SnapshotModel(ConfirmRule.Strict, SnapshotDefect.NoConfirm), InterleavingChecker.TwoThreadScenarios(), threshold);

        result.RunsPerInvariant.Should().Equal(Only(Invariant.AdmittedOnAReadingOlderThanItsSlot, runs), result.ToString());
        result.States.Should().Be(states);
    }

    [Theory]
    [InlineData(1, 2_686_806)]
    [InlineData(2, 2_096_104)]
    public void Search_ShouldReportAReopeningFromAnElapsedWindow_WhenTheHalfOpenFailureSwapComparesThePhaseOnly(int threshold, long states)
    {
        var result = Search(
            new SnapshotModel(ConfirmRule.Strict, SnapshotDefect.PhaseOnlyFailureSwap), InterleavingChecker.TwoThreadScenarios(), threshold);

        result.RunsPerInvariant.Should().Equal(Only(Invariant.ReopenedWithAnElapsedWindow, 17), result.ToString());
        result.States.Should().Be(states);
    }

    [Theory]
    [InlineData(1, 158, 2_034_656)]
    [InlineData(2, 110, 1_511_019)]
    public void Search_ShouldReportHalfOpenWithoutAProbeTimeAndAStuckCircuit_WhenTheClaimWritesThePhaseThenTheProbeTime(
        int threshold, int runs, long states)
    {
        var result = Search(
            new SnapshotModel(ConfirmRule.Strict, SnapshotDefect.TwoStepClaim), InterleavingChecker.TwoThreadScenarios(), threshold);

        result.RunsPerInvariant.Should().Equal(
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [Invariant.HalfOpenWithoutProbeTime] = runs,
                [Invariant.Stuck] = runs,
            },
            result.ToString());
        result.States.Should().Be(states);
    }

    [Theory]
    [InlineData(1, 54, 2_844_178, 2_856_746)]
    [InlineData(2, 45, 2_240_970, 2_249_434)]
    public void Search_ShouldReportTwoProbesInOneWindowEitherWayItCounts_WhenALostConfirmAdmitsTheCallOnAReopenedCircuit(
        int threshold, int runs, long statesUnderTheRule, long statesWithEveryAdmission)
    {
        var model = new SnapshotModel(ConfirmRule.Lenient);

        foreach (var (counting, states) in new[]
                 {
                     (ProbeCounting.NonClosedOnly, statesUnderTheRule),
                     (ProbeCounting.EveryAdmission, statesWithEveryAdmission),
                 })
        {
            var result = Search(model, InterleavingChecker.TwoThreadScenarios(), threshold, counting);

            result.RunsPerInvariant.Should().Equal(Only(Invariant.TwoProbesInOneWindowViaClearedConfirm, runs), result.ToString());
            result.States.Should().Be(states);
        }
    }

    [Fact]
    public void Search_ShouldReportTwoProbesInOneWindowAtThreeThreads_WhenALostConfirmAdmitsTheCallOnAReopenedCircuit()
    {
        var model = new SnapshotModel(ConfirmRule.Lenient);

        // The rule stops counting only admissions returned on a closed circuit: 7 of the 21 runs rest on one.
        var underTheRule = Search(model, InterleavingChecker.ThreeThreadScenarios(), 1);
        var everyAdmission = Search(model, InterleavingChecker.ThreeThreadScenarios(), 1, ProbeCounting.EveryAdmission);

        underTheRule.RunsPerInvariant.Should().Equal(Only(Invariant.TwoProbesInOneWindowViaClearedConfirm, 14), underTheRule.ToString());
        everyAdmission.RunsPerInvariant.Should().Equal(Only(Invariant.TwoProbesInOneWindowViaClearedConfirm, 21), everyAdmission.ToString());
        underTheRule.States.Should().Be(6_143_823);
        everyAdmission.States.Should().Be(6_180_288);
    }

    [Theory]
    [InlineData(1, 94, 4_279_998)]
    [InlineData(2, 82, 3_583_750)]
    public void Search_ShouldReportTwoProbesInOneWindowEitherWayItCounts_WhenTheClaimSwapsWithoutComparing(
        int threshold, int runs, long states)
    {
        var model = new SnapshotModel(ConfirmRule.Strict, SnapshotDefect.BlindClaim);

        foreach (var counting in new[] { ProbeCounting.NonClosedOnly, ProbeCounting.EveryAdmission })
        {
            var result = Search(model, InterleavingChecker.TwoThreadScenarios(), threshold, counting);

            result.RunsPerInvariant.Should().Equal(Only(Invariant.TwoProbesInOneWindow, runs), result.ToString());
            result.States.Should().Be(states, "the strict confirm never admits on a closed circuit, so both countings reach the same states");
        }
    }

    [Fact]
    public void Search_ShouldReportTwoProbesInOneWindowAtThreeThreadsEitherWayItCounts_WhenTheClaimSwapsWithoutComparing()
    {
        var model = new SnapshotModel(ConfirmRule.Strict, SnapshotDefect.BlindClaim);

        foreach (var counting in new[] { ProbeCounting.NonClosedOnly, ProbeCounting.EveryAdmission })
        {
            var result = Search(model, InterleavingChecker.ThreeThreadScenarios(), 1, counting);

            result.RunsPerInvariant.Should().Equal(Only(Invariant.TwoProbesInOneWindow, 55), result.ToString());
            result.States.Should().Be(13_199_212);
        }
    }

    [Fact]
    public void Search_ShouldFindNoViolation_WhenEveryLostConfirmRejects()
    {
        var model = new SnapshotModel(ConfirmRule.Strict);

        var thresholdOne = Search(model, InterleavingChecker.TwoThreadScenarios(), 1);
        var thresholdTwo = Search(model, InterleavingChecker.TwoThreadScenarios(), 2);
        var threeThreads = Search(model, InterleavingChecker.ThreeThreadScenarios(), 1);

        thresholdOne.Violations.Should().BeEmpty(thresholdOne.ToString());
        thresholdTwo.Violations.Should().BeEmpty(thresholdTwo.ToString());
        threeThreads.Violations.Should().BeEmpty(threeThreads.ToString());
        thresholdOne.States.Should().Be(2_798_646);
        thresholdTwo.States.Should().Be(2_200_594);
        threeThreads.States.Should().Be(6_019_087);
    }

    [Fact]
    public void Confirm_ShouldAdmitTheCallUnderTheClosedOnlyRuleButNotUnderTheStrictRule_WhenItLosesToASuccessThatClosedTheCircuit()
    {
        // Thread 0 claims the slot (read, clock, swap); thread 1 closes the circuit; thread 0 confirms and loses.
        var scenario = new Scenario(StartState.Tripped, ["A", "S"], Ticks: 0, Throws: 0);
        int[] schedule = [0, 0, 0, 1, 1, 1, 0, 0];

        LastConfirm(new SnapshotModel(ConfirmRule.ClosedOnly), scenario, schedule).Should().Be("0:A@4=adm/2/cleared");
        LastConfirm(new SnapshotModel(ConfirmRule.Strict), scenario, schedule).Should().Be("0:A@4=rej");
        LastConfirm(new SnapshotModel(ConfirmRule.Lenient), scenario, schedule).Should().Be("0:A@4=adm/2/cleared");
    }

    [Fact]
    public void Confirm_ShouldRejectTheCallUnderTheClosedOnlyRule_WhenItLosesToAFailureThatReopenedTheCircuit()
    {
        // Thread 0 claims the slot; thread 1's failure re-opens the half-open circuit; thread 0 confirms and loses.
        var scenario = new Scenario(StartState.Tripped, ["A", "F"], Ticks: 0, Throws: 0);
        int[] schedule = [0, 0, 0, 1, 1, 1, 1, 0, 0];

        LastConfirm(new SnapshotModel(ConfirmRule.ClosedOnly), scenario, schedule).Should().Be("0:A@4=rej");
        LastConfirm(new SnapshotModel(ConfirmRule.Strict), scenario, schedule).Should().Be("0:A@4=rej");
        LastConfirm(new SnapshotModel(ConfirmRule.Lenient), scenario, schedule).Should().Be("0:A@4=adm/2/cleared");
    }

    [Fact]
    public void Confirm_ShouldRejectTheCallUnderEveryRule_WhenItLosesToAHandOver()
    {
        // Thread 0 takes the expired slot of a half-open circuit; a window later thread 1 takes it over; thread 0 confirms.
        var scenario = new Scenario(StartState.HalfOpen, ["A", "A"], Ticks: 0, Throws: 0);
        int[] schedule = [0, -1, -1, 0, 0, 1, -1, -1, 1, 1, 0, 0];

        foreach (var rule in new[] { ConfirmRule.ClosedOnly, ConfirmRule.Strict, ConfirmRule.Lenient })
            LastConfirm(new SnapshotModel(rule), scenario, schedule).Should().Be("0:A@4=rej", rule.ToString());
    }

    private static Dictionary<string, int> Only(string invariant, int runs) =>
        new(StringComparer.Ordinal) { [invariant] = runs };

    private static string LastConfirm(SnapshotModel model, Scenario scenario, int[] schedule) =>
        InterleavingChecker.Replay(model, scenario, threshold: 1, schedule)[^1];

    private SearchResult Search(
        IBreakerModel model, IReadOnlyList<Scenario> scenarios, int threshold, ProbeCounting counting = ProbeCounting.NonClosedOnly)
    {
        var result = InterleavingChecker.Search(model, scenarios, threshold, counting);
        output.WriteLine(result.ToString());
        return result;
    }
}
