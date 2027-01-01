using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reflection;
using Verbara.Sdk.Ari.Tests.TestSupport;
using System.Threading.Channels;
using Verbara.Sdk.Ari.Outbound;
using Verbara.Sdk.Ari.Tests.Client;
using Verbara.Sdk.TestInfrastructure.WebSocket;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ari.Tests.Outbound;

public sealed class AriOutboundClosingTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    // A completion callback that joins a stop or a disposal blocks the thread publishing that completion, and a
    // regression whose join waits for that same publisher never returns. Completion is published only after the
    // close ended, so a working join has nothing left to wait for on the wire; the bound is the suite's hang
    // detector, which lets such a regression end and run its cleanup, not a deadline a loaded machine must beat.
    // It has its own bound, strictly below half of Limit, for two reasons: the test's outer WaitAsync(Limit) on the
    // same close must still be pending when a regressed join gives up, so the test fails on its named assertion
    // instead of a bare TimeoutException; and a nested callback joins twice on one stack (2 x JoinLimit), which
    // must also end inside that outer Limit.
    private static readonly TimeSpan JoinLimit = TimeSpan.FromSeconds(3);
    private static bool JoinsWithinCallback(Task join) => join.Wait(JoinLimit);
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldSendOneCloseToEveryConnection_WhenTokenIsLiveOrCancelled(bool cancelled)
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        var peers = new List<ClientWebSocket>();
        try
        {
            for (var i = 0; i < 3; i++) peers.Add(await rig.ConnectAsync());
            var reads = peers.Select(ReadAndAnswerAsync).ToArray();
            using var stop = new CancellationTokenSource();
            if (cancelled) stop.Cancel();
            await rig.Listener.StopAsync(stop.Token).AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
            var results = await Task.WhenAll(reads).WaitAsync(Limit, TestContext.Current.CancellationToken);
            results.Should().OnlyContain(sawClose => sawClose, "every peer must see the listener's close before TCP ends");
            rig.Listener.ActiveConnectionCount.Should().Be(0);
        }
        finally { DisposeAll(peers); }
    }
    [Fact]
    public async Task StopAsync_ShouldReturnWithinOneBound_WhenTenPeersNeverAnswer()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        var peers = new List<ClientWebSocket>();
        try
        {
            for (var i = 0; i < 10; i++) peers.Add(await rig.ConnectAsync());
            await rig.Listener.StopAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);
            rig.Listener.ActiveConnectionCount.Should().Be(0);
        }
        finally { DisposeAll(peers); }
    }
    [Fact]
    public async Task StopAsync_ShouldReleaseTenMutePeersAtOneSecond_WhenTheSharedDeadlineExpires()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock: clock);
        await rig.StartAsync();
        var peers = new List<ClientWebSocket>();
        try
        {
            for (var i = 0; i < 10; i++) peers.Add(await rig.ConnectAsync());
            var reads = peers.Select(ReadCloseAsync).ToArray();
            var stop = rig.Listener.StopAsync(TestContext.Current.CancellationToken).AsTask();
            var received = await Task.WhenAll(reads).WaitAsync(Limit, TestContext.Current.CancellationToken);
            received.Should().OnlyContain(sawClose => sawClose, "all ten peers receive the close before the shared deadline");
            var timer = await clock.TimersCreated.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
            output.WriteLine($"peersObserved={received.Count(sawClose => sawClose)}; sharedDeadline={timer.DueTime}");
            clock.Advance(TimeSpan.FromMilliseconds(999));
            stop.IsCompleted.Should().BeFalse("mute peers keep the shared stop pending immediately before one second");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await stop.WaitAsync(Limit, TestContext.Current.CancellationToken);
            rig.Listener.ActiveConnectionCount.Should().Be(0, "one shared second releases all ten mute peers");
            timer.DueTime.Should().Be(TimeSpan.FromSeconds(1), "the measured stop bound is one second, not the five-second default");
        }
        finally { DisposeAll(peers); }
    }
    [Fact]
    public async Task StopAsync_ShouldUseItsSharedDeadline_WhenAnApplicationCloseIsAlreadyPending()
    {
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock: clock);
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        rig.Last!.TimeProvider = new FakeTimeProvider();
        var read = ReadCloseAsync(peer);
        var ownClose = rig.Last.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
        (await read.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the application's common close already sent its frame");
        var stop = rig.Listener.StopAsync(TestContext.Current.CancellationToken).AsTask();
        try
        {
            await clock.TimersCreated.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(1));
            await stop.WaitAsync(Limit, TestContext.Current.CancellationToken);
            ownClose.IsCompleted.Should().BeTrue("the stop joins and ends the same close attempt at its earlier shared deadline");
            rig.Listener.ActiveConnectionCount.Should().Be(0);
        }
        finally
        {
            peer.Abort();
            await Task.WhenAll(ownClose, stop).WaitAsync(Limit, TestContext.Current.CancellationToken);
        }
    }
    [Fact]
    public async Task StopAsync_ShouldJoinThePendingClose_WhenStoppedAgainAndDisposed()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        var read = ReadCloseAsync(peer);
        var first = rig.Listener.StopAsync(TestContext.Current.CancellationToken).AsTask();
        (await read.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the first stop has started its close");
        var repeated = rig.Listener.StopAsync(TestContext.Current.CancellationToken).AsTask();
        var dispose = rig.Listener.DisposeAsync().AsTask();
        try
        {
            repeated.IsCompleted.Should().BeFalse("a repeated stop joins the pending common close");
            dispose.IsCompleted.Should().BeFalse("listener disposal cannot release the source before that close ends");
            await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "answer", CancellationToken.None);
            await Task.WhenAll(first, repeated, dispose).WaitAsync(Limit, TestContext.Current.CancellationToken);
        }
        finally
        {
            peer.Abort();
            await Task.WhenAll(first, repeated, dispose).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_ShouldPermitReentrantDisposal_WhenAnObserverCompletes(bool listenerStop)
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        var connection = rig.Last!;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? reentrantDispose = null;
        var disposedInCallback = false;
        var completions = 0;
        using var subscription = connection.Events.Subscribe(_ => { }, () =>
        {
            Interlocked.Increment(ref completions);
            reentrantDispose = connection.DisposeAsync().AsTask();
            disposedInCallback = JoinsWithinCallback(reentrantDispose);
            completed.TrySetResult();
        });
        var answer = ReadAndAnswerAsync(peer);
        var close = listenerStop ? rig.Listener.StopAsync(TestContext.Current.CancellationToken).AsTask() : connection.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
        await completed.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await close.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await reentrantDispose!.WaitAsync(Limit, TestContext.Current.CancellationToken);
        using (new AssertionScope())
        {
            (await answer.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the peer answered the actual normal close before completion");
            disposedInCallback.Should().BeTrue("completion disposal must not wait for the task invoking that same callback");
            completions.Should().Be(1, "the common close notifies completion exactly once");
        }
    }
    [Fact]
    public async Task DisconnectAsync_ShouldNotifyExactlyOnce_WhenDisposalOverlapsCompletionPublication()
    {
        using var releasePump = new ManualResetEventSlim();
        await using var rig = new Rig(beforeClosed: () =>
        {
            if (!releasePump.Wait(Limit)) throw new TimeoutException("Pump release was not signalled.");
        });
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        var connection = rig.Last!;
        var completions = 0;
        var hookCalls = 0;
        var independentDisposalJoinedPublication = false;
        Task? competingDispose = null;
        using var subscription = connection.Events.Subscribe(_ => { }, () => Interlocked.Increment(ref completions));
        connection.CompletionStarting = () =>
        {
            Interlocked.Increment(ref hookCalls);
            // Do not inherit the publishing callback's execution context: this is another caller.
            using (ExecutionContext.SuppressFlow())
                competingDispose = Task.Run(() => connection.DisposeAsync().AsTask());
            var disposedBeforePublication = competingDispose.Wait(TimeSpan.FromSeconds(1));
            independentDisposalJoinedPublication = !disposedBeforePublication;
            output.WriteLine($"hookCalls={hookCalls}; competingDispose={disposedBeforePublication}; completions={completions}");
        };
        var read = ReadCloseAsync(peer);
        var disconnect = connection.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
        try
        {
            (await read.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the peer observes the actual connection close");
            await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "answer", CancellationToken.None);
            await disconnect.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await competingDispose!.WaitAsync(Limit, TestContext.Current.CancellationToken);
            hookCalls.Should().Be(1, "the test reaches the gap after claiming completion and before publishing it");
            independentDisposalJoinedPublication.Should().BeTrue("an independent caller waits until the target publication finishes");
            completions.Should().Be(1, "concurrent disposal must not suppress the common close's completion");
        }
        finally
        {
            releasePump.Set();
            peer.Abort();
            await disconnect.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldCompleteReentrantStop_WhenACompletionObserverStopsTheListener(bool listenerStop)
    {
        using var releasePump = new ManualResetEventSlim();
        await using var rig = new Rig(beforeClosed: () =>
        {
            if (!releasePump.Wait(Limit)) throw new TimeoutException("Pump release was not signalled.");
        });
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedInCallback = false;
        using var subscription = rig.Last!.Events.Subscribe(_ => { }, () =>
        {
            stoppedInCallback = JoinsWithinCallback(rig.Listener.StopAsync().AsTask());
            notified.TrySetResult();
        });
        var read = ReadCloseAsync(peer);
        var stop = listenerStop ? rig.Listener.StopAsync(TestContext.Current.CancellationToken).AsTask() : rig.Last.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
        try
        {
            (await read.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the peer observes the stop's actual close");
            await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "answer", CancellationToken.None);
            await notified.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await stop.WaitAsync(Limit, TestContext.Current.CancellationToken);
            stoppedInCallback.Should().BeTrue("completion must not synchronously wait for the stop awaiting that callback");
        }
        finally
        {
            releasePump.Set();
            peer.Abort();
            await stop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StopAsync_ShouldCompleteInsideTheObserver_WhenThePublishingConnectionIsStillTracked(bool disposeListener, bool stopAlreadyStarted)
    {
        var releasePump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new Rig();
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        var pumpParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackJoining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Listener.ReadEndedBeforeUntracking = () =>
        {
            pumpParked.TrySetResult();
            return releasePump.Task;
        };
        var stoppedInCallback = false;
        var trackedAtCallback = 0;
        Task? callbackStop = null;
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Listener.StopStarting = () =>
        {
            stopParked.TrySetResult();
            return releaseStop.Task;
        };
        using var subscription = rig.Last!.Events.Subscribe(_ => { }, () =>
        {
            trackedAtCallback = rig.Listener.ActiveConnectionCount;
            output.WriteLine($"dispose={disposeListener}; cached={stopAlreadyStarted}; publishing={rig.Last.IsPublishingOnCurrentContext}; context={SynchronizationContext.Current?.GetType().Name}");
            callbackStop = disposeListener ? rig.Listener.DisposeAsync().AsTask() : rig.Listener.StopAsync().AsTask();
            callbackJoining.TrySetResult();
            // The join was chosen while the snapshot was absent. Release on an independent
            // worker here so the test's own continuation cannot gate the callback's return.
            releaseStop.TrySetResult();
            stoppedInCallback = JoinsWithinCallback(callbackStop);
            var transport = (TaskCompletionSource)typeof(AriOutboundListener).GetField("_stopTransportEnded", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Listener)!;
            output.WriteLine($"callbackStop={callbackStop.Status}; transport={transport.Task.Status}; callbackReturned={stoppedInCallback}");
            callbackEnded.TrySetResult();
        });
        var read = ReadCloseAsync(peer);
        var disconnect = rig.Last.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
        Task? firstStop = null;
        try
        {
            (await read.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the peer receives the application's actual close frame");
            if (stopAlreadyStarted)
            {
                firstStop = rig.Listener.StopAsync(TestContext.Current.CancellationToken).AsTask();
                await stopParked.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
            }
            await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "answer", CancellationToken.None);
            await pumpParked.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await callbackJoining.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
            releaseStop.TrySetResult();
            await callbackEnded.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await disconnect.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await callbackStop!.WaitAsync(Limit, TestContext.Current.CancellationToken);
            if (firstStop is not null) await firstStop.WaitAsync(Limit, TestContext.Current.CancellationToken);
            using (new AssertionScope())
            {
                trackedAtCallback.Should().Be(1, "the publishing connection must still belong to the listener's stop snapshot");
                stoppedInCallback.Should().BeTrue("first stop, first disposal and pre-snapshot joins must not wait for their own publisher");
                rig.Listener.ActiveConnectionCount.Should().Be(0, "transport cleanup finishes before the callback's stop returns");
            }
        }
        finally
        {
            releaseStop.TrySetResult();
            releasePump.TrySetResult();
            peer.Abort();
            await disconnect.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }
    [Fact]
    public async Task StopAsync_ShouldFinishCleanup_WhenACompletionObserverThrows()
    {
        using var releasePump = new ManualResetEventSlim();
        var rig = new Rig(beforeClosed: () =>
        {
            if (!releasePump.Wait(Limit)) throw new TimeoutException("Pump release was not signalled.");
        });
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        var source = (CancellationTokenSource)typeof(AriOutboundListener).GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Listener)!;
        using var subscription = rig.Last!.Events.Subscribe(_ => { }, () => throw new InvalidOperationException("completion observer failure"));
        var read = ReadCloseAsync(peer);
        var stop = rig.Listener.StopAsync(TestContext.Current.CancellationToken).AsTask();
        try
        {
            (await read.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the peer observes the stop's actual close");
            await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "answer", CancellationToken.None);
            var fault = await Record.ExceptionAsync(() => stop.WaitAsync(Limit, TestContext.Current.CancellationToken));
            using (new AssertionScope())
            {
                fault.Should().BeNull("a completion observer must not prevent listener shutdown cleanup");
                source.IsCancellationRequested.Should().BeTrue("stop must cancel pending handshakes even when an observer throws");
                rig.Listener.ActiveConnectionCount.Should().Be(0);
            }
        }
        finally
        {
            releasePump.Set();
            peer.Abort();
            await source.CancelAsync();
            _ = await Record.ExceptionAsync(() => rig.DisposeAsync().AsTask());
        }
    }
    [Fact]
    public async Task DisconnectAsync_ShouldLogClosedWithoutIdleTimeout_WhenItsOwnBoundExpires()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        var connection = rig.Last!;
        var clock = new FakeTimeProvider();
        connection.TimeProvider = clock;
        var read = ReadCloseAsync(peer);
        var disconnect = connection.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
        (await read.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the connection's own close went out");
        await clock.TimersCreated.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(5));
        await disconnect.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await rig.Log.Closed.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        using (new AssertionScope())
        {
            rig.Log.Entries.Should().NotContain(e => e.Id.Name == "IdleTimeout", "the close bound, not idle, ended the read");
            rig.Log.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
        }
    }
    [Fact]
    public async Task Pump_ShouldLogIdleTimeout_WhenItExpiresInTheMiddleOfAMessage()
    {
        using var beforePump = new ManualResetEventSlim();
        // The idle deadline runs on a manual clock, so it cannot expire before the pump reads the first fragment.
        var idle = TimeSpan.FromMilliseconds(100);
        var idleClock = new FakeTimeProvider();
        await using var rig = new Rig(idle, _ =>
        {
            if (!beforePump.Wait(Limit)) throw new TimeoutException("The first fragment was not queued before the read pump started.");
        }, idleClock: idleClock);
        using var hook = new WebSocketReceiveHook();
        hook.Arm(() => { });
        await hook.Watch(() => rig.StartAsync());
        try
        {
            using var peer = await rig.ConnectAsync();
            // The accepted observer still holds the pump: its idle source does not exist yet.
            await peer.SendAsync("{"u8.ToArray().AsMemory(), WebSocketMessageType.Text, false, CancellationToken.None);
            beforePump.Set();
            await hook.Fired.WaitAsync(Limit, TestContext.Current.CancellationToken);
            // The first fragment was read under the message's deadline; expire it before the rest arrives.
            idleClock.Advance(idle);
            await rig.Log.Closed.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
            rig.Log.Entries.Should().Contain(e => e.Id.Name == "IdleTimeout");
            rig.Log.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
        }
        finally
        {
            beforePump.Set();
        }
    }
    [Fact]
    public async Task Pump_ShouldLogIdleTimeout_WhenItFiresWhileAFragmentIsReturning()
    {
        await using var rig = new Rig();
        using var hook = new WebSocketReceiveHook();
        await hook.Watch(() => rig.StartAsync());
        using var peer = await rig.ConnectAsync();
        hook.Arm(() => IdleDeadlineOf(rig.Last!).Cancel());
        await peer.SendAsync("{"u8.ToArray().AsMemory(), WebSocketMessageType.Text, false, CancellationToken.None);
        await hook.Fired.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await rig.Log.Closed.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        foreach (var entry in rig.Log.Entries) output.WriteLine($"{entry.Id.Name}: {entry.Level}; {entry.Exception}; {entry.Message}");
        AssertOneIdleTimeoutNamingItsBound(rig);
    }
    [Fact]
    public async Task Pump_ShouldLogIdleTimeout_WhenItFiresWhileTheFinalFragmentIsReturning()
    {
        await using var rig = new Rig();
        using var hook = new WebSocketReceiveHook();
        await hook.Watch(() => rig.StartAsync());
        using var peer = await rig.ConnectAsync();
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = rig.Last!.Events.Subscribe(_ => delivered.TrySetResult());
        hook.Arm(() => IdleDeadlineOf(rig.Last!).Cancel());
        await peer.SendAsync("{\"type\":\"StasisStart\",\"application\":\"app\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, CancellationToken.None);
        await hook.Fired.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await rig.Log.Closed.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        foreach (var entry in rig.Log.Entries) output.WriteLine($"{entry.Id.Name}: {entry.Level}; {entry.Exception}; {entry.Message}");
        delivered.Task.IsCompletedSuccessfully.Should().BeTrue("the message whose last fragment the read returned is the consumer's");
        AssertOneIdleTimeoutNamingItsBound(rig);
    }
    private static CancellationTokenSource IdleDeadlineOf(AriOutboundConnection connection) =>
        (CancellationTokenSource)typeof(AriOutboundConnection).GetField("_idleDeadline", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
    private static void AssertOneIdleTimeoutNamingItsBound(Rig rig)
    {
        var idle = rig.Log.Entries.Where(e => e.Id.Name == "IdleTimeout").ToArray();
        using (new AssertionScope())
        {
            rig.Log.Entries.Should().NotContain(e => e.Level == LogLevel.Error, "the idle bound, not the transport, ended the read");
            idle.Should().ContainSingle("the idle bound fired inside the read and ended the connection once");
            idle.Should().OnlyContain(e => e.Level == LogLevel.Warning);
            idle.SelectMany(e => e.State ?? []).Should().ContainSingle(kv => kv.Key == "IdleTimeout")
                .Which.Value.Should().Be(Rig.DefaultIdle, "the line names the configured bound");
        }
    }
    [Fact]
    public async Task Pump_ShouldNotLogError_WhenStopLandsInsideAPartialRead()
    {
        await using var rig = new Rig();
        using var hook = new WebSocketReceiveHook();
        await hook.Watch(() => rig.StartAsync());
        using var peer = await rig.ConnectAsync();
        Task? stop = null;
        hook.Arm(() =>
        {
            // Deliver the listener's own stop signal synchronously while this read still returns.
            // StopAsync's CancelAsync schedules callbacks; merely starting it can miss this wall.
            var source = (CancellationTokenSource)typeof(AriOutboundListener).GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Listener)!;
            var socket = (WebSocket)typeof(AriOutboundConnection).GetField("_webSocket", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Last)!;
            output.WriteLine($"partial callback before: socket={socket.State}; stopRequested={source.IsCancellationRequested}; sentCount=1; sentEndOfMessage=false");
            source.Cancel();
            output.WriteLine($"partial callback after: socket={socket.State}; stopRequested={source.IsCancellationRequested}");
            stop = rig.Listener.StopAsync().AsTask();
        });
        await peer.SendAsync("{"u8.ToArray().AsMemory(), WebSocketMessageType.Text, false, CancellationToken.None);
        await hook.Fired.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await stop!.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await rig.Log.Closed.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        output.WriteLine($"hookFired={hook.Fired.IsCompletedSuccessfully}; receivesStartedAfterwards={hook.ReceivesStartedAfterwards}");
        foreach (var entry in rig.Log.Entries) output.WriteLine($"{entry.Id.Name}: {entry.Level}; {entry.Exception}; {entry.Message}");
        rig.Log.Entries.Should().NotContain(e => e.Level == LogLevel.Error, "stop caused the aborted socket's next slice to fail");
    }
    [Fact]
    public async Task Pump_ShouldLogError_WhenTheTransportDiesWithoutAStop()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        peer.Abort();
        await rig.Log.Closed.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        rig.Log.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Id.Name == "ConnectionError", "a real unrequested transport failure is an Error");
        foreach (var entry in rig.Log.Entries) output.WriteLine($"{entry.Id.Name}: {entry.Level}; {entry.Exception}; {entry.Message}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_ShouldKeepReadingUntilTheDelayedAnswer_WhenEventsArrive(bool listenerStop)
    {
        // Both close bounds run on a clock that never moves, so a stalled machine cannot end the close before the event.
        var clock = new FakeTimeProvider();
        await using var rig = new Rig(clock: clock);
        using var nextRead = new ReceiveStartSignal();
        await nextRead.Watch(() => rig.StartAsync());
        using var peer = await rig.ConnectAsync();
        rig.Last!.TimeProvider = clock;
        await nextRead.Started.WaitAsync(Limit, TestContext.Current.CancellationToken);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = rig.Last.Events.Subscribe(_ => delivered.TrySetResult());
        nextRead.Arm();
        var peerRead = ReadCloseAsync(peer);
        var close = listenerStop ? rig.Listener.StopAsync(TestContext.Current.CancellationToken).AsTask() : rig.Last.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
        (await peerRead.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the common close starts with a frame");
        await peer.SendAsync("{\"type\":\"StasisStart\",\"application\":\"app\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, CancellationToken.None);
        await delivered.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await Task.WhenAny(nextRead.Started, rig.Log.Closed.Task).WaitAsync(Limit, TestContext.Current.CancellationToken);
        rig.Log.Closed.Task.IsCompleted.Should().BeFalse("the pump must start the next read rather than dispose a close-sent socket");
        close.IsCompleted.Should().BeFalse("an event must not dispose the socket beneath a pending close");
        await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "delayed answer", CancellationToken.None);
        await close.WaitAsync(Limit, TestContext.Current.CancellationToken);
        peer.State.Should().Be(WebSocketState.Closed);
        rig.Log.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }
    [Fact]
    public async Task DisconnectAsync_ShouldPreserveTheCloseAttempt_WhenAnAlreadyArmedIdleDeadlineExpires()
    {
        // The idle deadline runs on a manual clock that only this test moves, so the close starts before it
        // expires however long the connect takes on a loaded machine.
        var idle = TimeSpan.FromMilliseconds(100);
        var idleClock = new FakeTimeProvider();
        await using var rig = new Rig(idle, idleClock: idleClock);
        using var firstRead = new ReceiveStartSignal();
        await firstRead.Watch(() => rig.StartAsync());
        using var peer = await rig.ConnectAsync();
        // The pump publishes its deadline before its first receive starts: the deadline is armed and the connection holds it.
        await firstRead.Started.WaitAsync(Limit, TestContext.Current.CancellationToken);
        var deadline = await idleClock.TimersCreated.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
        deadline.DueTime.Should().Be(idle, "the pump arms the configured idle deadline");
        var read = ReadCloseAsync(peer);
        var close = rig.Last!.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
        (await read.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the close starts before the existing idle deadline");
        // The close disarmed the deadline before its frame went out; read before the clock moves, since firing clears it too.
        deadline.DueAt.Should().BeNull("the close disarms the idle deadline that was already armed");
        // Pass the configured old idle deadline after observing the close frame.
        idleClock.Advance(idle);
        using (new AssertionScope())
        {
            close.IsCompleted.Should().BeFalse("the already-armed idle deadline cannot end the common close before its answer or close bound");
            rig.Log.Entries.Should().NotContain(e => e.Id.Name == "IdleTimeout", "the connection is now in its close handshake");
        }
        await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "answer after old idle deadline", CancellationToken.None);
        await close.WaitAsync(Limit, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_ShouldPreserveOuterPublicationOwnership_WhenCompletionCallbacksNest(bool stopOuterListener)
    {
        var releasePumps = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var outerRig = new Rig();
        await using var innerRig = new Rig();
        await outerRig.StartAsync();
        await innerRig.StartAsync();
        using var outerPeer = await outerRig.ConnectAsync();
        using var innerPeer = await innerRig.ConnectAsync();
        var outer = outerRig.Last!;
        var inner = innerRig.Last!;
        var parked = 0;
        var bothParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task ParkPump()
        {
            if (Interlocked.Increment(ref parked) == 2) bothParked.TrySetResult();
            return releasePumps.Task;
        }
        outerRig.Listener.ReadEndedBeforeUntracking = ParkPump;
        innerRig.Listener.ReadEndedBeforeUntracking = ParkPump;
        var innerReturned = false;
        var outerReturned = false;
        var completions = 0;
        Task? nestedOuter = null;
        using var outerSubscription = outer.Events.Subscribe(_ => { }, () =>
        {
            Interlocked.Increment(ref completions);
            outerReturned = JoinsWithinCallback(inner.DisposeAsync().AsTask());
        });
        using var innerSubscription = inner.Events.Subscribe(_ => { }, () =>
        {
            Interlocked.Increment(ref completions);
            nestedOuter = stopOuterListener ? outerRig.Listener.StopAsync().AsTask() : outer.DisposeAsync().AsTask();
            innerReturned = JoinsWithinCallback(nestedOuter);
        });
        var outerAnswer = ReadAndAnswerAsync(outerPeer);
        var innerAnswer = ReadAndAnswerAsync(innerPeer);
        var outerClose = outer.CloseForStopAsync(CancellationToken.None, CancellationToken.None);
        var innerClose = inner.CloseForStopAsync(CancellationToken.None, CancellationToken.None);
        try
        {
            (await outerAnswer.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the outer peer observes and answers its actual close");
            (await innerAnswer.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the inner peer observes and answers its actual close");
            await Task.WhenAll(outerClose, innerClose, bothParked.Task).WaitAsync(Limit, TestContext.Current.CancellationToken);
            // A dedicated independent worker keeps this regression separate from synchronization-context startup.
            await Task.Factory.StartNew(() => outer.DisconnectAsync().AsTask().GetAwaiter().GetResult(),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(Limit, TestContext.Current.CancellationToken);
            await nestedOuter!.WaitAsync(Limit, TestContext.Current.CancellationToken);
            using (new AssertionScope())
            {
                innerReturned.Should().BeTrue("nested completion must still recognize the outer publisher on the same synchronous stack");
                outerReturned.Should().BeTrue("the inner connection disposal returns before the outer observer returns");
                completions.Should().Be(2, "each real connection completes exactly once");
            }
        }
        finally
        {
            releasePumps.TrySetResult();
            outerPeer.Abort();
            innerPeer.Abort();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldProgressOffTheCallingContext_WhenACompletionObserverStopsSynchronously(bool disposeListener)
    {
        var releasePump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new Rig();
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        rig.Listener.ReadEndedBeforeUntracking = () =>
        {
            parked.TrySetResult();
            return releasePump.Task;
        };
        var stoppedInCallback = false;
        var contextInCallback = false;
        Task? callbackStop = null;
        using var context = new SingleThreadTestContext();
        using var subscription = rig.Last!.Events.Subscribe(_ => { }, () =>
        {
            contextInCallback = ReferenceEquals(SynchronizationContext.Current, context);
            callbackStop = disposeListener ? rig.Listener.DisposeAsync().AsTask() : rig.Listener.StopAsync().AsTask();
            stoppedInCallback = JoinsWithinCallback(callbackStop);
        });
        var peerClose = peer.CloseAsync(WebSocketCloseStatus.NormalClosure, "peer ends first", CancellationToken.None);
        try
        {
            await peerClose.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await parked.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await Task.Factory.StartNew(() => context.Run(() => rig.Last.DisconnectAsync().AsTask(), () => callbackStop),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(Limit, TestContext.Current.CancellationToken);
            using (new AssertionScope())
            {
                contextInCallback.Should().BeTrue("completion runs synchronously on the actual single-thread caller context");
                stoppedInCallback.Should().BeTrue("listener startup and disposal must progress while the completion callback blocks that context");
                rig.Listener.ActiveConnectionCount.Should().Be(0);
            }
        }
        finally
        {
            releasePump.TrySetResult();
            peer.Abort();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_ShouldFinishParallelCallbacks_WhenObserversEndEachOthersConnections(bool stopOtherListener)
    {
        var releasePumps = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var firstRig = new Rig();
        await using var secondRig = new Rig();
        await firstRig.StartAsync();
        await secondRig.StartAsync();
        using var firstPeer = await firstRig.ConnectAsync();
        using var secondPeer = await secondRig.ConnectAsync();
        var first = firstRig.Last!;
        var second = secondRig.Last!;
        var parked = 0;
        var bothParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task ParkPump()
        {
            if (Interlocked.Increment(ref parked) == 2) bothParked.TrySetResult();
            return releasePumps.Task;
        }
        firstRig.Listener.ReadEndedBeforeUntracking = ParkPump;
        secondRig.Listener.ReadEndedBeforeUntracking = ParkPump;
        using var callbacks = new Barrier(2);
        var firstReturned = false;
        var secondReturned = false;
        var firstRendezvous = false;
        var secondRendezvous = false;
        var completions = 0;
        Task? firstJoin = null;
        Task? secondJoin = null;
        using var firstSubscription = first.Events.Subscribe(_ => { }, () =>
        {
            Interlocked.Increment(ref completions);
            firstRendezvous = callbacks.SignalAndWait(Limit);
            firstJoin = stopOtherListener ? secondRig.Listener.StopAsync().AsTask() : second.DisposeAsync().AsTask();
            firstReturned = JoinsWithinCallback(firstJoin);
        });
        using var secondSubscription = second.Events.Subscribe(_ => { }, () =>
        {
            Interlocked.Increment(ref completions);
            secondRendezvous = callbacks.SignalAndWait(Limit);
            secondJoin = stopOtherListener ? firstRig.Listener.StopAsync().AsTask() : first.DisposeAsync().AsTask();
            secondReturned = JoinsWithinCallback(secondJoin);
        });
        var firstAnswer = ReadAndAnswerAsync(firstPeer);
        var secondAnswer = ReadAndAnswerAsync(secondPeer);
        var firstClose = first.CloseForStopAsync(CancellationToken.None, CancellationToken.None);
        var secondClose = second.CloseForStopAsync(CancellationToken.None, CancellationToken.None);
        try
        {
            (await firstAnswer.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the first peer observes and answers its actual close");
            (await secondAnswer.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the second peer observes and answers its actual close");
            await Task.WhenAll(firstClose, secondClose, bothParked.Task).WaitAsync(Limit, TestContext.Current.CancellationToken);
            var firstPublication = Task.Factory.StartNew(() => first.DisconnectAsync().AsTask().GetAwaiter().GetResult(),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var secondPublication = Task.Factory.StartNew(() => second.DisconnectAsync().AsTask().GetAwaiter().GetResult(),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await Task.WhenAll(firstPublication, secondPublication).WaitAsync(Limit, TestContext.Current.CancellationToken);
            await Task.WhenAll(firstJoin!, secondJoin!).WaitAsync(Limit, TestContext.Current.CancellationToken);
            using (new AssertionScope())
            {
                firstRendezvous.Should().BeTrue("both completion publishers reach their callbacks on different workers");
                secondRendezvous.Should().BeTrue();
                firstReturned.Should().BeTrue("completion callbacks must not mutually join the other publisher");
                secondReturned.Should().BeTrue("completion callbacks must not mutually join the other publisher");
                completions.Should().Be(2, "both real connections publish exactly one completion");
            }
        }
        finally
        {
            releasePumps.TrySetResult();
            firstPeer.Abort();
            secondPeer.Abort();
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldDeferSubjectRelease_WhenAnotherCompletionCallbackDisposesThePublisher()
    {
        var releasePumps = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var firstRig = new Rig();
        await using var secondRig = new Rig();
        await firstRig.StartAsync();
        await secondRig.StartAsync();
        using var firstPeer = await firstRig.ConnectAsync();
        using var secondPeer = await secondRig.ConnectAsync();
        var first = firstRig.Last!;
        var second = secondRig.Last!;
        var parked = 0;
        var bothParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task ParkPump()
        {
            if (Interlocked.Increment(ref parked) == 2) bothParked.TrySetResult();
            return releasePumps.Task;
        }
        firstRig.Listener.ReadEndedBeforeUntracking = ParkPump;
        secondRig.Listener.ReadEndedBeforeUntracking = ParkPump;
        var releasePublication = new ThreadHold();
        second.CompletionStarting = () =>
        {
            if (!releasePublication.Hold(Limit)) throw new TimeoutException("The target publisher was not released.");
        };
        var secondCompletions = 0;
        var disposedInCallback = false;
        using var secondSubscription = second.Events.Subscribe(_ => { }, () => Interlocked.Increment(ref secondCompletions));
        using var firstSubscription = first.Events.Subscribe(_ => { }, () =>
            disposedInCallback = JoinsWithinCallback(second.DisposeAsync().AsTask()));
        var firstAnswer = ReadAndAnswerAsync(firstPeer);
        var secondAnswer = ReadAndAnswerAsync(secondPeer);
        var firstClose = first.CloseForStopAsync(CancellationToken.None, CancellationToken.None);
        var secondClose = second.CloseForStopAsync(CancellationToken.None, CancellationToken.None);
        Task? secondPublication = null;
        try
        {
            (await firstAnswer.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue();
            (await secondAnswer.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue();
            await Task.WhenAll(firstClose, secondClose, bothParked.Task).WaitAsync(Limit, TestContext.Current.CancellationToken);
            secondPublication = Task.Factory.StartNew(() => second.DisconnectAsync().AsTask().GetAwaiter().GetResult(),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await releasePublication.Held.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await Task.Factory.StartNew(() => first.DisconnectAsync().AsTask().GetAwaiter().GetResult(),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(Limit, TestContext.Current.CancellationToken);
            var subjectFault = Record.Exception(() => second.Events.Subscribe(_ => { }).Dispose());
            releasePublication.Release();
            await secondPublication.WaitAsync(Limit, TestContext.Current.CancellationToken);
            using (new AssertionScope())
            {
                disposedInCallback.Should().BeTrue("a completion callback cannot join a different active publisher");
                subjectFault.Should().BeNull("release must wait for the target's publication, not the caller's publication identity");
                secondCompletions.Should().Be(1, "deferred release preserves the target's completion notification");
            }
        }
        finally
        {
            releasePublication.Free();
            releasePumps.TrySetResult();
            firstPeer.Abort();
            secondPeer.Abort();
            if (secondPublication is not null) await secondPublication.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_ShouldCompleteAcceptedObservers_WhenTheyEndAnActiveConnectionPublisher(bool stopListener)
    {
        var releasePump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pumpParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new Rig();
        await rig.StartAsync();
        using var peer = await rig.ConnectAsync();
        var connection = rig.Last!;
        rig.Listener.ReadEndedBeforeUntracking = () =>
        {
            pumpParked.TrySetResult();
            return releasePump.Task;
        };
        var stopEntries = 0;
        rig.Listener.StopStarting = () =>
        {
            Interlocked.Increment(ref stopEntries);
            return releaseStop.Task;
        };
        var connectionReturned = false;
        var acceptedReturned = false;
        var acceptedRole = false;
        var connectionThread = 0;
        var acceptedThread = 0;
        var connectionCompletions = 0;
        var acceptedCompletions = 0;
        Task? listenerDisposal = null;
        Task? acceptedEnding = null;
        Task? publication = null;
        using var acceptedSubscription = rig.Listener.OnConnectionAccepted.Subscribe(_ => { }, () =>
        {
            Interlocked.Increment(ref acceptedCompletions);
            acceptedThread = Environment.CurrentManagedThreadId;
            acceptedRole = AriOutboundConnection.IsInCompletionCallback;
            acceptedEnding = stopListener ? rig.Listener.StopAsync().AsTask() : connection.DisposeAsync().AsTask();
            acceptedReturned = JoinsWithinCallback(acceptedEnding);
        });
        using var connectionSubscription = connection.Events.Subscribe(_ => { }, () =>
        {
            Interlocked.Increment(ref connectionCompletions);
            connectionThread = Environment.CurrentManagedThreadId;
            listenerDisposal = rig.Listener.DisposeAsync().AsTask();
            // Keep transport cleanup pending until DisposeAsync has selected its asynchronous join.
            // Its continuation must publish the accepted stream on another thread, outside this scope.
            releaseStop.TrySetResult();
            connectionReturned = JoinsWithinCallback(listenerDisposal);
        });
        var answer = ReadAndAnswerAsync(peer);
        var transport = connection.CloseForStopAsync(CancellationToken.None, CancellationToken.None);
        try
        {
            (await answer.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue("the peer receives and answers the actual normal close");
            await Task.WhenAll(transport, pumpParked.Task).WaitAsync(Limit, TestContext.Current.CancellationToken);
            publication = Task.Factory.StartNew(() => connection.DisconnectAsync().AsTask().GetAwaiter().GetResult(),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await publication.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await listenerDisposal!.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await acceptedEnding!.WaitAsync(Limit, TestContext.Current.CancellationToken);
            using (new AssertionScope())
            {
                stopEntries.Should().Be(1, "the stop-start fence forces listener disposal to suspend before completion publication");
                acceptedThread.Should().NotBe(connectionThread, "accepted completion executes after the asynchronous disposal continuation");
                acceptedRole.Should().BeTrue("accepted-stream completion must carry the callback role on its actual executing thread");
                acceptedReturned.Should().BeTrue("accepted completion must not join the connection publisher that awaits listener disposal");
                connectionReturned.Should().BeTrue("connection completion can synchronously dispose its listener without a completion cycle");
                connectionCompletions.Should().Be(1);
                acceptedCompletions.Should().Be(1);
            }
        }
        finally
        {
            releaseStop.TrySetResult();
            releasePump.TrySetResult();
            peer.Abort();
            if (publication is not null)
                await publication.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    private sealed class SingleThreadTestContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _posts = new();
        public override void Post(SendOrPostCallback d, object? state) => _posts.Add(() => d(state));
        internal void Run(Func<Task> action, Func<Task?> joined)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                var operation = action();
                var deadline = Environment.TickCount64 + (long)Limit.TotalMilliseconds;
                while (!operation.IsCompleted || joined() is not { IsCompleted: true })
                {
                    if (Environment.TickCount64 >= deadline) throw new TimeoutException("The caller context did not drain its owned shutdown work.");
                    if (_posts.TryTake(out var next, 10)) next();
                }
                operation.GetAwaiter().GetResult();
                joined()!.GetAwaiter().GetResult();
            }
            finally { SetSynchronizationContext(previous); }
        }
        public void Dispose() => _posts.Dispose();
    }

    private static void DisposeAll(IEnumerable<ClientWebSocket> peers)
    {
        foreach (var peer in peers)
            peer.Dispose();
    }

    private static async Task<bool> ReadAndAnswerAsync(ClientWebSocket peer)
    {
        if (!await ReadCloseAsync(peer)) return false;
        try { await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "answer", CancellationToken.None); }
        catch (WebSocketException) { return false; }
        return true;
    }
    private static async Task<bool> ReadCloseAsync(ClientWebSocket peer)
    {
        try
        {
            var result = await peer.ReceiveAsync(new byte[4096].AsMemory(), CancellationToken.None);
            return result.MessageType == WebSocketMessageType.Close && peer.CloseStatus == WebSocketCloseStatus.NormalClosure;
        }
        catch (WebSocketException) { return false; }
    }
    private sealed class BeforeClosedLogger(ILogger<AriOutboundListener> inner, Action beforeClosed) : ILogger<AriOutboundListener>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "ConnectionClosed") beforeClosed();
            inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
    private sealed class Rig : IAsyncDisposable
    {
        internal static readonly TimeSpan DefaultIdle = TimeSpan.FromMinutes(10);
        private readonly Channel<AriOutboundConnection> _accepted = Channel.CreateUnbounded<AriOutboundConnection>();
        private readonly IDisposable _subscription;
        internal ClosingLogger<AriOutboundListener> Log { get; } = new();
        internal AriOutboundListener Listener { get; }
        internal AriOutboundConnection? Last { get; private set; }
        internal Rig(TimeSpan? idle = null, Action<AriOutboundConnection>? beforePump = null, TimeProvider? clock = null, Action? beforeClosed = null,
            TimeProvider? idleClock = null)
        {
            Listener = new AriOutboundListener(Options.Create(new AriOutboundListenerOptions
            {
                ListenAddress = "127.0.0.1", Port = 0, ConnectionIdleTimeout = idle ?? DefaultIdle
            }), beforeClosed is null ? Log : new BeforeClosedLogger(Log, beforeClosed), clock ?? TimeProvider.System);
            if (idleClock is not null) Listener.IdleTimeProvider = idleClock;
            _subscription = Listener.OnConnectionAccepted.Subscribe(c =>
            {
                _accepted.Writer.TryWrite(c);
                beforePump?.Invoke(c);
            });
        }
        internal Task StartAsync() => Listener.StartAsync().AsTask();
        internal async Task<ClientWebSocket> ConnectAsync()
        {
            var peer = new ClientWebSocket();
            await peer.ConnectAsync(new Uri($"ws://127.0.0.1:{Listener.BoundPort}/ari/events?app=app"), CancellationToken.None);
            Last = await _accepted.Reader.ReadAsync().AsTask().WaitAsync(Limit);
            return peer;
        }
        public async ValueTask DisposeAsync()
        {
            _subscription.Dispose();
            await Listener.DisposeAsync();
        }
    }
}
