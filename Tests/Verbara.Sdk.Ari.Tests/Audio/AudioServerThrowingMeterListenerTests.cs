using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Diagnostics;
using Verbara.Sdk.Ari.Tests.TestSupport;
using Verbara.Sdk.Tests.Shared.Metrics;
using Verbara.Sdk.Tests.Shared.Sockets;

namespace Verbara.Sdk.Ari.Tests.Audio;

/// <summary>
/// A host metric listener that throws on a refusal, an unserved stream, a stream's ending or an observer's failure costs
/// an ARI audio server that measurement and nothing else. Out of memory is not such a failure: it gets out.
/// </summary>
[Collection(AudioStreamMetricsGroup.Name)]
public sealed class AudioServerThrowingMeterListenerTests
{
    private static readonly TimeSpan SignalTimeout = FaultedAudioServer.SignalTimeout;

    private const string SubscriberFaults = "audio.stream_connected.subscriber_faults";

    [Theory]
    [InlineData(AudioServerKind.AudioSocket)]
    [InlineData(AudioServerKind.WebSocket)]
    public async Task AcceptLoopAsync_ShouldKeepAccepting_WhenAMeterListenerThrowsOnTheRefusalCount(AudioServerKind kind)
    {
        // Arrange — the only place is taken, and the first accept hands over one connection
        using var listener = ThrowingMeterListener.OnMeasurement(TransportFailureCounter.MeterName, "audio.connections.refused");
        using var client = AcceptedClients.NeverConnected();
        var rig = new FaultedAudioServer(kind, HostLoggerFailure.None);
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
                listener.Hits.Should().Be(1);
                client.IsSocketClosed.Should().BeTrue();
                rig.Log.LinesOf("StreamLimitReached").Should().ContainSingle("the Warning is still written")
                    .Which.Message.Should().Contain("(1)", "it names the limit");
            }
        }
        finally
        {
            await rig.EndAsync();
        }
    }

    [Theory]
    [InlineData(AudioServerKind.AudioSocket, "audio.streams.closed", new[] { AudioStreamState.Connected, AudioStreamState.Disconnected })]
    [InlineData(AudioServerKind.WebSocket, "audio.streams.closed", new[] { AudioStreamState.Connected, AudioStreamState.Disconnected })]
    [InlineData(AudioServerKind.AudioSocket, "audio.error.frames", new[] { AudioStreamState.Connected, AudioStreamState.Error, AudioStreamState.Disconnected })]
    [InlineData(AudioServerKind.AudioSocket, "audio.transport.failures", new[] { AudioStreamState.Connected, AudioStreamState.Disconnected })]
    [InlineData(AudioServerKind.WebSocket, "audio.transport.failures", new[] { AudioStreamState.Connected, AudioStreamState.Error, AudioStreamState.Disconnected })]
    public async Task Ending_ShouldGiveThePlaceBack_WhenAMeterListenerThrows(
        AudioServerKind kind, string instrument, AudioStreamState[] states)
    {
        // Arrange
        using var listener = ThrowingMeterListener.OnMeasurement(TransportFailureCounter.MeterName, instrument);
        var rig = await FaultedAudioServer.StartOnFreePortAsync(kind, HostLoggerFailure.None);
        try
        {
            using var farEnd = await rig.ConnectAsync(TestContext.Current.CancellationToken);
            var stream = await rig.FirstAnnounced.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Act
            await EndAsync(farEnd, instrument);

            // Assert
            await rig.ShouldHaveGivenThePlaceBackAsync(stream, states);
            listener.Hits.Should().Be(1, "the listener was told about that ending");
            await rig.ShouldAdmitTheNextAsync();
        }
        finally
        {
            await rig.EndAsync();
        }
    }

    [Fact]
    public async Task OnUnserved_ShouldHangUp_WhenAMeterListenerThrowsOnTheCount()
    {
        // Arrange
        var timeout = TimeSpan.FromSeconds(10);
        using var listener = ThrowingMeterListener.OnMeasurement(TransportFailureCounter.MeterName, "audio.streams.unserved");
        await using var rig = await UnservedStreamRig.StartAsync(timeout, static _ => { });
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        await rig.AnnouncedAsync(id);

        // Act — the timer's callback runs inside Advance
        var escaped = Record.Exception(() => rig.Clock.Advance(timeout));

        // Assert
        using (new AssertionScope())
        {
            escaped.Should().BeNull("nothing may leave a timer's callback");
            listener.Hits.Should().Be(1);
            rig.UnservedWarnings.Should().ContainSingle();
            (await BoundedWait.EndsWithinAsync(peer.Read, SignalTimeout)).Should().BeTrue("the stream is hung up");
        }

        var read = await peer.Read;
        read.Bytes.Should().Equal(UnservedStreamRig.HangupFrame);
        read.ClosedByServer.Should().BeTrue("the connection is closed after the frame");
    }

    [Theory]
    [InlineData(AudioServerKind.AudioSocket)]
    [InlineData(AudioServerKind.WebSocket)]
    public async Task OnStreamConnected_ShouldTellTheLaterObserver_WhenAnObserverAndAMeterListenerThrow(AudioServerKind kind)
    {
        // Arrange — an observer that throws on the stream, then one that records it
        using var listener = ThrowingMeterListener.OnMeasurement(TransportFailureCounter.MeterName, SubscriberFaults);
        var rig = await FaultedAudioServer.StartOnFreePortAsync(kind, HostLoggerFailure.None);
        var later = new TaskCompletionSource<IAudioStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var throwing = rig.Server.OnStreamConnected.Subscribe(static _ => throw new InvalidOperationException("observer"));
        using var recording = rig.Server.OnStreamConnected.Subscribe(stream => later.TrySetResult(stream));
        try
        {
            // Act
            using var farEnd = await rig.ConnectAsync(TestContext.Current.CancellationToken);
            var told = await BoundedWait.EndsWithinAsync(later.Task, SignalTimeout);

            // Assert
            using (new AssertionScope())
            {
                told.Should().BeTrue("the later observer is told about the stream");
                listener.Hits.Should().Be(1);
                rig.Log.LinesOf("StreamConnectedObserverFailed").Should().ContainSingle("the Warning is still written");
                rig.Server.ActiveStreamCount.Should().Be(1, "the stream stays open");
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
    public async Task DisposeAsync_ShouldCompleteTheLaterObserver_WhenAnObserverAndAMeterListenerThrowOnTheCompletion(AudioServerKind kind)
    {
        // Arrange — an observer that throws on the completion, then one that records it
        using var listener = ThrowingMeterListener.OnMeasurement(TransportFailureCounter.MeterName, SubscriberFaults);
        var rig = new FaultedAudioServer(kind, HostLoggerFailure.None);
        var completed = false;
        using var throwing = rig.Server.OnStreamConnected.Subscribe(
            static _ => { }, static () => throw new InvalidOperationException("observer"));
        using var later = rig.Server.OnStreamConnected.Subscribe(static _ => { }, () => completed = true);
        await rig.StartAsync();

        // Act
        var disposal = await Record.ExceptionAsync(async () => await rig.DisposeAsync());

        // Assert
        using (new AssertionScope())
        {
            disposal.Should().BeNull("neither failure is the disposal's");
            completed.Should().BeTrue("the later observer is told the streams are over");
            listener.Hits.Should().Be(1);
            rig.Log.LinesOf("StreamConnectedObserverFailedOnCompletion").Should().ContainSingle("the Warning is still written");
        }
    }

    // ------------------------------------------------------------ out of memory is not a listener's failure

    [Theory]
    [InlineData(AudioServerKind.AudioSocket)]
    [InlineData(AudioServerKind.WebSocket)]
    public async Task AcceptLoopAsync_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnTheRefusalCount(AudioServerKind kind)
    {
        // Arrange — the only place is taken. The first accept completes at once, so the refusal runs inside the start
        using var listener = ThrowingMeterListener.OnMeasurement(
            TransportFailureCounter.MeterName, "audio.connections.refused", failure: ThrowingMeterListener.OutOfMemory);
        using var client = AcceptedClients.NeverConnected();
        var rig = new FaultedAudioServer(kind, HostLoggerFailure.None);
        rig.Options.Admission.TryEnter(1).Should().BeTrue();
        var accepts = new AcceptScript(() => client.Client);
        rig.AcceptFrom(accepts);
        try
        {
            // Act
            await rig.StartAsync();

            // Assert — it left the refusal, so nothing after the count ran
            using (new AssertionScope())
            {
                listener.Hits.Should().Be(1);
                rig.Log.LinesOf("StreamLimitReached").Should().BeEmpty();
                accepts.AskedAgain.IsCompleted.Should().BeFalse();
            }
        }
        finally
        {
            await rig.EndAsync();
        }
    }

    [Theory]
    [InlineData(AudioServerKind.AudioSocket, "audio.error.frames")]
    [InlineData(AudioServerKind.WebSocket, "audio.transport.failures")]
    public async Task Ending_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsIt(AudioServerKind kind, string instrument)
    {
        // Arrange
        using var listener = ThrowingMeterListener.OnMeasurement(
            TransportFailureCounter.MeterName, instrument, failure: ThrowingMeterListener.OutOfMemory);
        var rig = await FaultedAudioServer.StartOnFreePortAsync(kind, HostLoggerFailure.None);
        try
        {
            using var farEnd = await rig.ConnectAsync(TestContext.Current.CancellationToken);
            var stream = await rig.FirstAnnounced.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Act
            await EndAsync(farEnd, instrument);

            // Assert — it left the read before the ending was told as an error; the read's own end still ends the stream
            await rig.ShouldHaveGivenThePlaceBackAsync(stream, [AudioStreamState.Connected, AudioStreamState.Disconnected]);
            listener.Hits.Should().Be(1);
        }
        finally
        {
            await rig.EndAsync();
        }
    }

    [Fact]
    public async Task ReadPumpAsync_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnTheTransportFailureCount()
    {
        // Arrange — the stream plays the identification frame, and its next read fails as a reset connection's does
        using var listener = ThrowingMeterListener.OnMeasurement(
            TransportFailureCounter.MeterName, "audio.transport.failures", failure: ThrowingMeterListener.OutOfMemory);
        await using var stream = new ScriptedStream(AudioSocketFrames.Uuid(Guid.NewGuid()), new IOException("reset"));
        await using var session = new AudioSocketSession(stream, "slin16", NullLogger.Instance);

        // Act
        session.Start();
        var read = await Record.ExceptionAsync(() => session.ReadPump!.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        read.Should().BeOfType<OutOfMemoryException>();
        listener.Hits.Should().Be(1);
    }

    [Fact]
    public void TryEnd_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnTheClosedCount()
    {
        // Arrange
        using var listener = ThrowingMeterListener.OnMeasurement(
            TransportFailureCounter.MeterName, "audio.streams.closed", failure: ThrowingMeterListener.OutOfMemory);
        using var channel = new AudioStreamStateChannel(AudioStreamState.Connecting, NullLogger.Instance, static () => "call");
        channel.RecordOpened(AudioStreamMetrics.AudioSocketTransport).Should().BeTrue();

        // Act
        var end = () => channel.TryEnd(error: false);

        // Assert
        end.Should().Throw<OutOfMemoryException>();
        listener.Hits.Should().Be(1);
    }

    [Fact]
    public async Task OnUnserved_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnTheCount()
    {
        // Arrange
        var timeout = TimeSpan.FromSeconds(10);
        using var listener = ThrowingMeterListener.OnMeasurement(
            TransportFailureCounter.MeterName, "audio.streams.unserved", failure: ThrowingMeterListener.OutOfMemory);
        await using var rig = await UnservedStreamRig.StartAsync(timeout, static _ => { });
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        await rig.AnnouncedAsync(id);

        // Act — the timer's callback runs inside Advance
        var escaped = Record.Exception(() => rig.Clock.Advance(timeout));

        // Assert
        escaped.Should().BeOfType<OutOfMemoryException>();
        listener.Hits.Should().Be(1);
    }

    [Theory]
    [InlineData(AudioServerKind.AudioSocket)]
    [InlineData(AudioServerKind.WebSocket)]
    public async Task DisposeAsync_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnAnObserversFailure(AudioServerKind kind)
    {
        // Arrange
        using var listener = ThrowingMeterListener.OnMeasurement(
            TransportFailureCounter.MeterName, SubscriberFaults, failure: ThrowingMeterListener.OutOfMemory);
        var rig = new FaultedAudioServer(kind, HostLoggerFailure.None);
        using var throwing = rig.Server.OnStreamConnected.Subscribe(
            static _ => { }, static () => throw new InvalidOperationException("observer"));
        await rig.StartAsync();

        // Act
        var disposal = await Record.ExceptionAsync(async () => await rig.DisposeAsync());

        // Assert
        disposal.Should().BeOfType<OutOfMemoryException>();
        listener.Hits.Should().Be(1);
    }

    /// <summary>
    /// The ending on which <paramref name="instrument"/> is counted: the far end ends the stream in order, reports an
    /// error, or breaks its connection.
    /// </summary>
    private static async Task EndAsync(AudioFarEnd farEnd, string instrument)
    {
        switch (instrument)
        {
            case "audio.streams.closed":
                await farEnd.CloseAsync();
                break;
            case "audio.error.frames":
                await farEnd.SendErrorAsync();
                break;
            default:
                farEnd.Reset();
                break;
        }
    }
}
