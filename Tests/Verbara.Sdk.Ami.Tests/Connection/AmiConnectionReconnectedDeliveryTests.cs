using Verbara.Sdk.Ami.Connection;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// <see cref="AmiConnection.Reconnected"/> reaches every handler, one after the other: a handler that throws is logged,
/// and the handlers subscribed after it still hear the reconnect. A consumer that subscribed before the live server, and
/// whose handler throws, must not keep the server's reload from running.
/// </summary>
/// <remarks>
/// A real <see cref="AmiConnection"/> over the in-memory <see cref="PipedSocket"/> harness; every socket's peer logs in
/// and answers Pings. Every wait is bounded by <see cref="Bound"/> and ends on the signal it asserts.
/// </remarks>
public sealed partial class AmiConnectionReconnectedDeliveryTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>What the held <c>Lost</c> records when it runs on no task: a task's id is never 0.</summary>
    private const int NotAQueueTask = 0;

    [Fact]
    public async Task Reconnected_ShouldReachLaterHandlers_WhenAnEarlierHandlerThrows()
    {
        using var peerCts = new CancellationTokenSource(Bound * 3);
        var sockets = new PipedSocketFactory();
        var serving = ServeEverySocketAsync(sockets, peerCts.Token);
        var logger = new SignalingLogger<AmiConnection>();
        await using var connection = new AmiConnection(Options.Create(new AmiConnectionOptions
        {
            Hostname = "localhost",
            Username = "admin",
            Password = "secret",
            ConnectionTimeout = PipedSocketFactory.ConnectLimit,
            DefaultResponseTimeout = PipedSocketFactory.ConnectLimit,
            EnableHeartbeat = false,
            AutoReconnect = true,
            ReconnectInitialDelay = TimeSpan.FromMilliseconds(50),
            ReconnectMaxDelay = TimeSpan.FromMilliseconds(50),
        }), sockets, logger);
        await connection.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Reconnected += () => throw new InvalidOperationException("a consumer's handler that throws");
        connection.Reconnected += () => later.TrySetResult();
        var errorLogged = logger.Logged("[AMI] Reconnect handler error");

        sockets.Created[0].CloseFromPeer();
        var reached = await CompletesWithinBoundAsync(later.Task);
        var logged = await CompletesWithinBoundAsync(errorLogged);

        using (new AssertionScope())
        {
            reached.Should().BeTrue("a handler that throws does not keep the handlers after it from hearing the reconnect");
            logged.Should().BeTrue("the handler's exception is logged");
            logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Line.Contains("[AMI] Reconnect handler error"),
                "the throw is logged as an error");
        }

        await peerCts.CancelAsync();
        await serving;
    }

    /// <summary>
    /// The first handler throws, and the host's logger throws on the report of it. The report is not a second failure:
    /// the handler after it still hears the reconnect, the reconnect settles, and the queue drains without a fault.
    /// </summary>
    [Fact]
    public async Task Reconnected_ShouldReachTheLaterHandlersAndSettleTheReconnect_WhenAHandlerAndTheLoggerThrow()
    {
        using var peerCts = new CancellationTokenSource(Bound * 3);
        var sockets = new PipedSocketFactory();
        var serving = ServeEverySocketAsync(sockets, peerCts.Token);
        var logger = new ReportThrowingLogger<AmiConnection>("[AMI] Reconnect handler error");
        await using var connection = CreateReconnecting(sockets, logger);
        await connection.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Reconnected += () => throw new InvalidOperationException("a consumer's handler that throws");
        connection.Reconnected += () => later.TrySetResult();
        connection.ReconnectSettled += _ => settled.TrySetResult();

        sockets.Created[0].CloseFromPeer();
        var reached = await CompletesWithinBoundAsync(later.Task);
        var wasSettled = await CompletesWithinBoundAsync(settled.Task);
        var drain = connection.PendingNotifications;
        var drained = await CompletesWithinBoundAsync(drain.ContinueWith(static _ => { }, TaskScheduler.Default));

        using (new AssertionScope())
        {
            reached.Should().BeTrue("a handler and a logger that throw do not keep the later handlers from the reconnect");
            wasSettled.Should().BeTrue("the reconnect settles after its handlers");
            drained.Should().BeTrue("the notification queue drains");
            drain.IsFaulted.Should().BeFalse("nothing the logger throws leaves the notification queue");
            logger.Thrown.Should().Be(1, "the logger was asked for the one report, and failed on it");
        }

        await peerCts.CancelAsync();
        await serving;
    }

    /// <summary>
    /// The sibling on the loss: the first <see cref="AmiConnection.Lost"/> handler throws, and the host's logger throws on
    /// the report of it. The handler after it is still told of the loss, and the queue drains without a fault.
    /// </summary>
    [Fact]
    public async Task Lost_ShouldReachTheLaterHandlers_WhenAHandlerAndTheLoggerThrow()
    {
        using var peerCts = new CancellationTokenSource(Bound * 3);
        var sockets = new PipedSocketFactory();
        var serving = ServeEverySocketAsync(sockets, peerCts.Token);
        var logger = new ReportThrowingLogger<AmiConnection>("[AMI] Connection-lost handler error");
        await using var connection = CreateReconnecting(sockets, logger);
        await connection.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Lost += _ => throw new InvalidOperationException("a consumer's handler that throws");
        connection.Lost += _ => later.TrySetResult();
        connection.Reconnected += () => reconnected.TrySetResult();

        sockets.Created[0].CloseFromPeer();
        var reached = await CompletesWithinBoundAsync(later.Task);
        var back = await CompletesWithinBoundAsync(reconnected.Task);
        var drain = connection.PendingNotifications;
        var drained = await CompletesWithinBoundAsync(drain.ContinueWith(static _ => { }, TaskScheduler.Default));

        using (new AssertionScope())
        {
            reached.Should().BeTrue("a handler and a logger that throw do not keep the later handlers from the loss");
            back.Should().BeTrue("the connection reconnects after the loss");
            drained.Should().BeTrue("the notification queue drains");
            drain.IsFaulted.Should().BeFalse("nothing the logger throws leaves the notification queue");
            logger.Thrown.Should().Be(1, "the logger was asked for the one report, and failed on it");
        }

        await peerCts.CancelAsync();
        await serving;
    }

    private static AmiConnection CreateReconnecting(PipedSocketFactory sockets, ILogger<AmiConnection> logger) =>
        new(Options.Create(new AmiConnectionOptions
        {
            Hostname = "localhost",
            Username = "admin",
            Password = "secret",
            ConnectionTimeout = PipedSocketFactory.ConnectLimit,
            DefaultResponseTimeout = PipedSocketFactory.ConnectLimit,
            EnableHeartbeat = false,
            AutoReconnect = true,
            ReconnectInitialDelay = TimeSpan.FromMilliseconds(50),
            ReconnectMaxDelay = TimeSpan.FromMilliseconds(50),
        }), sockets, logger);

    /// <summary>
    /// A reconnect completes while a <see cref="AmiConnection.Lost"/> handler of the same outage still holds the
    /// notification queue, so its <see cref="AmiConnection.Reconnected"/> waits in the queue; the caller then ends the
    /// connection. <c>DisconnectAsync</c> and <c>DisposeAsync</c> raise no <see cref="AmiConnection.Reconnected"/>
    /// (<see cref="IAmiConnection.DisconnectAsync"/>), so the queued one is not delivered once the queue reaches it.
    /// </summary>
    /// <remarks>
    /// The test waits for the queue to grow past the held <c>Lost</c>, which is the reconnect loop queueing
    /// <c>Reconnected</c>. It never waits on <see cref="AmiConnectionState.Connected"/>: the connect writes it before the
    /// loop checks for an ending and queues the notification, so a dispose there would make the loop skip the queueing,
    /// and the test would pass for the wrong reason.
    /// </remarks>
    [Fact]
    public async Task DisposeAsync_ShouldDeliverNoQueuedReconnected_WhenTheCallerEndsTheConnectionFirst()
    {
        var run = await HoldLostUntilReconnectedIsQueuedAsync();

        await run.Connection.DisposeAsync().AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        run.Gate.Release();
        await run.Connection.PendingNotifications.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await run.StopPeersAsync();

        using (new AssertionScope())
        {
            Volatile.Read(ref run.ReconnectedCalls[0]).Should().Be(0,
                "the caller's ending was recorded before the queue reached the Reconnected, and an ending raises no Reconnected");
            run.Logger.Entries.Should().Contain(
                e => e.Level == LogLevel.Debug && e.Line.Contains("[AMI] Reconnected not delivered"),
                "the Reconnected was queued before the ending and dropped at delivery, not skipped by the reconnect loop");
        }
    }

    /// <summary>The positive control of the test above: the same queue, without the caller's ending, delivers it once.</summary>
    [Fact]
    public async Task Reconnected_ShouldBeDeliveredOnce_WhenTheLostHandlerReleasesTheQueueAndNobodyEndsTheConnection()
    {
        var run = await HoldLostUntilReconnectedIsQueuedAsync();

        run.Gate.Release();
        await run.Connection.PendingNotifications.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var calls = Volatile.Read(ref run.ReconnectedCalls[0]);
        await run.Connection.DisposeAsync().AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        await run.StopPeersAsync();

        calls.Should().Be(1, "the queued Reconnected reaches its handler once the Lost handler before it returns");
    }

    private sealed record HeldQueueRun(
        AmiConnection Connection,
        SignalingLogger<AmiConnection> Logger,
        ThreadHold Gate,
        int[] ReconnectedCalls,
        CancellationTokenSource PeerCts,
        Task Serving)
    {
        public async Task StopPeersAsync()
        {
            await PeerCts.CancelAsync();
            await Serving;
            PeerCts.Dispose();
            Gate.Free();
        }
    }

    /// <summary>
    /// Connects, holds the <see cref="AmiConnection.Lost"/> handler of a loss on a gate, and returns once the reconnect
    /// that follows has queued its <see cref="AmiConnection.Reconnected"/> behind it.
    /// </summary>
    /// <remarks>
    /// The held <c>Lost</c> is named by <see cref="Task.CurrentId"/> inside its handler: <c>AmiConnection</c>'s
    /// <c>NotifyLocked</c> runs each notification directly as its own <c>ContinueWith</c> task on the queue's tail, so
    /// that id is the tail the reconnect loop moves past when it queues <c>Reconnected</c>. A handler that runs on no
    /// task fails the test here instead of letting the wait return at once. The logger keeps Debug lines, so a test can
    /// tell a <c>Reconnected</c> dropped at delivery from one the loop never queued.
    /// </remarks>
    private static async Task<HeldQueueRun> HoldLostUntilReconnectedIsQueuedAsync()
    {
        var peerCts = new CancellationTokenSource(Bound * 3);
        var sockets = new PipedSocketFactory();
        var serving = ServeEverySocketAsync(sockets, peerCts.Token);
        var logger = new SignalingLogger<AmiConnection> { MinimumLevel = LogLevel.Debug };
        var connection = new AmiConnection(Options.Create(new AmiConnectionOptions
        {
            Hostname = "localhost",
            Username = "admin",
            Password = "secret",
            ConnectionTimeout = PipedSocketFactory.ConnectLimit,
            DefaultResponseTimeout = PipedSocketFactory.ConnectLimit,
            EnableHeartbeat = false,
            AutoReconnect = true,
            ReconnectInitialDelay = TimeSpan.FromMilliseconds(20),
            ReconnectMaxDelay = TimeSpan.FromMilliseconds(20),
        }), sockets, logger);
        var gate = new ThreadHold();
        var reconnectedCalls = new int[1];
        var lostNotification = NotAQueueTask;
        connection.Lost += _ =>
        {
            // The queue runs each notification as its own task, so the id current here is the held Lost's place in it.
            // The queue logs and swallows a handler's throw, so a Lost on no task is recorded and failed on below.
            Volatile.Write(ref lostNotification, Task.CurrentId ?? NotAQueueTask);
            gate.Hold(Timeout.InfiniteTimeSpan);
        };
        connection.Reconnected += () => Interlocked.Increment(ref reconnectedCalls[0]);
        await connection.ConnectAsync().AsTask().WaitAsync(Bound);

        sockets.Created[0].CloseFromPeer();
        await gate.Held.WaitAsync(Bound);
        var lost = Volatile.Read(ref lostNotification);
        if (lost == NotAQueueTask)
            throw new InvalidOperationException("Lost ran outside a queue task, so the queue's tail cannot name it");

        await TailMovedPastAsync(connection, lost).WaitAsync(Bound);

        return new HeldQueueRun(connection, logger, gate, reconnectedCalls, peerCts, serving);
    }

    /// <summary>Completes once the notification queue's tail is no longer the notification with id <paramref name="lost"/>.</summary>
    /// <remarks>
    /// The held <c>Lost</c> is named by the id its own handler read, not by a read of the tail once the handler is
    /// known to run: the reconnect loop does not wait for that handler, so on a loaded runner it can queue
    /// <c>Reconnected</c> before the test reads the tail, the read is already the last tail, and a wait for it to move
    /// never ends.
    /// </remarks>
    private static async Task TailMovedPastAsync(AmiConnection connection, int lost)
    {
        while (connection.PendingNotifications.Id == lost)
            await Task.Delay(5); // fence-allow: LOOP-DRIVER — PendingNotifications exposes the queue's tail but no signal when it moves
    }

    /// <summary>Logs in every socket the connection creates and answers its Pings, until <paramref name="ct"/> is cancelled.</summary>
    private static async Task ServeEverySocketAsync(PipedSocketFactory sockets, CancellationToken ct)
    {
        var peers = new List<Task>();
        try
        {
            while (true)
            {
                var peer = await sockets.NextAsync(ct);
                peers.Add(Task.Run(() => ServeAsync(peer, ct), CancellationToken.None));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The test is over.
        }

        await Task.WhenAll(peers);
    }

    private static async Task ServeAsync(PipedSocket peer, CancellationToken ct)
    {
        try
        {
            await peer.CompleteLoginAsync(ct);
            await peer.AnswerPingsAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The test is over.
        }
        catch (InvalidOperationException)
        {
            // The connection closed this socket before the login finished.
        }
    }

    private static async Task<bool> CompletesWithinBoundAsync(Task task)
    {
        try
        {
            await task.WaitAsync(Bound);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
