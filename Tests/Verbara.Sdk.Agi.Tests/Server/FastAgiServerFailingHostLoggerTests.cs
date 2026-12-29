using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Agi.Tests.TestSupport;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Tests.Shared.Logging;
using Verbara.Sdk.Tests.Shared.Sockets;
using Verbara.Sdk.Tests.Shared.Timing;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// A host logger that throws costs the server the line it was writing and nothing else: it starts, accepts, serves and
/// stops as if the line had been written.
/// </summary>
public sealed class FastAgiServerFailingHostLoggerTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AcceptLoopAsync_ShouldKeepAccepting_WhenTheLoggerThrowsOnTheAcceptFailure()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.EveryLineAfterTheFirst);
        var accepts = new AcceptScript(AcceptScript.OutOfDescriptors);
        var server = new FastAgiServer(0, new RecordingScript(), logger.For<FastAgiServer>()) { AcceptOverride = accepts.AcceptAsync };
        try
        {
            // Act
            await server.StartAsync(TestContext.Current.CancellationToken);
            var askedAgain = await BoundedWait.EndsWithinAsync(accepts.AskedAgain, SignalTimeout);

            // Assert
            using (new AssertionScope())
            {
                askedAgain.Should().BeTrue("the failed accept is retried after its backoff");
                logger.ThrewOn("AcceptLoopFailed").Should().BeTrue();
                server.State.Should().Be(AgiServerState.Listening);
            }
        }
        finally
        {
            await EndAsync(server);
        }
    }

    [Fact]
    public async Task StartAsync_ShouldServe_WhenTheLoggerThrows()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.EveryLine);
        var script = new RecordingScript();
        var server = new FastAgiServer(0, script, logger.For<FastAgiServer>());
        try
        {
            // Act
            var start = await Record.ExceptionAsync(async () => await server.StartAsync(TestContext.Current.CancellationToken));

            // Assert
            start.Should().BeNull("the port is bound, and only the line about it failed");
            logger.ThrewOn("ServerStarted").Should().BeTrue();
            server.State.Should().Be(AgiServerState.Listening);
            using var peer = await AgiScriptPeer.ConnectAsync(server.BoundPort, TestContext.Current.CancellationToken);
            (await BoundedWait.EndsWithinAsync(script.Ran, SignalTimeout)).Should().BeTrue("the server accepts and serves");
        }
        finally
        {
            await EndAsync(server);
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldRunTheScript_WhenTheLoggerThrows()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.EveryLineAfterTheFirst);
        var script = new RecordingScript();
        var server = new FastAgiServer(0, script, logger.For<FastAgiServer>());
        try
        {
            await server.StartAsync(TestContext.Current.CancellationToken);

            // Act
            using var peer = await AgiScriptPeer.ConnectAsync(server.BoundPort, TestContext.Current.CancellationToken);
            var ran = await BoundedWait.EndsWithinAsync(script.Ran, SignalTimeout);
            var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);

            // Assert
            using (new AssertionScope())
            {
                ran.Should().BeTrue("the connection's script runs");
                closed.Should().BeTrue("the connection is closed when its script ends");
                logger.ThrewOn("ConnectionAccepted").Should().BeTrue();
                logger.LinesOf("ConnectionError").Should().BeEmpty("a lost line is not a failure of the connection");
            }
        }
        finally
        {
            await EndAsync(server);
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldFinish_WhenTheLoggerThrows()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.EveryLineAfterTheFirst);
        var server = new FastAgiServer(0, new RecordingScript(), logger.For<FastAgiServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);
        var port = server.BoundPort;

        // Act
        var disposal = await Record.ExceptionAsync(
            () => server.DisposeAsync().AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using var late = new TcpClient();
        var connect = async () => await late.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        using (new AssertionScope())
        {
            disposal.Should().BeNull("only the line about the stop failed");
            logger.ThrewOn("ServerStopped").Should().BeTrue();
            server.State.Should().Be(AgiServerState.Stopped);
            await connect.Should().ThrowAsync<SocketException>("nothing listens any more");
        }
    }

    /// <summary>Ends the server whatever its disposal does: the disposal has its own test, and must not hide this one's verdict.</summary>
    private static async Task EndAsync(FastAgiServer server) =>
        await Record.ExceptionAsync(() => server.DisposeAsync().AsTask().WaitAsync(SignalTimeout));
}
