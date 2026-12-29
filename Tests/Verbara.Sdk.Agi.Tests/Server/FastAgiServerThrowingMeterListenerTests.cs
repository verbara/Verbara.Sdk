using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Agi.Tests.TestSupport;
using Verbara.Sdk.Tests.Shared.Logging;
using Verbara.Sdk.Tests.Shared.Metrics;
using Verbara.Sdk.Tests.Shared.Timing;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// A host metric listener that throws on the accepted count ends that connection, closed and reported once, and no other.
/// </summary>
[Collection(AgiMetricsGroup.Name)]
public sealed class FastAgiServerThrowingMeterListenerTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleConnectionAsync_ShouldCloseTheConnectionAndReportItOnce_WhenAMeterListenerThrowsOnTheAcceptedCount(
        bool loggerThrowsToo)
    {
        // Arrange — the listener throws on the first connection only, so the second shows the server still serves. The
        // connection timeout is the default five minutes: a close within the bound is not the timeout's.
        using var counters = new AgiCounters();
        using var listener = ThrowingMeterListener.OnMeasurement(AgiCounters.MeterName, AgiCounters.ConnectionsAccepted, times: 1);
        var logger = new FailingHostLog(
            loggerThrowsToo ? HostLoggerFailure.EveryLineAfterTheFirst : HostLoggerFailure.None);
        var script = new RecordingScript();
        var server = new FastAgiServer(0, script, logger.For<FastAgiServer>());
        try
        {
            await server.StartAsync(TestContext.Current.CancellationToken);

            // Act
            using var first = await AgiScriptPeer.ConnectAsync(server.BoundPort, TestContext.Current.CancellationToken);
            var firstClosed = await BoundedWait.EndsWithinAsync(first.Closed, SignalTimeout);
            var runsAfterTheFirst = script.Runs;
            using var second = await AgiScriptPeer.ConnectAsync(server.BoundPort, TestContext.Current.CancellationToken);
            var secondRan = await BoundedWait.EndsWithinAsync(script.Ran, SignalTimeout);
            var secondClosed = await BoundedWait.EndsWithinAsync(second.Closed, SignalTimeout);

            // Assert
            using (new AssertionScope())
            {
                firstClosed.Should().BeTrue("the far end sees its connection closed");
                runsAfterTheFirst.Should().Be(0, "a connection that failed before its request was read runs no script");
                logger.LinesOf("ConnectionError").Should().ContainSingle()
                    .Which.Exception.Should().BeOfType<ArithmeticException>();
                logger.ThrewOn("ConnectionError").Should().Be(loggerThrowsToo);
                counters.Failed.Should().Be(0, "no script ran, so none failed");
                secondRan.Should().BeTrue("the next connection is served");
                secondClosed.Should().BeTrue();
                listener.Hits.Should().Be(2, "both connections were counted");
            }
        }
        finally
        {
            // The disposal has its own test, and must not hide this one's verdict.
            await Record.ExceptionAsync(() => server.DisposeAsync().AsTask().WaitAsync(SignalTimeout, CancellationToken.None));
        }
    }
}
