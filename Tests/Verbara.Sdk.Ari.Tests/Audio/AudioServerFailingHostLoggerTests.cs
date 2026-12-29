using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Tests.TestSupport;
using Verbara.Sdk.Tests.Shared.Sockets;

namespace Verbara.Sdk.Ari.Tests.Audio;

/// <summary>
/// A host logger that throws costs an ARI audio server the line it was writing and nothing else: it starts, accepts,
/// refuses, ends its streams and stops as if the line had been written.
/// </summary>
/// <remarks>
/// Runs in <see cref="AudioStreamMetricsGroup"/>: the refusal test reads a process-wide count.
/// </remarks>
[Collection(AudioStreamMetricsGroup.Name)]
public sealed class AudioServerFailingHostLoggerTests
{
    private static readonly TimeSpan SignalTimeout = FaultedAudioServer.SignalTimeout;

    [Theory]
    [InlineData(AudioServerKind.AudioSocket)]
    [InlineData(AudioServerKind.WebSocket)]
    public async Task AcceptLoopAsync_ShouldKeepAccepting_WhenTheLoggerThrowsOnTheAcceptFailure(AudioServerKind kind)
    {
        // Arrange
        var rig = new FaultedAudioServer(kind, HostLoggerFailure.EveryLineAfterTheFirst);
        var accepts = new AcceptScript(AcceptScript.OutOfDescriptors);
        rig.AcceptFrom(accepts);
        try
        {
            // Act
            await rig.StartAsync();
            var askedAgain = await BoundedWait.EndsWithinAsync(accepts.AskedAgain, SignalTimeout);

            // Assert
            using (new AssertionScope())
            {
                askedAgain.Should().BeTrue("the failed accept is retried after its backoff");
                rig.Log.ThrewOn("AcceptLoopFailed").Should().BeTrue();
                rig.IsRunning.Should().BeTrue();
            }
        }
        finally
        {
            await rig.EndAsync();
        }
    }

    [Theory]
    [InlineData(AudioServerKind.AudioSocket)]
    [InlineData(AudioServerKind.WebSocket)]
    public async Task AcceptLoopAsync_ShouldKeepAccepting_WhenTheLoggerThrowsOnARefusal(AudioServerKind kind)
    {
        // Arrange — the only place is taken, and the first accept hands over one connection
        using var refusals = new TransportFailureCounter(TransportFailureCounter.MeterName, "audio.connections.refused");
        using var client = AcceptedClients.NeverConnected();
        var rig = new FaultedAudioServer(kind, HostLoggerFailure.EveryLineAfterTheFirst);
        rig.Options.Admission.TryEnter(1).Should().BeTrue();
        var accepts = new AcceptScript(() => client.Client);
        rig.AcceptFrom(accepts);
        try
        {
            // Act
            await rig.StartAsync();
            var askedAgain = await BoundedWait.EndsWithinAsync(accepts.AskedAgain, SignalTimeout);

            // Assert
            using (new AssertionScope())
            {
                askedAgain.Should().BeTrue("the refusal ends that connection, not the loop");
                rig.Log.ThrewOn("StreamLimitReached").Should().BeTrue();
                client.IsSocketClosed.Should().BeTrue();
                refusals.Total.Should().Be(1);
            }
        }
        finally
        {
            await rig.EndAsync();
        }
    }

    [Theory]
    [InlineData(AudioServerKind.AudioSocket)]
    [InlineData(AudioServerKind.WebSocket)]
    public async Task StartAsync_ShouldServe_WhenTheLoggerThrows(AudioServerKind kind)
    {
        // Arrange
        FaultedAudioServer? rig = null;

        // Act
        var start = await Record.ExceptionAsync(
            async () => rig = await FaultedAudioServer.StartOnFreePortAsync(kind, HostLoggerFailure.EveryLine));

        // Assert
        start.Should().BeNull("the port is bound, and only the line about it failed");
        try
        {
            rig!.Log.ThrewOn("ServerStarted").Should().BeTrue();
            rig.IsRunning.Should().BeTrue();
            using var farEnd = await rig.ConnectAsync(TestContext.Current.CancellationToken);
            (await BoundedWait.EndsWithinAsync(rig.FirstAnnounced, SignalTimeout)).Should().BeTrue("the server accepts and serves");
        }
        finally
        {
            await rig!.EndAsync();
        }
    }

