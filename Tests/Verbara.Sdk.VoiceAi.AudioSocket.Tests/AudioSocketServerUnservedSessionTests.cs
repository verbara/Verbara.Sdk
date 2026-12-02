using FluentAssertions;
using FluentAssertions.Execution;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// The unserved-session deadline of the Voice AI AudioSocket server: a session the server keeps and nobody reads,
/// writes or hangs up within <see cref="AudioSocketOptions.UnservedSessionTimeout"/> is hung up with one hangup frame,
/// logged once at Warning and counted once on <c>audiosocket.sessions.unserved</c>; the first touch cancels the
/// deadline for good; the clock does not run while a subscriber runs; a server with no subscriber ends every session at
/// once.
/// </summary>
/// <remarks>
/// Real server, raw peer over the IPv4 loopback literal, fake clock. The deadline's callback runs on the thread that
/// advances the clock, and the server logs and counts in it before it ends the session, so "nothing was counted" is
/// read right after an advance, with no wait. "Nothing was written" is read as the peer's read still pending, and then
/// confirmed by a round trip on the session.
/// </remarks>
[Collection(AudioSocketConnectionMetricsGroup.Name)]
public sealed class AudioSocketServerUnservedSessionTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan OneMs = TimeSpan.FromMilliseconds(1);

    private static TimeSpan SignalTimeout => UnservedSessionRig.SignalTimeout;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ── the deadline ──

    [Fact]
    public async Task UntouchedSession_ShouldBeHungUpOnceLoggedAndCounted_WhenTheDeadlineRunsOut()
    {
        // Arrange — one subscriber that returns at once without touching the session
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);
        var session = await subscriber.Session;

        // Act — the far end keeps sending audio while the clock runs out
        await peer.SendAudioAsync(UnservedPeer.Payload(1));
        rig.Clock.Advance(Deadline);
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        await session.HungUp.WaitAsync(SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            read.ClosedByServer.Should().BeTrue("the server closes the connection");
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "exactly one hangup frame, then the end of the connection");
            rig.UnservedWarnings.Should().ContainSingle("one Warning per unserved session")
                .Which.Message.Should().Contain(peer.ChannelId.ToString(), "the Warning names the channel id");
            rig.Unserved.Total.Should().Be(1, "the session is counted once on audiosocket.sessions.unserved");
            subscriber.Hangups.Should().Be(1, "the session's hangup is raised once");
            rig.Server.PlacesHeld.Should().Be(0, "the session's place under MaxConcurrentSessions is given back");
            rig.Server.ActiveSessionCount.Should().Be(0);
            rig.Faults.Total.Should().Be(0, "an unserved session is not a subscriber fault");
            rig.Logger.Errors.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task UntouchedSession_ShouldStayOpenWithNothingWrittenOrCounted_WhenTheClockStopsOneMillisecondShortOfTheDeadline()
    {
        // Arrange
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);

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
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "the last millisecond runs the deadline out");
            rig.Unserved.Total.Should().Be(1);
        }
    }

    // ── a touch keeps the session for good ──

    [Fact]
    public async Task Session_ShouldNeverBeEndedByTheDeadline_WhenAConsumerStartsReadingInsideIt()
    {
        // Arrange
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);
        var session = await subscriber.Session;

        // Act — a consumer starts ReadAudioAsync at 9 s, reads nothing, and the clock runs another 60 s
        rig.Clock.Advance(TimeSpan.FromSeconds(9));
        var frames = session.ReadAudioAsync(Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(60));

        // Assert
        using (new AssertionScope())
        {
            rig.Unserved.Total.Should().Be(0, "a read inside the deadline cancels it for good");
            rig.UnservedWarnings.Should().BeEmpty();
        }

        await ShouldStayOpenAndCarryAudioAsync(peer, session, frames);
    }

    [Fact]
    public async Task Session_ShouldNeverBeEndedByTheDeadline_WhenItsFirstTouchIsAWrite()
    {
        // Arrange
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);
        var session = await subscriber.Session;

        // Act
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        var written = UnservedPeer.Payload(3);
        await session.WriteAudioAsync(written, Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(70));
        await peer.SendHangupAsync();
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            rig.Unserved.Total.Should().Be(0, "a write is a touch");
            rig.UnservedWarnings.Should().BeEmpty();
            read.Bytes.Should().Equal(UnservedPeer.AudioFrame(written), "the session's audio and no hangup of the server's own");
        }
    }

    [Fact]
    public async Task Session_ShouldWriteOneHangupFrameOfItsOwnAndCountNothing_WhenItsFirstTouchIsAHangup()
    {
        // Arrange
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);
        var session = await subscriber.Session;

        // Act
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await session.HangupAsync(Ct);
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(70));

        // Assert
        using (new AssertionScope())
        {
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "the hangup writes its own single frame");
            rig.Unserved.Total.Should().Be(0, "a hangup is a touch, not an unserved session");
            rig.UnservedWarnings.Should().BeEmpty();
        }
    }

    // ── the clock does not run while a subscriber runs ──

    [Fact]
    public async Task Session_ShouldNotBeCutWhileASubscriberRuns_AndShouldBeHungUpOnceTheDeadlineRunsOutAfterItReturns()
    {
        // Arrange — the only subscriber waits on a gate the test opens, without touching the session
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriber = new RecordingSubscriber(_ => gate.Task);
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await subscriber.Session.WaitAsync(SignalTimeout, Ct);

        // Act — 60 s with the subscriber still running, then it returns and the deadline runs from there
        rig.Clock.Advance(TimeSpan.FromSeconds(60));
        var countedWhileRunning = rig.Unserved.Total;
        var closedWhileRunning = peer.Read.IsCompleted;
        gate.SetResult();
        await rig.DecidedAsync(peer);
        rig.Clock.Advance(Deadline - OneMs);
        var countedBeforeTheDeadline = rig.Unserved.Total;
        rig.Clock.Advance(OneMs);
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        await subscriber.HungUp.WaitAsync(SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            countedWhileRunning.Should().Be(0, "a session whose subscriber is still running is served");
            closedWhileRunning.Should().BeFalse("nothing is written while the subscriber runs");
            countedBeforeTheDeadline.Should().Be(0, "the clock starts when the subscriber returns");
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "hung up once the deadline ran out after the subscriber returned");
            rig.Unserved.Total.Should().Be(1);
            subscriber.Hangups.Should().Be(1);
        }
    }

    [Fact]
    public async Task Session_ShouldNeverStartTheClock_WhenTheSubscriberStartsReadingBeforeItReturns()
    {
        // Arrange — the pipeline's shape: start ReadAudioAsync, then return
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        IAsyncEnumerable<ReadOnlyMemory<byte>>? frames = null;
        var subscriber = new RecordingSubscriber(session =>
        {
            frames = session.ReadAudioAsync(CancellationToken.None);
            return Task.CompletedTask;
        });
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);
        var session = await subscriber.Session;

        // Act
        rig.Clock.Advance(TimeSpan.FromMinutes(10));

        // Assert
        using (new AssertionScope())
        {
            rig.Unserved.Total.Should().Be(0, "a session touched before every subscriber returned never starts the clock");
            rig.UnservedWarnings.Should().BeEmpty();
        }

        await ShouldStayOpenAndCarryAudioAsync(peer, session, frames!);
    }

    // ── no subscriber ──

    [Theory]
    [InlineData(10_000L)]
    [InlineData(-1L)]
    public async Task Server_ShouldEndTheSessionAtOnceWithOneHangupFrame_WhenOnSessionStartedHasNoSubscriber(long deadlineMs)
    {
        // Arrange — no subscriber; the clock never moves. -1 ms is Timeout.InfiniteTimeSpan, which does not keep it either
        await using var rig = await UnservedSessionRig.StartAsync(TimeSpan.FromMilliseconds(deadlineMs));
        await using var peer = await rig.ConnectAsync();

        // Act
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        var released = await UnservedSessionRig.EventuallyAsync(() => rig.Closed.Total >= 1 && rig.Server.PlacesHeld == 0);

        // Assert
        using (new AssertionScope())
        {
            read.ClosedByServer.Should().BeTrue("a session nobody can serve is ended at once");
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "with one hangup frame, so the call goes on in the dialplan");
            released.Should().BeTrue("the session's hangup is raised and its place given back");
            rig.Closed.Total.Should().Be(1, "the session's hangup is raised once");
            rig.Unserved.Total.Should().Be(0, "it is not counted as unserved: nobody could serve it");
            rig.Logger.Errors.Should().BeEmpty();
        }
    }

    // ── no deadline ──

    [Fact]
    public async Task UntouchedSession_ShouldStayOpen_WhenTheTimeoutIsInfiniteAndThirtyDaysPass()
    {
        // Arrange
        await using var rig = await UnservedSessionRig.StartAsync(Timeout.InfiniteTimeSpan);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);
        var session = await subscriber.Session;

        // Act
        rig.Clock.Advance(TimeSpan.FromDays(30));

        // Assert
        using (new AssertionScope())
        {
            rig.Unserved.Total.Should().Be(0, "Timeout.InfiniteTimeSpan means no deadline");
            rig.UnservedWarnings.Should().BeEmpty();
        }

        await ShouldStayOpenAndCarryAudioAsync(peer, session, session.ReadAudioAsync(Ct));
    }

    // ── a side subscriber's failure ──

    [Fact]
    public async Task KeptSession_ShouldBeHungUpAndCountedAsUnservedNotAsAFault_WhenOneSubscriberFailedAndTheOtherReturnedWithoutTouchingIt()
    {
        // Arrange
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += _ => throw new InvalidOperationException("a side subscriber's own failure");
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);
        var closedAfterTheFailure = peer.Read.IsCompleted;

        // Act
        rig.Clock.Advance(Deadline);
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            closedAfterTheFailure.Should().BeFalse("the connection another subscriber completed on is kept");
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "then the deadline hangs it up");
            rig.Unserved.Total.Should().Be(1, "counted as unserved");
            rig.Faults.Total.Should().Be(1, "only the side subscriber's own failure is a fault");
            rig.UnservedWarnings.Should().ContainSingle();
        }
    }

    // ── a session that ended another way is not counted ──

    [Fact]
    public async Task Session_ShouldNotBeCountedAsUnserved_WhenTheSubscriberDisposedItAndReturned()
    {
        // Arrange — the shape of a consumer that drops a session it does not want
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        var subscriber = new RecordingSubscriber(async session => await session.DisposeAsync());
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);
        await peer.Read.WaitAsync(SignalTimeout, Ct);

        // Act
        rig.Clock.Advance(TimeSpan.FromSeconds(70));

        // Assert
        using (new AssertionScope())
        {
            rig.Unserved.Total.Should().Be(0, "a session its owner ended is not unserved");
            rig.UnservedWarnings.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Session_ShouldNotBeCountedAsUnserved_WhenTheFarEndHungUpBeforeTheDeadline()
    {
        // Arrange
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);
        var session = await subscriber.Session;

        // Act
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await peer.SendHangupAsync();
        await session.HungUp.WaitAsync(SignalTimeout, Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(70));
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            rig.Unserved.Total.Should().Be(0, "a session the far end ended is not unserved");
            rig.UnservedWarnings.Should().BeEmpty();
            read.Bytes.Should().BeEmpty("the server writes nothing to a session the far end ended");
        }
    }

    [Fact]
    public async Task Session_ShouldNotBeCountedAsUnserved_WhenTheServerStoppedBeforeTheDeadline()
    {
        // Arrange
        await using var rig = await UnservedSessionRig.StartAsync(Deadline);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        await using var peer = await rig.ConnectAsync();
        await rig.DecidedAsync(peer);

        // Act
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await rig.Server.StopAsync(Ct);
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(70));

        // Assert
        using (new AssertionScope())
        {
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "the stop's own single hangup frame");
            rig.Unserved.Total.Should().Be(0, "a session the stop ended is not unserved");
            rig.UnservedWarnings.Should().BeEmpty();
        }
    }

    /// <summary>
    /// The connection is still served: nothing was written to it, a frame the peer sends reaches the consumer's read,
    /// and a frame the session writes reaches the peer, followed by nothing of the server's own.
    /// </summary>
    private static async Task ShouldStayOpenAndCarryAudioAsync(
        UnservedPeer peer, AudioSocketSession session, IAsyncEnumerable<ReadOnlyMemory<byte>> frames)
    {
        peer.Read.IsCompleted.Should().BeFalse("the connection is still open");
        var inbound = UnservedPeer.Payload(7);
        await peer.SendAudioAsync(inbound);
        await using var reader = frames.GetAsyncEnumerator(Ct);
        (await reader.MoveNextAsync().AsTask().WaitAsync(SignalTimeout, Ct)).Should().BeTrue("the session still reads audio");
        reader.Current.ToArray().Should().Equal(inbound);

        var outbound = UnservedPeer.Payload(9);
        await session.WriteAudioAsync(outbound, Ct);
        await peer.SendHangupAsync();
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        read.Bytes.Should().Equal(UnservedPeer.AudioFrame(outbound), "the server wrote the session's audio and no hangup of its own");
    }
}
