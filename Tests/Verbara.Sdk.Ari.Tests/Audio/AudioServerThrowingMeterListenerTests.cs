using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Tests.TestSupport;
using Verbara.Sdk.Tests.Shared.Metrics;
using Verbara.Sdk.Tests.Shared.Sockets;

namespace Verbara.Sdk.Ari.Tests.Audio;

/// <summary>
/// A host metric listener that throws on a refusal, an unserved stream or a stream's ending costs an ARI audio server
/// that measurement and nothing else.
/// </summary>
[Collection(AudioStreamMetricsGroup.Name)]
public sealed class AudioServerThrowingMeterListenerTests
{
    private static readonly TimeSpan SignalTimeout = FaultedAudioServer.SignalTimeout;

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

            // Act — the far end ends the stream in order, or breaks its connection
            if (instrument == "audio.streams.closed")
                await farEnd.CloseAsync();
            else
                farEnd.Reset();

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
}
