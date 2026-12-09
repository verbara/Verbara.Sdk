using System.Collections.Concurrent;
using FluentAssertions;
using FluentAssertions.Execution;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// The stop of the Voice AI AudioSocket server returns only once every session it admitted has finished its hangup:
/// the server's own close bookkeeping (<c>audiosocket.connections.closed</c>, the session's duration) and every
/// <see cref="AudioSocketSession.OnHangup"/> handler. That holds for a session the stop ends itself and for one that
/// ended on its own just before (its far end hung up or closed, or its subscriber disposed it), whose hangup its read
/// loop is still raising. The wait is bounded on the server's clock and by the stop's token; a hangup handler that runs
/// the stop itself is not waited for by that stop; a session-start subscriber that is still running is not waited for.
/// </summary>
/// <remarks>
/// Real server, raw peer over the IPv4 loopback literal, fake clock that moves only when a test advances it. A hangup
/// handler that blocks on a gate holds the session's hangup open, and the timer the stop arms on the server's clock for
/// its wait is the signal that the stop is waiting: no test reads a real-time window.
/// </remarks>
[Collection(AudioSocketConnectionMetricsGroup.Name)]
public sealed class AudioSocketServerStopWaitsForHangupTests
{
    private static readonly TimeSpan OneMs = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// The server's bound on the stop's wait for hangups (its internal <c>StopHangupBound</c>), written out so the timer
    /// the stop arms for that wait can be told from the server's other timers.
    /// </summary>
    private static readonly TimeSpan StopHangupBound = TimeSpan.FromSeconds(5);

    private static TimeSpan SignalTimeout => UnservedSessionRig.SignalTimeout;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>How the held session ends before, or by, the stop.</summary>
    public enum Ending
    {
        /// <summary>The far end sends a hangup frame.</summary>
        PeerHangsUp,

        /// <summary>The far end closes the connection.</summary>
        PeerCloses,

        /// <summary>The session's subscriber disposes it.</summary>
        SubscriberDisposes,

        /// <summary>Nothing ends it before the stop, which ends it itself.</summary>
        StopEndsIt,
    }

    [Theory]
    [InlineData(Ending.PeerHangsUp)]
    [InlineData(Ending.PeerCloses)]
    [InlineData(Ending.SubscriberDisposes)]
    [InlineData(Ending.StopEndsIt)]
    public async Task StopAsync_ShouldNotReturnBeforeTheSessionsHangupHandlersReturned_WhenAHangupHandlerIsStillRunning(
        Ending ending)
    {
        // Arrange — a subscriber whose hangup handler holds the session's hangup open until the test lets it go
        await using var rig = await UnservedSessionRig.StartAsync(Timeout.InfiniteTimeSpan);
        using var held = new HeldHangup();
        rig.Server.OnSessionStarted += held.Subscribe;
        var peer = await rig.ConnectAsync();
        await using var _ = peer;
        await rig.DecidedAsync(peer);
        var session = await held.Session.WaitAsync(SignalTimeout, Ct);

        if (ending != Ending.StopEndsIt)
        {
            await EndOnItsOwnAsync(ending, peer, session);
            await held.Entered.WaitAsync(SignalTimeout, Ct);
        }

        // Act — the stop starts while the session's hangup is held (or about to be, by the stop's own ending)
        var stopTimer = rig.NextTimerDueAsync(StopHangupBound);
        var stop = rig.Server.StopAsync(Ct);
        var first = await Task.WhenAny(stop, stopTimer).WaitAsync(SignalTimeout, Ct);
        var stopReturnedWhileHeld = stop.IsCompleted;
        held.Release();
        await stop.WaitAsync(SignalTimeout, Ct);
        held.Order.Enqueue("stop returned");

        // Assert
        using (new AssertionScope())
        {
            first.Should().BeSameAs(stopTimer, "the stop waits, on the server's clock, for the hangup it does not own yet");
            stopReturnedWhileHeld.Should().BeFalse("the stop must not return while a hangup handler of its session runs");
            held.Order.Should().Equal(
                ["hangup handler returned", "stop returned"],
                "every hangup handler of the session returned before the stop did");
            rig.Closed.Total.Should().Be(1, "the session's close is counted once, before the stop returned");
            held.Hangups.Should().Be(1, "the session's hangup is raised once");
            rig.Server.ActiveSessionCount.Should().Be(0);
            rig.Server.PlacesHeld.Should().Be(0, "the session's place was given back before the stop returned");
            rig.Logger.Entries.Should().NotContain(
                e => e.EventName == "StopLeftHangupsRunning", "every hangup finished within the bound");
        }
    }

