using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Sdk.Tests.Shared.Metrics;
using Verbara.Sdk.Tests.Shared.Timing;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// A host metric listener that throws when the server's gauge is published or withdrawn, or on the unserved count, costs
/// that measurement and nothing else. Out of memory is not such a failure: it gets out.
/// </summary>
[Collection(AudioSocketConnectionMetricsGroup.Name)]
public sealed class AudioSocketServerThrowingMeterListenerTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    private const string MeterName = "Verbara.Sdk.VoiceAi.AudioSocket";
    private const string ActiveSessions = "audiosocket.sessions.active";

    [Fact]
    public async Task StartAsync_ShouldServe_WhenAMeterListenerThrowsOnTheGauge()
    {
        // Arrange
        using var listener = ThrowingMeterListener.OnPublication(MeterName, ActiveSessions);
        await using var server = CreateServer();
        var sessions = SessionStartedProbe.SubscribeTo(server);

        // Act
        var start = await Record.ExceptionAsync(() => server.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        start.Should().BeNull("the port is bound, and only the gauge failed");
        listener.Hits.Should().Be(1);
        var channelId = Guid.NewGuid();
        await using var peer = await AudioSocketPeer.ConnectAsync(server, channelId, TestContext.Current.CancellationToken);
        (await BoundedWait.EndsWithinAsync(sessions.Started(channelId), SignalTimeout)).Should().BeTrue("the server accepts and serves");
    }

    [Fact]
    public async Task OnUnserved_ShouldHangUp_WhenAMeterListenerThrowsOnTheCount()
    {
        // Arrange — one subscriber that keeps the session and never touches it
        var timeout = TimeSpan.FromSeconds(10);
        using var listener = ThrowingMeterListener.OnMeasurement(MeterName, "audiosocket.sessions.unserved");
        await using var rig = await UnservedSessionRig.StartAsync(timeout);
        rig.Server.OnSessionStarted += static _ => ValueTask.CompletedTask;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);

        // Act — the timer's callback runs inside Advance
        var escaped = Record.Exception(() => rig.Clock.Advance(timeout));

        // Assert
        using (new AssertionScope())
        {
            escaped.Should().BeNull("nothing may leave a timer's callback");
            listener.Hits.Should().Be(1);
            rig.UnservedWarnings.Should().ContainSingle();
            (await BoundedWait.EndsWithinAsync(peer.Read, SignalTimeout)).Should().BeTrue("the session is hung up");
        }

        var read = await peer.Read;
        read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame);
        read.ClosedByServer.Should().BeTrue("the connection is closed after the frame");
    }

    [Fact]
    public async Task DisposeAsync_ShouldFinish_WhenAMeterListenerThrowsOnTheGaugesWithdrawal()
    {
        // Arrange
        using var listener = ThrowingMeterListener.OnCompletion(MeterName, ActiveSessions);
        var server = CreateServer();
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Act
        var disposal = await Record.ExceptionAsync(
            () => server.DisposeAsync().AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert — a stop is a no-op only once the disposal has released the server
        disposal.Should().BeNull("the server is down, and only the gauge's withdrawal failed");
        listener.Hits.Should().Be(1);
        server.StopAsync(TestContext.Current.CancellationToken).Should().BeSameAs(Task.CompletedTask, "the disposal finished");
    }

    // ------------------------------------------------------------ out of memory is not a listener's failure

    [Fact]
    public async Task StartAsync_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnTheGauge()
    {
        // Arrange
        using var listener = ThrowingMeterListener.OnPublication(MeterName, ActiveSessions, ThrowingMeterListener.OutOfMemory);
        await using var server = CreateServer();

        // Act
        var start = await Record.ExceptionAsync(() => server.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        start.Should().BeOfType<OutOfMemoryException>();
        listener.Hits.Should().Be(1);
    }

    [Fact]
    public async Task DisposeAsync_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnTheGaugesWithdrawal()
    {
        // Arrange
        using var listener = ThrowingMeterListener.OnCompletion(MeterName, ActiveSessions, ThrowingMeterListener.OutOfMemory);
        var server = CreateServer();
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Act
        var disposal = await Record.ExceptionAsync(
            () => server.DisposeAsync().AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        disposal.Should().BeOfType<OutOfMemoryException>();
        listener.Hits.Should().Be(1);
    }

    [Fact]
    public async Task OnUnserved_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnTheCount()
    {
        // Arrange
        var timeout = TimeSpan.FromSeconds(10);
        using var listener = ThrowingMeterListener.OnMeasurement(
            MeterName, "audiosocket.sessions.unserved", failure: ThrowingMeterListener.OutOfMemory);
        await using var rig = await UnservedSessionRig.StartAsync(timeout);
        rig.Server.OnSessionStarted += static _ => ValueTask.CompletedTask;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);

        // Act — the timer's callback runs inside Advance
        var escaped = Record.Exception(() => rig.Clock.Advance(timeout));

        // Assert
        escaped.Should().BeOfType<OutOfMemoryException>();
        listener.Hits.Should().Be(1);
    }

    private static AudioSocketServer CreateServer() =>
        new(new AudioSocketOptions { ListenAddress = "127.0.0.1", Port = 0 }, NullLogger<AudioSocketServer>.Instance);
}
