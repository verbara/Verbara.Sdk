namespace Verbara.Sdk.FunctionalTests.Layer5_Integration.Shutdown;

using System.Diagnostics;
using System.Net.Sockets;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Enums;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using Verbara.Sdk.Hosting;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class GracefulShutdownTests : FunctionalTestBase
{
    // -----------------------------------------------------------------------
    // Test 1: IHost stops and AMI connection becomes Disconnected
    // -----------------------------------------------------------------------
    [Fact]
    public async Task HostShutdown_ShouldCloseAmiConnection()
    {
        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(b => b.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(services => services.AddVerbara(o =>
            {
                o.Ami.Hostname = AsteriskContainerFixture.Host;
                o.Ami.Port = AsteriskContainerFixture.AmiPort;
                o.Ami.Username = AmiConnectionFactory.Username;
                o.Ami.Password = AmiConnectionFactory.Password;
                o.Ami.AutoReconnect = false;

                // Not incidental, and not visible to anyone grepping this tree for "4573":
                // AddVerbara always registers AgiHostedService, so starting this host binds AgiPort
                // on every interface. Left at its 4573 default it takes the one port
                // FastAgiIntegrationTests cannot move off, because the Asterisk dialplan dials back
                // to it (docker/functional/asterisk-config/extensions.conf). The two assemblies were
                // measured overlapping for 36 s inside one run — MaxCpuCount=1 does not separate
                // them — and the collision cost a queue entry. This test is about AMI shutdown and
                // never speaks AGI, so it takes whatever port the OS hands out.
                o.AgiPort = 0;
            }))
            .Build();

        await host.StartAsync(TestContext.Current.CancellationToken);

        var connection = host.Services.GetRequiredService<IAmiConnection>();
        connection.State.Should().Be(AmiConnectionState.Connected);

        await host.StopAsync(TestContext.Current.CancellationToken);

        connection.State.Should().BeOneOf(
            AmiConnectionState.Disconnected,
            AmiConnectionState.Disconnecting);
    }

    // -----------------------------------------------------------------------
    // Test 2: AGI server stops accepting after host shutdown
    // -----------------------------------------------------------------------
    [Fact]
    public async Task HostShutdown_ShouldStopAgiServer()
    {
        // Actually ephemeral now. The comment here used to say "pick a free ephemeral port" over a
        // hard-coded 14573, which is neither free by construction nor ephemeral; nothing else claims
        // 14573 today, so it never failed, but that is a property of the rest of the tree rather
        // than of this test. Port 0 makes it one — the same choice AgiHealthCheckIntegrationTests
        // already made. None of the assertions below look at the port.
        const int agiPort = 0;

        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(b => b.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(services => services.AddVerbara(o =>
            {
                o.Ami.Hostname = AsteriskContainerFixture.Host;
                o.Ami.Port = AsteriskContainerFixture.AmiPort;
                o.Ami.Username = AmiConnectionFactory.Username;
                o.Ami.Password = AmiConnectionFactory.Password;
                o.Ami.AutoReconnect = false;
                o.AgiPort = agiPort;
                o.AgiMappingStrategy = new SimpleMappingStrategy();
            }))
            .Build();

        // Start the AGI server directly (not through the host) to avoid binding conflicts
        var logger = host.Services
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger<FastAgiServer>();
        var agiServer = new FastAgiServer(agiPort, new SimpleMappingStrategy(), logger);
        await agiServer.StartAsync(TestContext.Current.CancellationToken);

        agiServer.IsRunning.Should().BeTrue("AGI server should be listening before shutdown");

        await agiServer.StopAsync(TestContext.Current.CancellationToken);

        agiServer.IsRunning.Should().BeFalse("AGI server must stop accepting connections after StopAsync");
        agiServer.State.Should().Be(AgiServerState.Stopped);

        await agiServer.DisposeAsync();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // -----------------------------------------------------------------------
    // Test 3: AudioSocket server stops listening after host shutdown
    // -----------------------------------------------------------------------
    [Fact]
    public async Task HostShutdown_ShouldStopAudioSocketServer()
    {
        // AudioSocketServer is registered only when ARI + ConfigureAudioServer is provided.
        // We test it directly here by instantiating through its hosted-service lifecycle.
        var options = new Verbara.Sdk.VoiceAi.AudioSocket.AudioSocketOptions
        {
            Port = 18765,
            ListenAddress = "127.0.0.1"
        };

        var loggerFactory = LoggerFactory;
        var audioLogger = loggerFactory.CreateLogger<Verbara.Sdk.VoiceAi.AudioSocket.AudioSocketServer>();
        var server = new Verbara.Sdk.VoiceAi.AudioSocket.AudioSocketServer(options, audioLogger);

        await server.StartAsync(CancellationToken.None);
        server.BoundPort.Should().Be(options.Port, "server should be listening on the configured port");

        // Now stop — simulating host shutdown
        await server.StopAsync(CancellationToken.None);

        // Verify the port is released: a fresh TCP connect must fail / refuse
        var portAccepting = false;
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync("127.0.0.1", options.Port, TestContext.Current.CancellationToken);
            portAccepting = true;
        }
        catch (SocketException) { /* expected — port should be released */ }

        portAccepting.Should().BeFalse("AudioSocketServer must release the port after StopAsync");

        await server.DisposeAsync();
    }

    // -----------------------------------------------------------------------
    // Test 4: Shutdown completes within 5 seconds
    // -----------------------------------------------------------------------
    [Fact]
    public async Task HostShutdown_ShouldCompleteWithinTimeout()
    {
        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(b => b.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(services => services.AddVerbara(o =>
            {
                o.Ami.Hostname = AsteriskContainerFixture.Host;
                o.Ami.Port = AsteriskContainerFixture.AmiPort;
                o.Ami.Username = AmiConnectionFactory.Username;
                o.Ami.Password = AmiConnectionFactory.Password;
                o.Ami.AutoReconnect = false;

                // Ephemeral for the same reason as HostShutdown_ShouldCloseAmiConnection: starting
                // this host would otherwise hold 4573 for the duration of the shutdown measurement.
                o.AgiPort = 0;
            }))
            .Build();

        await host.StartAsync(TestContext.Current.CancellationToken);

        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await host.StopAsync(cts.Token);
        sw.Stop();

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5),
            "graceful shutdown must complete within 5 seconds");
    }

    // -----------------------------------------------------------------------
    // Test 5: Pending actions are cancelled on shutdown
    // -----------------------------------------------------------------------
    [Fact]
    public async Task HostShutdown_ShouldCancelActiveOperations()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.AutoReconnect = false;
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(10);
        });

        await connection.ConnectAsync(TestContext.Current.CancellationToken);
        connection.State.Should().Be(AmiConnectionState.Connected);

        // Use a per-action CancellationToken that we control.
        // Cancel BEFORE sending actions so they are immediately doomed.
        using var actionCts = new CancellationTokenSource();
        await actionCts.CancelAsync();

        // Fire several actions with an already-cancelled token — they must throw
        var pendingTasks = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(async () =>
                await connection.SendActionAsync(
                    new Verbara.Sdk.Ami.Actions.PingAction(), actionCts.Token)))
            .ToList();

        await connection.DisconnectAsync(TestContext.Current.CancellationToken);

        // All pending tasks must complete (throw) quickly — must not hang
        Func<Task> waitAll = () => Task.WhenAll(pendingTasks).WaitAsync(TimeSpan.FromSeconds(5));
        await waitAll.Should().ThrowAsync<Exception>(
            "pending AMI actions must be cancelled/faulted when the token is cancelled");
    }

    // -----------------------------------------------------------------------
    // Test 6: No TCP socket leak after dispose
    // -----------------------------------------------------------------------
    [Fact]
    public async Task HostShutdown_ShouldNotLeakTcpSockets()
    {
        var connections = new List<IAmiConnection>();

        // Open several connections
        for (var i = 0; i < 3; i++)
        {
            var conn = AmiConnectionFactory.Create(LoggerFactory, opts =>
                opts.AutoReconnect = false);
            await conn.ConnectAsync(TestContext.Current.CancellationToken);
            connections.Add(conn);
        }

        // All connected
        connections.Should().AllSatisfy(c =>
            c.State.Should().Be(AmiConnectionState.Connected));

        // Dispose all
        foreach (var conn in connections)
            await conn.DisposeAsync();

        // After disposal every connection must be in a terminal state
        connections.Should().AllSatisfy(c =>
            c.State.Should().BeOneOf(
                AmiConnectionState.Disconnected,
                AmiConnectionState.Disconnecting,
                AmiConnectionState.Initial));
    }

    // -----------------------------------------------------------------------
    // Test 7: Double-dispose must not throw
    // -----------------------------------------------------------------------
    [Fact]
    public async Task DisposingConnection_ShouldBeIdempotent()
    {
        var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
            opts.AutoReconnect = false);

        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        // First dispose
        await connection.DisposeAsync();

        // Second dispose must not throw
        Func<Task> secondDispose = async () => await connection.DisposeAsync();
        await secondDispose.Should().NotThrowAsync(
            "DisposeAsync must be idempotent — calling it twice must not throw");
    }

    // -----------------------------------------------------------------------
    // Test 8: Shutdown during reconnect must not hang
    // -----------------------------------------------------------------------
    [Fact]
    public async Task ShutdownDuringReconnect_ShouldNotHang()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.AutoReconnect = true;
            opts.ReconnectInitialDelay = TimeSpan.FromMilliseconds(200);
            opts.MaxReconnectAttempts = 0; // unlimited
        });

        await connection.ConnectAsync(TestContext.Current.CancellationToken);
        connection.State.Should().Be(AmiConnectionState.Connected);

        try
        {
            // Kill Asterisk to trigger reconnect loop
            await DockerControl.KillContainerAsync();

            // Wait briefly so the connection notices the disconnect and starts reconnecting
            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

            // Now call DisconnectAsync while the reconnect loop is running
            // Must complete within 5 seconds — must not hang
            Func<Task> disconnect = async () =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await connection.DisconnectAsync(cts.Token);
            };

            await disconnect.Should().NotThrowAsync(
                "DisconnectAsync must succeed even while the reconnection loop is active");
        }
        finally
        {
            await DockerControl.StartContainerAsync();
            await DockerControl.WaitForHealthyAsync();
        }
    }
}
