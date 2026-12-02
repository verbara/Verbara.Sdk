using System.Collections.Concurrent;
using System.Net.WebSockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Tests.TestSupport;
using Verbara.Sdk.Tests.Shared.Sockets;

namespace Verbara.Sdk.Ari.Tests.Audio;

/// <summary>
/// The unserved-stream deadline of the ARI AudioSocket server: an announced stream nobody reads or writes within
/// <see cref="AudioServerOptions.UnservedStreamTimeout"/> is hung up with one hangup frame, logged once at Warning and
/// counted once on <c>audio.streams.unserved</c> with the AudioSocket transport tag; the first read or write cancels
/// the deadline for good; a stream with no observer waits for a consumer like any other; the WebSocket server ignores
/// the option; <see cref="AudioServerOptions.IdleTimeout"/> closes no identified stream.
/// </summary>
/// <remarks>
/// Real server on a loopback port, raw peer, fake clock. The deadline's callback runs on the thread that advances the
/// clock, and the server counts and logs in it before it hangs the stream up, so "nothing was counted" is read right
/// after an advance.
/// </remarks>
[Collection(AudioStreamMetricsGroup.Name)]
public sealed class AudioSocketServerUnservedStreamTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan OneMs = TimeSpan.FromMilliseconds(1);

    private static TimeSpan SignalTimeout => UnservedStreamRig.SignalTimeout;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ── the deadline ──

    [Fact]
    public async Task UntouchedStream_ShouldBeHungUpOnceLoggedCountedAndReleased_WhenTheDeadlineRunsOut()
    {
        // Arrange — one observer that records the stream's states and does nothing with the stream
        var states = new ConcurrentQueue<AudioStreamState>();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriptions = new ConcurrentBag<IDisposable>();
        await using var rig = await UnservedStreamRig.StartAsync(Deadline, stream =>
            subscriptions.Add(stream.StateChanges.Subscribe(states.Enqueue, () => completed.TrySetResult())));
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        var stream = await rig.AnnouncedAsync(id);

        // Act — the far end keeps sending audio while the clock runs out
        await peer.SendAsync(AudioSocketFrames.Audio(1));
        rig.Clock.Advance(Deadline);
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        await completed.Task.WaitAsync(SignalTimeout, Ct);
        var released = await UnservedStreamRig.EventuallyAsync(() => rig.Options.Admission.Held == 0 && rig.Server.ActiveStreamCount == 0);

        // Assert
        using (new AssertionScope())
        {
            read.ClosedByServer.Should().BeTrue("the server closes the connection");
            read.Bytes.Should().Equal(UnservedStreamRig.HangupFrame, "exactly one hangup frame, then the end of the connection");
            rig.UnservedWarnings.Should().ContainSingle("one Warning per unserved stream")
                .Which.Message.Should().Contain(id.ToString(), "the Warning names the channel id");
            rig.Unserved.Total.Should().Be(1, "the stream is counted once on audio.streams.unserved, tagged audiosocket");
            rig.Unserved.Untagged.Should().Be(0);
            states.Count(s => s == AudioStreamState.Disconnected).Should().Be(1, "the stream publishes its ending once");
            released.Should().BeTrue("the stream leaves ActiveStreams and gives back its place under MaxConcurrentStreams");
            rig.Server.GetStream(id.ToString()).Should().BeNull();
            stream.IsConnected.Should().BeFalse();
            rig.Logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
        }

        foreach (var subscription in subscriptions)
            subscription.Dispose();
    }

    [Fact]
    public async Task UntouchedStream_ShouldStayOpenWithNothingWrittenOrCounted_WhenTheClockStopsOneMillisecondShortOfTheDeadline()
    {
        // Arrange
        await using var rig = await UnservedStreamRig.StartAsync(Deadline, _ => { });
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        await rig.AnnouncedAsync(id);

        // Act
        rig.Clock.Advance(Deadline - OneMs);
        var countedBefore = rig.Unserved.Total;
        var warnedBefore = rig.UnservedWarnings.Count;
        var closedBefore = peer.Read.IsCompleted;
        rig.Clock.Advance(OneMs);
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            countedBefore.Should().Be(0, "nothing is counted before the deadline");
            warnedBefore.Should().Be(0, "nothing is logged before the deadline");
            closedBefore.Should().BeFalse("nothing is written or closed before the deadline");
            read.Bytes.Should().Equal(UnservedStreamRig.HangupFrame, "the last millisecond runs the deadline out");
            rig.Unserved.Total.Should().Be(1);
        }
    }

    [Fact]
    public async Task StreamWithNoObserver_ShouldBeKeptForAConsumerThatFindsItBeforeTheDeadline()
    {
        // Arrange — no OnStreamConnected observer at all
        await using var rig = await UnservedStreamRig.StartAsync(Deadline, observer: null);
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        var found = await UnservedStreamRig.EventuallyAsync(() => rig.Server.GetStream(id.ToString()) is not null);
        var closedAtTheAnnouncement = peer.Read.IsCompleted;

        // Act — a consumer finds it through GetStream at 4 s and reads a frame, then the clock runs on
        rig.Clock.Advance(TimeSpan.FromSeconds(4));
        var stream = rig.Server.GetStream(id.ToString())!;
        await peer.SendAsync(AudioSocketFrames.Audio(3));
        var frame = await stream.ReadFrameAsync(Ct).AsTask().WaitAsync(SignalTimeout, Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(60));

        // Assert
        using (new AssertionScope())
        {
            found.Should().BeTrue("a stream with no observer is registered and found");
            closedAtTheAnnouncement.Should().BeFalse("a stream with no observer is not ended at its announcement");
            frame.Span[0].Should().Be(3);
            rig.Unserved.Total.Should().Be(0, "the consumer's read served it");
            peer.Read.IsCompleted.Should().BeFalse("the connection is still open");
        }
    }

    [Fact]
    public async Task Stream_ShouldNeverBeEndedByTheDeadline_WhenItsFirstReadComesInsideIt()
    {
        // Arrange
        await using var rig = await UnservedStreamRig.StartAsync(Deadline, _ => { });
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        var stream = await rig.AnnouncedAsync(id);

        // Act — the first read at 4 s, then nothing for another 60 s
        rig.Clock.Advance(TimeSpan.FromSeconds(4));
        await peer.SendAsync(AudioSocketFrames.Audio(4));
        await stream.ReadFrameAsync(Ct).AsTask().WaitAsync(SignalTimeout, Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(60));

        // Assert
        using (new AssertionScope())
        {
            rig.Unserved.Total.Should().Be(0, "a read inside the deadline cancels it for good");
            rig.UnservedWarnings.Should().BeEmpty();
        }

        await ShouldStayOpenAndCarryAudioAsync(peer, stream);
    }

    [Fact]
    public async Task Stream_ShouldNeverBeEndedByTheDeadline_WhenItsFirstTouchIsAWrite()
    {
        // Arrange
        await using var rig = await UnservedStreamRig.StartAsync(Deadline, _ => { });
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        var stream = await rig.AnnouncedAsync(id);

        // Act
        rig.Clock.Advance(TimeSpan.FromSeconds(4));
        await stream.WriteFrameAsync(new byte[] { 9, 9 }, Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(60));

        // Assert
        using (new AssertionScope())
        {
            rig.Unserved.Total.Should().Be(0, "a write is a touch");
            rig.UnservedWarnings.Should().BeEmpty();
            peer.Read.IsCompleted.Should().BeFalse();
        }
    }

    // ── no deadline ──

    [Fact]
    public async Task UntouchedStream_ShouldStayOpen_WhenTheTimeoutIsInfiniteAndThirtyDaysPass()
    {
        // Arrange — no observer, no consumer
        await using var rig = await UnservedStreamRig.StartAsync(Timeout.InfiniteTimeSpan, _ => { });
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        var stream = await rig.AnnouncedAsync(id);

        // Act
        rig.Clock.Advance(TimeSpan.FromDays(30));

        // Assert
        using (new AssertionScope())
        {
            rig.Unserved.Total.Should().Be(0, "Timeout.InfiniteTimeSpan means no deadline");
            rig.UnservedWarnings.Should().BeEmpty();
        }

        await ShouldStayOpenAndCarryAudioAsync(peer, stream);
    }

    // ── IdleTimeout closes no identified stream ──

    [Fact]
    public async Task IdentifiedStream_ShouldStayOpen_WhenIdleTimeoutPassesManyTimesWithNothingReadOrWritten()
    {
        // A pin of what IdleTimeout's documentation states: it bounds only the identification wait, so an identified
        // stream nobody serves is closed by nothing while the unserved deadline is off
        await using var rig = await UnservedStreamRig.StartAsync(Timeout.InfiniteTimeSpan, _ => { }, idleTimeout: TimeSpan.FromSeconds(1));
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        var stream = await rig.AnnouncedAsync(id);

        rig.Clock.Advance(TimeSpan.FromSeconds(60));

        peer.Read.IsCompleted.Should().BeFalse("IdleTimeout does not close an identified stream");
        await ShouldStayOpenAndCarryAudioAsync(peer, stream);
    }

    // ── the WebSocket server ignores the option ──

    [Fact]
    public async Task WebSocketStream_ShouldNotBeEndedByUnservedStreamTimeout_WhenNobodyReadsOrWritesItForSixtySeconds()
    {
        // Arrange — MediaStartTimeout zero: announced at once under its path segment, no other timer on the clock
        var clock = new FakeTimeProvider();
        var announced = new TaskCompletionSource<IAudioStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unserved = new UnservedStreamCounter();
        var (server, port) = await LoopbackServerBind.StartAsync(
            p => new WebSocketAudioServer(
                new AudioServerOptions
                {
                    WebSocketPort = p,
                    ListenAddress = "127.0.0.1",
                    IdleTimeout = TimeSpan.FromSeconds(5),
                    MediaStartTimeout = TimeSpan.Zero,
                    UnservedStreamTimeout = Deadline,
                },
                new CountingLogger<WebSocketAudioServer>(),
                clock),
            s => s.StartAsync());
        await using var _ = server;
        using var subscription = server.OnStreamConnected.Subscribe(stream => announced.TrySetResult(stream));
        using var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/media/unserved-ws"), Ct).WaitAsync(SignalTimeout, Ct);
        var stream = await announced.Task.WaitAsync(SignalTimeout, Ct);
        var receive = client.ReceiveAsync(new byte[1024], Ct);

        // Act
        clock.Advance(TimeSpan.FromSeconds(60));

        // Assert
        using (new AssertionScope())
        {
            unserved.Total.Should().Be(0, "the WebSocket server does not apply UnservedStreamTimeout");
            stream.IsConnected.Should().BeTrue("the untouched WebSocket stream is kept as before");
            receive.IsCompleted.Should().BeFalse("nothing was written to it and it was not closed");
            client.State.Should().Be(WebSocketState.Open);
        }
    }

    // ── a stream that ended another way is not counted ──

    [Fact]
    public async Task Stream_ShouldNotBeCountedAsUnserved_WhenTheFarEndHungUpBeforeTheDeadline()
    {
        await using var rig = await UnservedStreamRig.StartAsync(Deadline, _ => { });
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        await rig.AnnouncedAsync(id);

        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await peer.SendAsync(AudioSocketFrames.Hangup());
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(60));

        using (new AssertionScope())
        {
            read.Bytes.Should().BeEmpty("the server writes nothing to a stream the far end ended");
            rig.Unserved.Total.Should().Be(0, "a stream the far end ended is not unserved");
            rig.UnservedWarnings.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Stream_ShouldNotBeCountedAsUnserved_WhenItsObserverDisposedItBeforeTheDeadline()
    {
        await using var rig = await UnservedStreamRig.StartAsync(Deadline, stream => _ = stream.DisposeAsync().AsTask());
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        await rig.AnnouncedAsync(id);
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);

        rig.Clock.Advance(TimeSpan.FromSeconds(60));

        using (new AssertionScope())
        {
            read.Bytes.Should().BeEmpty("a disposal closes the connection without a frame, as before");
            rig.Unserved.Total.Should().Be(0, "a stream its consumer ended is not unserved");
            rig.UnservedWarnings.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Stream_ShouldNotBeCountedAsUnserved_WhenTheServerStoppedBeforeTheDeadline()
    {
        await using var rig = await UnservedStreamRig.StartAsync(Deadline, _ => { });
        var id = Guid.NewGuid();
        using var peer = await rig.ConnectAsync(id);
        await rig.AnnouncedAsync(id);

        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await rig.Server.StopAsync(Ct);
        await peer.Read.WaitAsync(SignalTimeout, Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(60));

        using (new AssertionScope())
        {
            rig.Unserved.Total.Should().Be(0, "a stream the stop ended is not unserved");
            rig.UnservedWarnings.Should().BeEmpty();
        }
    }

    /// <summary>
    /// The connection is still served: nothing was written to it, a frame the peer sends reaches the stream's read,
    /// and a frame the stream writes reaches the peer, followed by nothing of the server's own.
    /// </summary>
    private static async Task ShouldStayOpenAndCarryAudioAsync(UnservedStreamPeer peer, IAudioStream stream)
    {
        peer.Read.IsCompleted.Should().BeFalse("the connection is still open");
        await peer.SendAsync(AudioSocketFrames.Audio(7));
        var frame = await stream.ReadFrameAsync(Ct).AsTask().WaitAsync(SignalTimeout, Ct);
        frame.Span[0].Should().Be(7, "the stream still reads audio");

        await stream.WriteFrameAsync(new byte[] { 1, 2, 3, 4 }, Ct);
        await peer.SendAsync(AudioSocketFrames.Hangup());
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        read.Bytes.Should().Equal(
            AudioSocketFrames.Build(AudioFrameType.Audio, [1, 2, 3, 4]),
            "the server wrote the stream's audio and no hangup of its own");
    }
}