    [Fact]
    public async Task StopAsync_ShouldHaveCountedTheCloseOfASessionThatEndedOnItsOwn_WhenItReturns()
    {
        // Arrange — a session whose far end hung up: its transport is released, its hangup not necessarily raised yet
        await using var rig = await UnservedSessionRig.StartAsync(Timeout.InfiniteTimeSpan);
        var subscriber = new RecordingSubscriber();
        rig.Server.OnSessionStarted += subscriber.Handle;
        var peer = await rig.ConnectAsync();
        await using var _ = peer;
        await rig.DecidedAsync(peer);
        var session = await subscriber.Session.WaitAsync(SignalTimeout, Ct);
        await peer.SendHangupAsync();
        (await UnservedSessionRig.EventuallyAsync(() => !session.IsConnected)).Should().BeTrue("the far end hung up");

        // Act
        await rig.Server.StopAsync(Ct).WaitAsync(SignalTimeout, Ct);
        var closedAtStop = rig.Closed.Total;
        var hangupsAtStop = subscriber.Hangups;

        // Assert
        using (new AssertionScope())
        {
            closedAtStop.Should().Be(1, "the session's close is counted before the stop returns");
            hangupsAtStop.Should().Be(1, "the session's hangup was raised once, before the stop returned");
            rig.Server.PlacesHeld.Should().Be(0);
        }
    }

    [Fact]
    public async Task StopAsync_ShouldReturnAfterItsBoundAndLogAWarning_WhenAHangupHandlerNeverReturns()
    {
        // Arrange
        await using var rig = await UnservedSessionRig.StartAsync(Timeout.InfiniteTimeSpan);
        using var held = new HeldHangup();
        rig.Server.OnSessionStarted += held.Subscribe;
        var peer = await rig.ConnectAsync();
        await using var _ = peer;
        await rig.DecidedAsync(peer);
        await held.Session.WaitAsync(SignalTimeout, Ct);
        await peer.SendHangupAsync();
        await held.Entered.WaitAsync(SignalTimeout, Ct);

        // Act — the stop waits; the server's clock runs to one millisecond short of the bound, then to it
        var stopTimer = rig.NextTimerDueAsync(StopHangupBound);
        var stop = rig.Server.StopAsync(Ct);
        await stopTimer.WaitAsync(SignalTimeout, Ct);
        rig.Clock.Advance(StopHangupBound - OneMs);
        var returnedShortOfTheBound = stop.IsCompleted;
        rig.Clock.Advance(OneMs);
        await stop.WaitAsync(SignalTimeout, Ct);
        var warnings = rig.Logger.Entries.Where(e => e.EventName == "StopLeftHangupsRunning").ToList();
        held.Release();

        // Assert
        using (new AssertionScope())
        {
            returnedShortOfTheBound.Should().BeFalse("the bound has not run out yet");
            stop.IsCompletedSuccessfully.Should().BeTrue("the bound running out is not a failure of the stop");
            warnings.Should().ContainSingle("one Warning names what the stop left running")
                .Which.Message.Should().Contain("1", "it counts the sessions whose hangup had not finished");
        }
    }

    [Fact]
    public async Task StopAsync_ShouldReturnWithoutTheBound_WhenItsTokenIsCancelledWhileAHangupHandlerRuns()
    {
        // Arrange
        await using var rig = await UnservedSessionRig.StartAsync(Timeout.InfiniteTimeSpan);
        using var held = new HeldHangup();
        rig.Server.OnSessionStarted += held.Subscribe;
        var peer = await rig.ConnectAsync();
        await using var _ = peer;
        await rig.DecidedAsync(peer);
        await held.Session.WaitAsync(SignalTimeout, Ct);
        await peer.SendHangupAsync();
        await held.Entered.WaitAsync(SignalTimeout, Ct);
        using var graceful = new CancellationTokenSource();

        // Act — the host withdraws its graceful stop; the server's clock never moves
        var stopTimer = rig.NextTimerDueAsync(StopHangupBound);
        var stop = rig.Server.StopAsync(graceful.Token);
        await stopTimer.WaitAsync(SignalTimeout, Ct);
        var returnedBeforeTheCancel = stop.IsCompleted;
        await graceful.CancelAsync();
        await stop.WaitAsync(SignalTimeout, Ct);
        held.Release();

        // Assert
        using (new AssertionScope())
        {
            returnedBeforeTheCancel.Should().BeFalse("the stop waits for the hangup while its token stands");
            stop.IsCompletedSuccessfully.Should().BeTrue("a withdrawn graceful stop does not make the stop throw");
            rig.Logger.Entries.Should().ContainSingle(e => e.EventName == "StopLeftHangupsRunning");
        }
    }

