using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Sessions.Tests;

/// <summary>
/// Which of its caller's dials a call that holds the caller-cause proof reads as open: exactly the destinations whose
/// begin was reported and whose end was not since, whatever the order the reports come in and however often one repeats.
/// </summary>
public sealed class CallSessionCallerDialsTests
{
    private const int Destinations = 3;
    private const int Reports = 7;

    [Fact]
    public async Task CallerDialsEndedUnanswered_ShouldBeTrue_WhenAnOpenDialIsReportedAgainAfterTheFirstEndedAndThenEnds()
    {
        await using var server = NewServer();
        var call = ProvenCall(server);

        call.RecordCallerDialBegan("A");
        call.RecordCallerDialBegan("B");
        call.RecordCallerDialEnded("A", answered: false);
        call.RecordCallerDialBegan("B");
        var openWhileBRings = !call.CallerDialsEndedUnanswered;
        call.RecordCallerDialEnded("B", answered: false);

        new { openWhileBRings, open = !call.CallerDialsEndedUnanswered }.Should().Be(
            new { openWhileBRings = true, open = false }, "a dial reported twice is one dial, and its end closes it");
    }

    /// <summary>
    /// Every sequence of <see cref="Reports"/> begins and ends over <see cref="Destinations"/> destinations, compared
    /// after each report with a plain set of what is open.
    /// </summary>
    [Fact]
    public async Task CallerDialsEndedUnanswered_ShouldAgreeWithAPlainSet_WhenBeginsAndEndsComeInAnyOrder()
    {
        await using var server = NewServer();
        const int kinds = Destinations * 2;
        var sequences = 1;
        for (var i = 0; i < Reports; i++)
            sequences *= kinds;
        var diverged = new List<string>();

        for (var sequence = 0; sequence < sequences && diverged.Count == 0; sequence++)
        {
            var call = ProvenCall(server);
            var open = new HashSet<string>(StringComparer.Ordinal);
            var rest = sequence;
            for (var report = 0; report < Reports; report++, rest /= kinds)
            {
                var destination = Names[rest % kinds / 2];
                if (rest % 2 == 0)
                {
                    call.RecordCallerDialBegan(destination);
                    open.Add(destination);
                }
                else
                {
                    call.RecordCallerDialEnded(destination, answered: false);
                    open.Remove(destination);
                }

                if (call.CallerDialsEndedUnanswered != (open.Count == 0))
                {
                    diverged.Add(Describe(sequence, report + 1));
                    break;
                }
            }
        }

        diverged.Should().BeEmpty("a call's open dials are the ones begun and not ended since");

        static string Describe(int sequence, int reports)
        {
            var steps = new List<string>();
            for (var report = 0; report < reports; report++, sequence /= kinds)
                steps.Add((sequence % 2 == 0 ? "begin " : "end ") + Names[sequence % kinds / 2]);
            return string.Create(CultureInfo.InvariantCulture, $"{string.Join(", ", steps)}");
        }
    }

    private static readonly string[] Names = ["A", "B", "C"];

    private static VerbaraServer NewServer() =>
        new(Substitute.For<IAmiConnection>(), NullLogger<VerbaraServer>.Instance);

    // Only a call that holds a proof keeps its caller's dials.
    private static CallSession ProvenCall(VerbaraServer server) => new("s", "L", "srv", CallDirection.Inbound)
    {
        CallerCauseProof = new CallerCauseProof(1, server, Guid.Empty, 0, default, 0, 0, 0),
    };
}
