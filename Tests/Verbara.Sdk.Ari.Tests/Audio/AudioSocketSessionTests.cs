using System.Buffers;
using Verbara.Sdk.Ari.Audio;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.Ari.Tests.Audio;

public class AudioSocketSessionTests
{
    // The suite's hang detector: a wait that uses it ends on the event it waits for, never on this bound.
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Build a complete AudioSocket frame in memory: one byte of type, two of big-endian length.
    /// Hand-built rather than written with the codec, but still this file's own idea of the format —
    /// what pins it to the wire is <see cref="AudioSocketCapturedWireTests"/>.
    /// </summary>
    private static byte[] BuildFrame(AudioFrameType type, byte[] payload)
    {
        var frame = new byte[3 + payload.Length];
        frame[0] = (byte)type;
        frame[1] = (byte)(payload.Length >> 8);
        frame[2] = (byte)(payload.Length);
        payload.CopyTo(frame.AsSpan(3));
        return frame;
    }

    /// <summary>The sixteen bytes Asterisk sends for a UUID: RFC 4122 order, most significant first.</summary>
    private static byte[] UuidPayload(Guid uuid) => uuid.ToByteArray(bigEndian: true);

    [Fact]
    public async Task Session_ShouldParseUuidAndReadAudio()
    {
        var uuid = Guid.NewGuid();
        var uuidFrame = BuildFrame(AudioFrameType.Uuid, UuidPayload(uuid));
        var audioData = new byte[320];
        Random.Shared.NextBytes(audioData);
        var audioFrame = BuildFrame(AudioFrameType.Audio, audioData);
        var hangupFrame = BuildFrame(AudioFrameType.Hangup, []);

        // Concatenate all frames
        var allData = new byte[uuidFrame.Length + audioFrame.Length + hangupFrame.Length];
        uuidFrame.CopyTo(allData, 0);
        audioFrame.CopyTo(allData, uuidFrame.Length);
        hangupFrame.CopyTo(allData, uuidFrame.Length + audioFrame.Length);

        await using var memStream = new MemoryStream(allData);
        var session = new AudioSocketSession(memStream, "slin16", NullLogger.Instance);
        session.Start();

        // Wait for UUID to be parsed
        var timeout = Task.Delay(SignalTimeout, TestContext.Current.CancellationToken);
        while (string.IsNullOrEmpty(session.ChannelId) && !timeout.IsCompleted)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        session.ChannelId.Should().Be(uuid.ToString());
        session.Format.Should().Be("slin16");
        session.SampleRate.Should().Be(16000);

        // Read audio frame
        var frame = await session.ReadFrameAsync(TestContext.Current.CancellationToken);
        frame.Length.Should().Be(320);
        frame.ToArray().Should().BeEquivalentTo(audioData);
    }

    [Fact]
    public async Task ReadFrameAsync_ShouldReturnEmpty_WhenTheChannelIsCompleted()
    {
        // A lone Hangup frame is this transport's close frame: the read pump publishes Disconnected
        // and completes the audio channel's writer, so WaitToReadAsync resolves false and the
        // combined condition short-circuits before TryRead is ever consulted. This is the false
        // branch of ReadFrameAsync; Session_ShouldParseUuidAndReadAudio covers the true branch.
        var hangupFrame = BuildFrame(AudioFrameType.Hangup, []);
        await using var memStream = new MemoryStream(hangupFrame);
        var session = new AudioSocketSession(memStream, "slin16", NullLogger.Instance);
        session.Start();

        // Causal, not timed: channel completion is exactly what resolves this await, so no settling
        // delay is needed. The bound is a hang guard and is never reached on the happy path.
        var frame = await session.ReadFrameAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        frame.IsEmpty.Should().BeTrue();
        await session.DisposeAsync();
    }

    [Fact]
    public async Task Session_ShouldReportDisconnectedOnceOnHangup_WhenTheSessionIsThenDisposed()
    {
        var uuidFrame = BuildFrame(AudioFrameType.Uuid, UuidPayload(Guid.NewGuid()));
        var hangupFrame = BuildFrame(AudioFrameType.Hangup, []);

        var allData = new byte[uuidFrame.Length + hangupFrame.Length];
        uuidFrame.CopyTo(allData, 0);
        hangupFrame.CopyTo(allData, uuidFrame.Length);

        var states = new List<AudioStreamState>();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var memStream = new MemoryStream(allData);
        var session = new AudioSocketSession(memStream, "ulaw", NullLogger.Instance);
        using var sub = session.StateChanges.Subscribe(
            s =>
            {
                states.Add(s);
                if (s == AudioStreamState.Disconnected)
                    disconnected.TrySetResult();
            },
            () => completed.TrySetResult());
        session.Start();

        // The hangup frame ends the session; the disposal that follows, as every owner does, must not
        // publish the ending again. The recording is read once the sequence has completed.
        await disconnected.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await session.DisposeAsync();
        await completed.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        states.Should().Equal(
            [AudioStreamState.Connecting, AudioStreamState.Connected, AudioStreamState.Disconnected],
            "the ending is published once, last");
        session.SampleRate.Should().Be(8000);
    }

    [Fact]
    public async Task Session_ShouldHandleErrorFrame()
    {
        var uuidFrame = BuildFrame(AudioFrameType.Uuid, UuidPayload(Guid.NewGuid()));
        var errorFrame = BuildFrame(AudioFrameType.Error, "test error"u8.ToArray());

        var allData = new byte[uuidFrame.Length + errorFrame.Length];
        uuidFrame.CopyTo(allData, 0);
        errorFrame.CopyTo(allData, uuidFrame.Length);

        var states = new List<AudioStreamState>();
        var errored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var memStream = new MemoryStream(allData);
        var session = new AudioSocketSession(memStream, "slin16", NullLogger.Instance);
        using var sub = session.StateChanges.Subscribe(s =>
        {
            states.Add(s);
            if (s == AudioStreamState.Error)
                errored.TrySetResult();
        });
        session.Start();

        await errored.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        states.Should().Contain(AudioStreamState.Error);
    }

    [Fact]
    public async Task Session_DisposeAsync_ShouldCompleteCleanly()
    {
        var uuidFrame = BuildFrame(AudioFrameType.Uuid, UuidPayload(Guid.NewGuid()));
        await using var memStream = new MemoryStream(uuidFrame);
        var session = new AudioSocketSession(memStream, "slin16", NullLogger.Instance);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = session.StateChanges.Subscribe(s =>
        {
            if (s == AudioStreamState.Connected)
                connected.TrySetResult();
        });
        session.Start();

        await connected.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await session.DisposeAsync();

        session.IsConnected.Should().BeFalse();
    }
}