    [Fact]
    public async Task StopAsync_ShouldReturnAndNotWaitForItsOwnHangup_WhenAHangupHandlerRunsTheStopSynchronously()
    {
        // Arrange — a hangup handler that stops the server and blocks its thread until that stop returns
        await using var rig = await UnservedSessionRig.StartAsync(Timeout.InfiniteTimeSpan);
        var subscriber = new RecordingSubscriber();
        var innerStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Server.OnSessionStarted += subscriber.Handle;
        var peer = await rig.ConnectAsync();
        await using var _ = peer;
        await rig.DecidedAsync(peer);
        var session = await subscriber.Session.WaitAsync(SignalTimeout, Ct);
        session.OnHangup += () =>
            innerStop.TrySetResult(rig.Server.StopAsync(CancellationToken.None).Wait(SignalTimeout, CancellationToken.None));

        // Act — the far end hangs up, so the read loop raises the hangup and the handler runs the stop on its thread
        await peer.SendHangupAsync();
        var returned = await innerStop.Task.WaitAsync(SignalTimeout + SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            returned.Should().BeTrue("a stop run inside a hangup handler does not wait for the hangup that runs it");
            (await UnservedSessionRig.EventuallyAsync(() => rig.Closed.Total == 1)).Should().BeTrue("the session's close is still counted once");
            subscriber.Hangups.Should().Be(1);
        }
    }

    [Fact]
    public async Task StopAsync_ShouldReturnAfterTheHangupAndNotWaitForTheSubscriber_WhenASessionStartSubscriberIsStillRunning()
    {
        // Arrange — a subscriber that never returns until the test lets it go
        await using var rig = await UnservedSessionRig.StartAsync(Timeout.InfiniteTimeSpan);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriberReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriber = new RecordingSubscriber(async _ =>
        {
            await gate.Task;
            subscriberReturned.TrySetResult();
        });
        rig.Server.OnSessionStarted += subscriber.Handle;
        var peer = await rig.ConnectAsync();
        await using var _ = peer;
        var session = await subscriber.Session.WaitAsync(SignalTimeout, Ct);

        // Act
        await rig.Server.StopAsync(Ct).WaitAsync(SignalTimeout, Ct);
        var subscriberStillRunning = !subscriberReturned.Task.IsCompleted;
        var hangupsAtStop = subscriber.Hangups;
        var closedAtStop = rig.Closed.Total;
        gate.TrySetResult();
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);

        // Assert
        using (new AssertionScope())
        {
            subscriberStillRunning.Should().BeTrue("the stop does not wait for a session-start subscriber");
            hangupsAtStop.Should().Be(1, "the session's hangup finished before the stop returned");
            closedAtStop.Should().Be(1, "its close was counted before the stop returned");
            session.IsConnected.Should().BeFalse();
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "the stop ended the session with one hangup frame");
        }
    }

    private static async Task EndOnItsOwnAsync(Ending ending, UnservedPeer peer, AudioSocketSession session)
    {
        switch (ending)
        {
            case Ending.PeerHangsUp:
                await peer.SendHangupAsync();
                break;
            case Ending.PeerCloses:
                await peer.DisposeAsync();
                break;
            case Ending.SubscriberDisposes:
                await session.DisposeAsync();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(ending), ending, null);
        }
    }

    /// <summary>
    /// A session-start subscriber whose hangup handler holds its thread (<see cref="ThreadHold"/>) until the test
    /// releases it, and records when it returned.
    /// </summary>
    private sealed class HeldHangup : IDisposable
    {
        private readonly TaskCompletionSource<AudioSocketSession> _session = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ThreadHold _hold = new();
        private int _hangups;

        public Task<AudioSocketSession> Session => _session.Task;

        /// <summary>Completes once the hangup handler holds its thread.</summary>
        public Task Entered => _hold.Held;

        public ConcurrentQueue<string> Order { get; } = new();

        public int Hangups => Volatile.Read(ref _hangups);

        public ValueTask Subscribe(AudioSocketSession session)
        {
            session.OnHangup += () =>
            {
                Interlocked.Increment(ref _hangups);
                _hold.Hold(SignalTimeout + SignalTimeout);
                Order.Enqueue("hangup handler returned");
            };
            _session.TrySetResult(session);
            return ValueTask.CompletedTask;
        }

        public void Release() => _hold.Release();

        /// <summary>Lets the handler go however far the test got.</summary>
        public void Dispose() => _hold.Free();
    }
}
