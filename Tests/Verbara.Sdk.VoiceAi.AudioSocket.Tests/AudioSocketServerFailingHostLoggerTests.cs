using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Tests.Shared.Sockets;
using Verbara.Sdk.Tests.Shared.Timing;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// A host logger that throws costs the server the line it was writing and nothing else: it starts, accepts, serves and
/// stops as if the line had been written.
/// </summary>
public sealed class AudioSocketServerFailingHostLoggerTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AcceptLoopAsync_ShouldKeepAccepting_WhenTheLoggerThrowsOnTheAcceptFailure()
    {
        // Arrange
        var log = new FailingHostLog(HostLoggerFailure.EveryLineAfterTheFirst);
        var accepts = new AcceptScript(AcceptScript.OutOfDescriptors);
        var server = CreateServer(log);
        server.AcceptOverride = accepts.AcceptAsync;
        try
        {
            // Act
            await server.StartAsync(TestContext.Current.CancellationToken);
            var askedAgain = await BoundedWait.EndsWithinAsync(accepts.AskedAgain, SignalTimeout);

            // Assert
            using (new AssertionScope())
            {
                askedAgain.Should().BeTrue("the failed accept is retried after its backoff");
                log.ThrewOn("AcceptError").Should().BeTrue();
                server.AcceptLoop!.IsCompleted.Should().BeFalse("the loop is still accepting");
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
        var log = new FailingHostLog(HostLoggerFailure.EveryLine);
        var server = CreateServer(log);
        var sessions = SessionStartedProbe.SubscribeTo(server);
        try
        {
            // Act
            var start = await Record.ExceptionAsync(() => server.StartAsync(TestContext.Current.CancellationToken));

            // Assert
            start.Should().BeNull("the port is bound, and only the line about it failed");
            log.ThrewOn("ServerListening").Should().BeTrue();
            var channelId = Guid.NewGuid();
            await using var peer = await AudioSocketPeer.ConnectAsync(server, channelId, TestContext.Current.CancellationToken);
            (await BoundedWait.EndsWithinAsync(sessions.Started(channelId), SignalTimeout)).Should().BeTrue("the server accepts and serves");
        }
        finally
        {
            await EndAsync(server);
        }
    }

    [Fact]
    public async Task StartAsync_ShouldThrow_WhenItsPortIsHeld()
    {
        // Arrange — another listener holds the port: a start that binds nothing still says so, and never
        // reaches the line the logger would fail on
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        var log = new FailingHostLog(HostLoggerFailure.On("ServerListening"));
        await using var server = CreateServer(log, ((IPEndPoint)holder.LocalEndpoint).Port);

        // Act
        var start = await Record.ExceptionAsync(() => server.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            start.Should().BeOfType<SocketException>().Which.SocketErrorCode.Should().Be(SocketError.AddressAlreadyInUse);
            log.LinesOf("ServerListening").Should().BeEmpty();
            server.AcceptLoop.Should().BeNull("nothing was bound, so nothing accepts");
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldFinish_WhenTheLoggerThrows()
    {
        // Arrange
        var log = new FailingHostLog(HostLoggerFailure.EveryLineAfterTheFirst);
        var server = CreateServer(log);
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Act
        var disposal = await Record.ExceptionAsync(
            () => server.DisposeAsync().AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // The stop cancels the accept loop and does not wait for it.
        var accepting = !await BoundedWait.EndsWithinAsync(server.AcceptLoop!, SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            disposal.Should().BeNull("only the line about the stop failed");
            log.ThrewOn("ServerStopped").Should().BeTrue();
            accepting.Should().BeFalse("the server accepts no more");
        }
    }

    private static AudioSocketServer CreateServer(FailingHostLog log, int port = 0) =>
        new(new AudioSocketOptions { ListenAddress = "127.0.0.1", Port = port }, log.For<AudioSocketServer>());

    /// <summary>Ends the server whatever its disposal does: the disposal has its own test, and must not hide another's verdict.</summary>
    private static async Task EndAsync(AudioSocketServer server) =>
        await Record.ExceptionAsync(() => server.DisposeAsync().AsTask().WaitAsync(SignalTimeout));
}