    [Theory]
    [InlineData(AudioServerKind.AudioSocket)]
    [InlineData(AudioServerKind.WebSocket)]
    public async Task DisposeAsync_ShouldFinish_WhenTheLoggerThrows(AudioServerKind kind)
    {
        // Arrange
        var rig = new FaultedAudioServer(kind, HostLoggerFailure.EveryLineAfterTheFirst);
        await rig.StartAsync();

        // Act
        var disposal = await Record.ExceptionAsync(async () => await rig.DisposeAsync());

        // Assert
        using (new AssertionScope())
        {
            disposal.Should().BeNull("only the line about the stop failed");
            rig.Log.ThrewOn("ServerStopped").Should().BeTrue();
            rig.IsRunning.Should().BeFalse();
            rig.AnnouncementsCompleted.IsCompletedSuccessfully.Should().BeTrue("the observers are told the streams are over");
        }
    }

    [Theory]
    [InlineData(AudioServerKind.AudioSocket, new[] { AudioStreamState.Connected, AudioStreamState.Disconnected })]
    [InlineData(AudioServerKind.WebSocket, new[] { AudioStreamState.Connected, AudioStreamState.Error, AudioStreamState.Disconnected })]
    public async Task Ending_ShouldGiveThePlaceBack_WhenTheLoggerThrowsOnTheTransportFailure(
        AudioServerKind kind, AudioStreamState[] states)
    {
        // Arrange
        var rig = await FaultedAudioServer.StartOnFreePortAsync(kind, HostLoggerFailure.On("TransportFailed"));
        try
        {
            using var farEnd = await rig.ConnectAsync(TestContext.Current.CancellationToken);
            var stream = await rig.FirstAnnounced.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Act
            farEnd.Reset();

            // Assert
            await rig.ShouldHaveGivenThePlaceBackAsync(stream, states);
            rig.Log.ThrewOn("TransportFailed").Should().BeTrue();
            await rig.ShouldAdmitTheNextAsync();
        }
        finally
        {
            await rig.EndAsync();
        }
    }
}

/// <summary>What an ended stream owes the next one, whatever failed while it ended.</summary>
internal static class AudioServerEndingAssertions
{
    /// <summary>
    /// Asserts that the stream's observers were told <paramref name="states"/>, that the server no longer lists it and
    /// that its place came back. What the test counted for that ending is read after this and before
    /// <see cref="ShouldAdmitTheNextAsync"/>, whose connection has an ending of its own.
    /// </summary>
    public static async Task ShouldHaveGivenThePlaceBackAsync(
        this FaultedAudioServer rig, StateRecording stream, AudioStreamState[] states)
    {
        var ended = await BoundedWait.EndsWithinAsync(stream.Completed, FaultedAudioServer.SignalTimeout);
        var released = await UnservedStreamRig.EventuallyAsync(() => rig.Options.Admission.Held == 0);
        using (new AssertionScope())
        {
            ended.Should().BeTrue("the stream's observers are told it is over");
            stream.States.Should().Equal(states);
            released.Should().BeTrue("the ended stream gives its place back");
            rig.Server.ActiveStreams.Should().BeEmpty();
        }
    }

    /// <summary>Asserts that a second connection is announced in the only place there is.</summary>
    public static async Task ShouldAdmitTheNextAsync(this FaultedAudioServer rig)
    {
        using var next = await rig.ConnectAsync(TestContext.Current.CancellationToken);
        (await BoundedWait.EndsWithinAsync(rig.SecondAnnounced, FaultedAudioServer.SignalTimeout))
            .Should().BeTrue("the next connection is admitted");
    }
}
