using System.Diagnostics;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Agi.Tests.TestSupport;
using Verbara.Sdk.Tests.Shared.Logging;
using Verbara.Sdk.Tests.Shared.Metrics;
using Verbara.Sdk.Tests.Shared.Sockets;
using Verbara.Sdk.Tests.Shared.Timing;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// A host metric listener that throws on the accepted count ends that connection, closed and reported once, and no other.
/// One that throws on what a script did costs that measurement: the connection still reads, in the log and in its span, as
/// what the script did. Out of memory is not such a failure: the connection is closed, and it gets past these guards.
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

    [Fact]
    public async Task HandleConnectionAsync_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnTheAcceptedCount()
    {
        // Arrange — nothing observes the handler's task, so what leaves it is seen as an unobserved exception
        using var unobserved = new UnobservedServerFaults(nameof(FastAgiServer));
        using var listener = ThrowingMeterListener.OnMeasurement(
            AgiCounters.MeterName, AgiCounters.ConnectionsAccepted, failure: ThrowingMeterListener.OutOfMemory);
        var logger = new FailingHostLog(HostLoggerFailure.None);
        await using var server = new FastAgiServer(0, new RecordingScript(), logger.For<FastAgiServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Act
        using var peer = await AgiScriptPeer.ConnectAsync(server.BoundPort, TestContext.Current.CancellationToken);
        var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);
        CollectUntilOneIsSeen(unobserved);

        // Assert
        using (new AssertionScope())
        {
            closed.Should().BeTrue("the handler owns the socket, whatever ends it");
            listener.Hits.Should().Be(1);
            logger.LinesOf("ConnectionError").Should().BeEmpty("it is not reported as this connection's error");
            unobserved.Faults.Should().ContainSingle().Which.Should().StartWith(nameof(OutOfMemoryException));
        }
    }

    [Theory]
    [InlineData(ScriptEnding.Completes, AgiCounters.ScriptsExecuted, "Completed")]
    [InlineData(ScriptEnding.IsNotMapped, AgiCounters.ScriptsNotFound, "NotFound")]
    [InlineData(ScriptEnding.HangsUp, AgiCounters.Hangups, "Hangup")]
    [InlineData(ScriptEnding.Fails, AgiCounters.ScriptsFailed, "Failed")]
    [InlineData(ScriptEnding.Completes, AgiCounters.ScriptDuration, "Completed")]
    [InlineData(ScriptEnding.Fails, AgiCounters.ScriptDuration, "Failed")]
    public async Task HandleConnectionAsync_ShouldReportWhatTheScriptDid_WhenAMeterListenerThrowsOnAMeasurementOfIt(
        ScriptEnding ending, string instrument, string result)
    {
        // Arrange — the counters listen before the listener that throws, so they are told of every measurement
        using var counters = new AgiCounters();
        using var span = new ScriptSpan();
        using var listener = ThrowingMeterListener.OnMeasurement(AgiCounters.MeterName, instrument);
        var logger = new FailingHostLog(HostLoggerFailure.None);
        await using var server = new FastAgiServer(0, new EndingScript(ending), logger.For<FastAgiServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Act
        using var peer = await AgiScriptPeer.ConnectAsync(server.BoundPort, TestContext.Current.CancellationToken);
        var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);
        var spanEnded = await BoundedWait.EndsWithinAsync(span.Stopped, SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            closed.Should().BeTrue("the connection is closed when its script ends");
            listener.Hits.Should().Be(1);
            spanEnded.Should().BeTrue("the script's span ends with the connection");
            span.Result.Should().Be(result, "the span says what the script did");
            logger.LinesOf("ConnectionError").Select(static line => line.Exception?.GetType())
                .Should().Equal(ending == ScriptEnding.Fails ? [typeof(InvalidOperationException)] : [], "only the script's own failure is reported");
            logger.LinesOf("NoScriptMapped").Should().HaveCount(ending == ScriptEnding.IsNotMapped ? 1 : 0);
            counters.Failed.Should().Be(ending == ScriptEnding.Fails ? 1 : 0, "only a script that failed is counted as failed");
            counters.Records(AgiCounters.ScriptDuration).Should().Be(1, "the duration is recorded whatever happened to the count");
        }
    }

    [Theory]
    [InlineData(ScriptEnding.Completes, AgiCounters.ScriptsExecuted)]
    [InlineData(ScriptEnding.IsNotMapped, AgiCounters.ScriptsNotFound)]
    public async Task HandleConnectionAsync_ShouldReportOutOfMemory_WhenAMeterListenerThrowsItWhileTheScriptIsServed(
        ScriptEnding ending, string instrument)
    {
        // Arrange — these two counts are taken where every failure is the connection's error, out of memory included
        using var listener = ThrowingMeterListener.OnMeasurement(
            AgiCounters.MeterName, instrument, failure: ThrowingMeterListener.OutOfMemory);
        var logger = new FailingHostLog(HostLoggerFailure.None);
        await using var server = new FastAgiServer(0, new EndingScript(ending), logger.For<FastAgiServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Act
        using var peer = await AgiScriptPeer.ConnectAsync(server.BoundPort, TestContext.Current.CancellationToken);
        var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            closed.Should().BeTrue("the handler owns the socket, whatever ends it");
            listener.Hits.Should().Be(1);
            logger.LinesOf("ConnectionError").Should().ContainSingle("the count's guard lets it through")
                .Which.Exception.Should().BeOfType<OutOfMemoryException>();
        }
    }

    [Theory]
    [InlineData(ScriptEnding.HangsUp, AgiCounters.Hangups)]
    [InlineData(ScriptEnding.Fails, AgiCounters.ScriptsFailed)]
    [InlineData(ScriptEnding.Completes, AgiCounters.ScriptDuration)]
    public async Task HandleConnectionAsync_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnceTheScriptHasEnded(
        ScriptEnding ending, string instrument)
    {
        // Arrange — nothing observes the handler's task, so what leaves it is seen as an unobserved exception
        using var unobserved = new UnobservedServerFaults(nameof(FastAgiServer));
        using var listener = ThrowingMeterListener.OnMeasurement(
            AgiCounters.MeterName, instrument, failure: ThrowingMeterListener.OutOfMemory);
        var logger = new FailingHostLog(HostLoggerFailure.None);
        await using var server = new FastAgiServer(0, new EndingScript(ending), logger.For<FastAgiServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Act
        using var peer = await AgiScriptPeer.ConnectAsync(server.BoundPort, TestContext.Current.CancellationToken);
        var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);
        CollectUntilOneIsSeen(unobserved);

        // Assert
        using (new AssertionScope())
        {
            closed.Should().BeTrue("the handler owns the socket, whatever ends it");
            listener.Hits.Should().Be(1);
            unobserved.Faults.Should().ContainSingle().Which.Should().StartWith(nameof(OutOfMemoryException));
        }
    }

    /// <summary>
    /// Collects until a fault nothing observed is seen, or the bound runs out. Called whatever the verdict, so no later test
    /// finds this test's fault among its own.
    /// </summary>
    private static void CollectUntilOneIsSeen(UnobservedServerFaults unobserved)
    {
        var started = Stopwatch.GetTimestamp();
        do
            UnobservedServerFaults.CollectDiscardedTasks();
        while (unobserved.Faults.Count == 0 && Stopwatch.GetElapsedTime(started) < SignalTimeout);
    }

    /// <summary>What becomes of a request.</summary>
    public enum ScriptEnding
    {
        /// <summary>Its script returns.</summary>
        Completes,

        /// <summary>No script is mapped to it.</summary>
        IsNotMapped,

        /// <summary>Its script ends on the channel's hangup.</summary>
        HangsUp,

        /// <summary>Its script throws an <see cref="InvalidOperationException"/>.</summary>
        Fails,
    }

    /// <summary>Maps every request to a script that ends as the test says, or to none.</summary>
    private sealed class EndingScript(ScriptEnding ending) : IAgiScript, IMappingStrategy
    {
        public IAgiScript? Resolve(IAgiRequest request) => ending == ScriptEnding.IsNotMapped ? null : this;

        public ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default) =>
            ending switch
            {
                ScriptEnding.HangsUp => throw new AgiHangupException(),
                ScriptEnding.Fails => throw new InvalidOperationException("The script's own failure."),
                _ => ValueTask.CompletedTask,
            };
    }

    /// <summary>The end of the one script span the running test causes, and the result the span carries.</summary>
    private sealed class ScriptSpan : IDisposable
    {
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ActivityListener _listener;

        public ScriptSpan()
        {
            var owner = TestContext.Current.Test?.UniqueID;
            _listener = new ActivityListener
            {
                ShouldListenTo = static source => string.Equals(source.Name, "Verbara.Sdk.Agi", StringComparison.Ordinal),
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (!string.Equals(TestContext.Current.Test?.UniqueID, owner, StringComparison.Ordinal))
                        return;

                    Result = activity.GetTagItem("agi.result") as string;
                    _stopped.TrySetResult();
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        /// <summary>Completes when the span ends. The caller bounds the wait.</summary>
        public Task Stopped => _stopped.Task;

        /// <summary>The span's result, once it has ended.</summary>
        public string? Result { get; private set; }

        public void Dispose() => _listener.Dispose();
    }
}
