using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Verbara.Sdk.Agi.Diagnostics;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Agi.Tests.TestSupport;
using Verbara.Sdk.Tests.Shared.Sockets;
using Verbara.Sdk.Tests.Shared.Timing;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// The window between the accept that returns a connection and the handler that owns it, in
/// <see cref="FastAgiServer"/>: a failure that belongs to one accepted connection is that connection's
/// failure, not the accept loop's, and it is not a failed script.
/// </summary>
/// <remarks>
/// <para>
/// Each failing connection reaches the loop through <c>AcceptOverride</c>, built to fail at one step:
/// configuring its socket (a UDP-backed client, a disposed socket) or obtaining its stream (a client
/// that was never connected). No natural trigger for either was found on Linux; every one of these is
/// a socket built to fail.
/// </para>
/// <para>
/// The class asserts on <c>agi.connections.accepted</c> and <c>agi.scripts.failed</c>, which are
/// process-wide, so it runs in <see cref="AgiMetricsGroup"/>. Nothing here waits on a clock: each wait
/// ends on the signal it asserts, and <see cref="SignalTimeout"/> only bounds it.
/// </para>
/// </remarks>
[Collection(AgiMetricsGroup.Name)]
public sealed class FastAgiConnectionWindowTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The minimal AGI request header block, which is what makes a connection a script run.</summary>
    private const string AgiRequestHeaders =
        "agi_network: yes\nagi_network_script: probe\nagi_channel: SIP/test\nagi_uniqueid: 1.1\n\n";

    // ------------------------------------- a connection whose configuration fails after the accept

    [Fact]
    public async Task AcceptLoopAsync_ShouldCloseTheAcceptedSocket_WhenConfiguringItThrows()
    {
        // Arrange — the accept seam hands over a client whose socket is a UDP socket, so setting
        // TCP_NODELAY on it throws a SocketException (setsockopt answers ENOPROTOOPT) while the socket
        // is still open. The clock is fake and never moves. A loop that takes the failure for an
        // accept failure asks it for a backoff timer, and that timer is the signal the test ends on
        // in that case. Otherwise the next accept is.
        //
        // The handler runs on its own work item, so the next accept says nothing about it. Releasing the
        // client is the last thing it does with the connection, after reporting the failure, so the test
        // also waits for that release; a handler that leaks the connection ends that wait on its bound.
        using var counters = new AgiCounters();
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        using var accepted = AcceptedClients.UdpBacked();
        using var client = new ReleaseSignallingClient(accepted.Socket);
        var attempts = 0;
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = CreateServer(Substitute.For<IMappingStrategy>(), logger, time);
        server.AcceptOverride = token =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return ValueTask.FromResult<TcpClient>(client);

            secondAttempt.TrySetResult();
            return AcceptedClients.ParkUntilCancelledAsync(token);
        };
        var backoffRequested = time.TimersCreated.ReadAsync(TestContext.Current.CancellationToken).AsTask();

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act
            await Task.WhenAny(secondAttempt.Task, backoffRequested).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            await ReleasedOrBoundAsync(client);

            // Assert
            using (new AssertionScope())
            {
                accepted.IsSocketClosed.Should().BeTrue(
                    "a connection the loop accepted and could not configure is closed, not leaked; the " +
                    "server logged [{0}]",
                    logger.Describe());
                logger.Entries.Should().ContainSingle(
                    entry => entry.Level == LogLevel.Error
                        && entry.EventName == "ConnectionError"
                        && entry.ExceptionType == nameof(SocketException),
                    "the failure belongs to that one connection, so it is reported once as its error");
                logger.Entries.Should().NotContain(
                    entry => entry.EventName == "AcceptLoopFailed",
                    "no accept failed: the accept returned a connection, and configuring it is serving it");
                counters.Failed.Should().Be(
                    0,
                    "no script ran for that connection, so no script failed; counters = {0}",
                    counters.Describe());
                counters.Accepted.Should().Be(
                    0,
                    "a connection that never got a stream is not counted as accepted; counters = {0}",
                    counters.Describe());
                server.IsRunning.Should().BeTrue("one connection failing is not the server failing");
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AcceptLoopAsync_ShouldAcceptTheNextConnectionWithoutWaiting_WhenConfiguringOneFails()
    {
        // Arrange — the configure fails with a SocketException, the type the loop backs off for when an
        // accept fails. The clock is fake and never moves, so a backoff would park the loop for good,
        // and the timer it asks for is the signal the test ends on in that case. Otherwise the next
        // accept is.
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        using var accepted = AcceptedClients.UdpBacked();
        using var client = new ReleaseSignallingClient(accepted.Socket);
        var attempts = 0;
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = CreateServer(Substitute.For<IMappingStrategy>(), logger, time);
        server.AcceptOverride = token =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return ValueTask.FromResult<TcpClient>(client);

            secondAttempt.TrySetResult();
            return AcceptedClients.ParkUntilCancelledAsync(token);
        };
        var backoffRequested = time.TimersCreated.ReadAsync(TestContext.Current.CancellationToken).AsTask();

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act
            await Task.WhenAny(secondAttempt.Task, backoffRequested).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            var requested = backoffRequested.IsCompleted
                ? (await backoffRequested).DueTime.ToString()
                : "none";

            // Assert — the loop requests a backoff timer before its next accept, never after it, so
            // at the moment of the next accept, no timer means none was requested
            using (new AssertionScope())
            {
                secondAttempt.Task.IsCompleted.Should().BeTrue(
                    "no accept failed, so there is nothing to wait out before the next one; attempts = " +
                    "{0}, backoff timer requested = {1}, the server logged [{2}]",
                    Volatile.Read(ref attempts),
                    requested,
                    logger.Describe());
                backoffRequested.IsCompleted.Should().BeFalse(
                    "one connection's failure costs the next one no wait; backoff timer requested = {0}",
                    requested);
                await ReleasedOrBoundAsync(client);
                logger.Entries.Should().NotContain(
                    entry => entry.EventName == "AcceptLoopFailed",
                    "no accept failed");
                server.IsRunning.Should().BeTrue();
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AcceptLoopAsync_ShouldKeepAccepting_WhenConfiguringAnAcceptedClientThrowsObjectDisposed()
    {
        // Arrange — the first accept hands over a client whose socket is already disposed, so setting
        // TCP_NODELAY on it throws an ObjectDisposedException: the type the loop reads as its own
        // listener's stop. Every later accept is a real one on a loopback listener, so a real peer can
        // try to reach a script through the same loop afterwards. A loop that ends on the first
        // connection never makes the second accept, and never serves the peer, so in that case only
        // the bound ends each wait.
        var logger = new CapturingLogger();
        using var accepted = AcceptedClients.DisposedSocket();
        using var client = new ReleaseSignallingClient(accepted.Socket);
        using var pair = new TcpListener(IPAddress.Loopback, 0);
        pair.Start();
        var scriptReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var strategy = Substitute.For<IMappingStrategy>();
        strategy.Resolve(Arg.Any<AgiRequest>()).Returns(new SignallingScript(scriptReached));
        var attempts = 0;
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = CreateServer(strategy, logger, new FakeTimeProvider());
        server.AcceptOverride = token =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return ValueTask.FromResult<TcpClient>(client);

            secondAttempt.TrySetResult();
            return pair.AcceptTcpClientAsync(token);
        };

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var health = await new AgiHealthCheck(server).CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

            // Act — the peer connects only once the first connection has failed, and sends a request
            using var peer = new TcpClient();
            using (new AssertionScope())
            {
                var nextAccept = () => secondAttempt.Task;
                await nextAccept.Should().CompleteWithinAsync(
                    SignalTimeout,
                    "one connection's closed socket is not the server's stop, so the loop accepts again; " +
                    "attempts = {0}, IsRunning = {1}, health = {2} ('{3}'), the server logged [{4}]",
                    Volatile.Read(ref attempts),
                    server.IsRunning,
                    health.Status,
                    health.Description,
                    logger.Describe());

                await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)pair.LocalEndpoint).Port, TestContext.Current.CancellationToken);
                var stream = peer.GetStream();
                await stream.WriteAsync(Encoding.UTF8.GetBytes(AgiRequestHeaders), TestContext.Current.CancellationToken);
                await stream.FlushAsync(TestContext.Current.CancellationToken);

                // Assert
                var served = () => scriptReached.Task;
                await served.Should().CompleteWithinAsync(
                    SignalTimeout,
                    "a peer that connects after one connection's failure is still served: its script " +
                    "is reached");
                server.IsRunning.Should().BeTrue("the server is still bound and still accepting");
                await ReleasedOrBoundAsync(client);
                logger.Entries.Should().ContainSingle(
                    entry => entry.Level == LogLevel.Error
                        && entry.EventName == "ConnectionError"
                        && entry.ExceptionType == nameof(ObjectDisposedException),
                    "the failure belongs to that one connection, so it is reported once as its error; " +
                    "the server logged [{0}]",
                    logger.Describe());
                logger.Entries.Should().NotContain(
                    entry => entry.EventName == "AcceptLoopFailed",
                    "no accept failed");
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ------------------------------------------- a connection whose stream cannot be obtained

    [Fact]
    public async Task HandleConnectionAsync_ShouldCloseTheSocketAndReportIt_WhenTheAcceptedClientIsNotConnected()
    {
        // Arrange — the accept seam hands over a TCP client that was never connected. Setting
        // TCP_NODELAY on it and reading its remote endpoint succeed, so the failure lands one step
        // later, when the handler asks the client for its stream (GetStream() throws
        // InvalidOperationException). The handler owns the connection by then, so it has to close it
        // and report the failure itself: nothing observes the task the loop discards.
        //
        // The handler runs on its own work item, so the next accept says nothing about it. Releasing the
        // client is the last thing it does with the connection, after reporting the failure, so the test
        // waits for that release before it collects. A failure that escapes the handler releases nothing:
        // the wait then ends on its bound, long after the faulted task completed, so the
        // unobserved-exception witness sees it.
        using var counters = new AgiCounters();
        var logger = new CapturingLogger();
        using var accepted = AcceptedClients.NeverConnected();
        using var client = new ReleaseSignallingClient(accepted.Socket);
        using var unobserved = new UnobservedServerFaults(nameof(FastAgiServer));
        var attempts = 0;
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = CreateServer(Substitute.For<IMappingStrategy>(), logger, new FakeTimeProvider());
        server.AcceptOverride = token =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return ValueTask.FromResult<TcpClient>(client);

            secondAttempt.TrySetResult();
            return AcceptedClients.ParkUntilCancelledAsync(token);
        };

        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act
            await secondAttempt.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            await ReleasedOrBoundAsync(client);
            UnobservedServerFaults.CollectDiscardedTasks();

            // Assert
            using (new AssertionScope())
            {
                accepted.IsSocketClosed.Should().BeTrue(
                    "the handler owns the connection, so it closes it when it cannot serve it; the " +
                    "server logged [{0}]",
                    logger.Describe());
                logger.Entries.Should().ContainSingle(
                    entry => entry.Level == LogLevel.Error
                        && entry.EventName == "ConnectionError"
                        && entry.ExceptionType == nameof(InvalidOperationException),
                    "a connection whose stream cannot be obtained is that connection's failure, reported " +
                    "once as its error; the server logged [{0}]",
                    logger.Describe());
                unobserved.Faults.Should().BeEmpty(
                    "the failure is reported where it happened, so it does not escape the task the loop " +
                    "discards, where nothing observes it; every unobserved exception seen: [{0}]",
                    string.Join("; ", unobserved.All));
                counters.Accepted.Should().Be(
                    0,
                    "a connection that never got a stream is not counted as accepted; counters = {0}",
                    counters.Describe());
                counters.Failed.Should().Be(
                    0,
                    "no script ran for that connection, so no script failed; counters = {0}",
                    counters.Describe());
                logger.Entries.Should().NotContain(
                    entry => entry.EventName == "AcceptLoopFailed",
                    "no accept failed");
                server.IsRunning.Should().BeTrue("one connection failing is not the server failing");
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ------------------------------------------- a connection whose timeout cannot be armed

    /// <summary>The longest time a .NET timer takes, in milliseconds: about 49.7 days.</summary>
    private const long LongestTimer = 4294967294;

    [Fact]
    public async Task HandleConnectionAsync_ShouldServeTheConnection_WhenTheConnectionTimeoutIsTheLongestATimerTakes()
    {
        // Arrange
        var script = new RecordingScript();
        await using var server = new FastAgiServer(0, script, new CapturingLogger())
        {
            ConnectionTimeout = TimeSpan.FromMilliseconds(LongestTimer),
        };
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Act
        using var peer = await AgiScriptPeer.ConnectAsync(server.BoundPort, TestContext.Current.CancellationToken);

        // Assert
        (await BoundedWait.EndsWithinAsync(script.Ran, SignalTimeout)).Should().BeTrue("a timer can be armed for it");
    }

    [Theory]
    [InlineData(LongestTimer + 1)]
    [InlineData(long.MaxValue / TimeSpan.TicksPerMillisecond)]
    public async Task HandleConnectionAsync_ShouldCloseTheConnectionAndReportItOnce_WhenTheConnectionTimeoutCannotBeArmed(long milliseconds)
    {
        // Arrange — no timer takes a TimeSpan this long, so arming the connection's timeout throws, after the stream was
        // obtained and before the request is read
        using var counters = new AgiCounters();
        var logger = new CapturingLogger();
        var script = new RecordingScript();
        var server = new FastAgiServer(0, script, logger) { ConnectionTimeout = TimeSpan.FromMilliseconds(milliseconds) };
        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Act
            using var peer = await AgiScriptPeer.ConnectAsync(server.BoundPort, TestContext.Current.CancellationToken);
            var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);

            // Assert
            using (new AssertionScope())
            {
                closed.Should().BeTrue("a connection the server cannot serve is closed, not left open");
                logger.Entries.Where(entry => entry.EventName == "ConnectionError").Should().ContainSingle(
                        "the failure is that connection's, reported once; the server logged [{0}]", logger.Describe())
                    .Which.ExceptionType.Should().Be(nameof(ArgumentOutOfRangeException));
                script.Runs.Should().Be(0);
                counters.Failed.Should().Be(0, "no script ran, so none failed");
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------------- control: the stop

    [Fact]
    public async Task StopAsync_ShouldReportNeitherAnAcceptFailureNorAConnectionError_WhenTheServerIsStopped()
    {
        // Arrange — the real listener, and a real connection whose script is running when the stop
        // lands, so the loop is parked on its next accept and a handler is in flight. The stop aborts
        // the pending accept and cancels the script. StopAsync does not wait for handlers; the handler
        // releases the connection only after its catch has run, so the peer reading the end of the
        // stream is what orders the assertions after everything the handler logged.
        var scriptReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var strategy = Substitute.For<IMappingStrategy>();
        strategy.Resolve(Arg.Any<AgiRequest>()).Returns(new ParkedScript(scriptReached));
        var logger = new CapturingLogger();
        var server = new FastAgiServer(0, strategy, logger);
        await server.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            using var peer = new TcpClient();
            // The server is started on port 0, so the OS picks the port when it binds; a port probed
            // first and bound later can be taken in between by any process on the machine.
            await peer.ConnectAsync(IPAddress.Loopback, server.BoundPort, TestContext.Current.CancellationToken);
            var stream = peer.GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes(AgiRequestHeaders), TestContext.Current.CancellationToken);
            await stream.FlushAsync(TestContext.Current.CancellationToken);
            await scriptReached.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Act
            await server.StopAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            var read = await stream.ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Assert
            using (new AssertionScope())
            {
                read.Should().Be(0, "the handler released the connection the stop cut short");
                logger.Entries.Should().NotContain(
                    entry => entry.EventName == "AcceptLoopFailed",
                    "an accept aborted by the stop is the stop, not an accept failure; the server " +
                    "logged [{0}]",
                    logger.Describe());
                logger.Entries.Should().NotContain(
                    entry => entry.EventName == "ConnectionError",
                    "a connection the stop cut short ended with the stop, which is not a connection " +
                    "error; the server logged [{0}]",
                    logger.Describe());
                logger.Entries.Should().Contain(
                    entry => entry.EventName == "ServerStopped",
                    "the stop ran to the end");
                server.IsRunning.Should().BeFalse();
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------------------------ helpers

    /// <summary>
    /// Waits for the handler to release <paramref name="client"/>, or for the bound when it never does: what that leaves
    /// behind is for the test's own assertions to say.
    /// </summary>
    private static async Task ReleasedOrBoundAsync(ReleaseSignallingClient client) =>
        await Task.WhenAny(client.Released, Task.Delay(SignalTimeout, TestContext.Current.CancellationToken)); // fence-allow: GUARD-TIMEOUT — ends on the release

    /// <summary>
    /// A server on port 0 whose accepts the test supplies through <c>AcceptOverride</c>: its own
    /// listener is bound but never accepted from.
    /// </summary>
    private static FastAgiServer CreateServer(
        IMappingStrategy strategy,
        ILogger<FastAgiServer> logger,
        TimeProvider timeProvider) =>
        new(0, strategy, logger, timeProvider);

    /// <summary>A server log entry, reduced to what these tests assert on.</summary>
    private sealed record LogEntry(LogLevel Level, string? EventName, string? ExceptionType);

    /// <summary>Records every entry the server logs.</summary>
    private sealed class CapturingLogger : ILogger<FastAgiServer>
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyCollection<LogEntry> Entries => _entries.ToArray();

        /// <summary>Every entry as <c>Level:EventName(ExceptionType)</c>, for a failure message.</summary>
        public string Describe() =>
            string.Join(", ", _entries.Select(entry => $"{entry.Level}:{entry.EventName}({entry.ExceptionType})"));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue(new LogEntry(logLevel, eventId.Name, exception?.GetType().Name));
    }

    /// <summary>A script that reports it ran and returns, so the connection is served and released.</summary>
    private sealed class SignallingScript : IAgiScript
    {
        private readonly TaskCompletionSource _reached;

        public SignallingScript(TaskCompletionSource reached) => _reached = reached;

        public ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            _reached.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A script that reports it ran, then runs until its token is cancelled, so a stop lands on a
    /// connection that is still being served.
    /// </summary>
    private sealed class ParkedScript : IAgiScript
    {
        private readonly TaskCompletionSource _reached;

        public ParkedScript(TaskCompletionSource reached) => _reached = reached;

        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = cancellationToken.Register(() => cancelled.TrySetCanceled(cancellationToken));
            _reached.TrySetResult();
            await cancelled.Task;
        }
    }
}
