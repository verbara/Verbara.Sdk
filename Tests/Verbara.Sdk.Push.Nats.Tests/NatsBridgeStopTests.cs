using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

using Verbara.Sdk.Push.Bus;
using Verbara.Sdk.Push.Events;
using Verbara.Sdk.Push.Nats;

using FluentAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using NATS.Client.Core;

using Xunit;

namespace Verbara.Sdk.Push.Nats.Tests;

/// <summary>
/// What a stop or a disposal of <see cref="NatsBridge"/> does with the events it holds: while the client is connected it
/// sends them and waits for the broker's confirmation, and every event it gives up is counted once and reported in one line.
/// A start after a stop begins afresh, with its own connection and its own count.
/// </summary>
/// <remarks>
/// Every wait is a signal. A test about not waiting sets the bridge's limit to infinite, so a bridge that waits hangs
/// against a bounded fence; it never races a clock. The fences are part of the asserted tuple, so a hang reads as a value.
/// </remarks>
public sealed class NatsBridgeStopTests
{
    private const int ConnectFailedEvent = 2;
    private const int SerializeFailedEvent = 4;
    private const int PublishFailedEvent = 5;
    private const int DisposeFailedEvent = 6;
    private const int StoppedEvent = 13;

    private static readonly TimeSpan Fence = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(50);

    // ---------------------------------------------------------------- what a stop gives up

    [Fact]
    public async Task StopAsync_ShouldCountAndReportWhatItHoldsWithoutWaiting_WhenTheBrokerIsAway()
    {
        using var rig = new Rig { Connected = false };
        using var bridge = await rig.StartAsync();
        rig.Deliver(3);

        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (ended, rig.Failed, rig.Published, rig.Publisher.Confirmations).Should().Be(
            (true, 3L, 0L, 0), "every waiting event is counted as failed, and an absent broker is not waited for");
        rig.Log.Warnings.Should().Equal(
            "NATS bridge stopped with 3 event(s) still waiting, given up and counted as failed; "
            + "any events handed over before the stop were not confirmed by the broker");
        rig.Log.Warnings.Should().NotContain(line => line.Contains(Rig.Marker, StringComparison.Ordinal), "the line names no URL, subject or payload");
        rig.Steps.Should().Equal(["counted 3", "line", "disposed"], "the count comes first and the client is closed last");
    }

    [Fact]
    public async Task Dispose_ShouldCountAndReportWhatItHoldsOnce_WhenDisposedTwiceWithoutAStop()
    {
        using var rig = new Rig();
        var bridge = await rig.StartAsync();
        rig.Deliver(3);

        var first = await EndsAsync(Task.Run(bridge.Dispose, TestContext.Current.CancellationToken));
        var second = await EndsAsync(Task.Run(bridge.Dispose, TestContext.Current.CancellationToken));

        (first, second, rig.Failed, rig.Log.StoppedWith(3), rig.Log.Warnings.Length, rig.Publisher.Disposals)
            .Should().Be((true, true, 3L, 1, 1, 1), "the first disposal counts and reports, the second has nothing left");
    }

    [Fact]
    public async Task Dispose_ShouldReportWithoutAskingForAConfirmation_WhenEverythingWasHandedOver()
    {
        using var rig = new Rig { Publishes = Publishes.AtOnce };
        var bridge = await rig.StartAsync();
        rig.Deliver(2);

        var ended = await EndsAsync(Task.Run(bridge.Dispose, TestContext.Current.CancellationToken));

        (ended, rig.Published, rig.Failed, rig.Publisher.Confirmations, rig.Log.StoppedWith(0), rig.Log.Warnings.Length)
            .Should().Be((true, 2L, 0L, 0, 1, 1), "a disposal does not wait, and says that the broker confirmed nothing");
    }

    [Fact]
    public async Task StopAsync_ShouldCountEveryPublishOnce_WhenThePublishesIgnoreTheirCancellation()
    {
        using var rig = new Rig { Connected = false, Publishes = Publishes.IgnoringCancellation, CancelledPublishLimit = Short };
        using var bridge = await rig.StartAsync();
        rig.Deliver(3);

        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));
        var atTheStop = (rig.Failed, rig.Published, rig.Log.StoppedWith(3), rig.Log.Warnings.Length);

        // On a pool thread, the dispatch goes on inside the call that ends its publish. The third one never ends.
        await Task.Run(() => rig.Publisher.Complete(0), TestContext.Current.CancellationToken);
        await Task.Run(() => rig.Publisher.Fail(1), TestContext.Current.CancellationToken);
        var afterTheLateEndings = (rig.Failed, rig.Published, rig.Log.StoppedWith(3), rig.Log.Warnings.Length);
        rig.Publisher.CompleteAll(); // read already: this only lets a bridge that still waits be disposed

        ended.Should().BeTrue("a publish that never ends does not hold the stop");
        atTheStop.Should().Be((3L, 0L, 1, 1), "a publish with no ending at the limit is given up");
        afterTheLateEndings.Should().Be(atTheStop, "a late ending changes no count and writes nothing");
        rig.Log.FailedWhenTheLineWasWritten.Should().Be(3);
    }

    [Fact]
    public async Task StopAsync_ShouldCountBeforeItWritesTheLine_WhenThePublishesEndCancelled()
    {
        using var rig = new Rig { Connected = false, CancelledPublishLimit = Short };
        using var bridge = await rig.StartAsync();
        rig.Deliver(3);

        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (ended, rig.Failed, rig.Log.StoppedWith(3), rig.Log.FailedWhenTheLineWasWritten)
            .Should().Be((true, 3L, 1, 3L), "whoever reads the line finds its number already in the counter");
    }

    [Fact]
    public async Task StopAsync_ShouldCountEachEventOnce_WhenOnePublishIsRefusedAndTheOthersAreGivenUp()
    {
        using var rig = new Rig { Connected = false };
        rig.Publisher.RefusedWhenCancelled = 1;
        using var bridge = await rig.StartAsync();
        rig.Deliver(3);

        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (ended, rig.Failed, rig.Log.Count(PublishFailedEvent), rig.Log.StoppedWith(2), rig.Log.Warnings.Length)
            .Should().Be((true, 3L, 1, 1, 2), "the refused publish has its own line, and the stop's number leaves it out");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopAsync_ShouldWaitForTheCancelledPublishes_WhenTheyEndAfterTheCancellationReturned(bool handedOver)
    {
        using var rig = new Rig { Connected = false, Publishes = Publishes.IgnoringCancellation };
        using var bridge = await rig.StartAsync();
        rig.Deliver(2);

        var stop = bridge.StopAsync(CancellationToken.None);
        var cancelled = await EndsAsync(rig.Publisher.Cancelled);
        var endedTooSoon = await EndsWithinAWindowAsync(stop);
        if (handedOver) rig.Publisher.Complete(0);
        else rig.Publisher.Fail(0);
        rig.Publisher.Cancel(1);
        var ended = await EndsAsync(stop);

        (cancelled, endedTooSoon, ended).Should().Be((true, false, true), "the release waits for the publishes it cancelled");
        (rig.Published, rig.Failed, rig.Log.Count(PublishFailedEvent), rig.Log.StoppedWith(1), rig.Log.Count(StoppedEvent))
            .Should().Be(
                handedOver ? (1L, 1L, 0, 1, 1) : (0L, 2L, 1, 1, 1),
                "the publish that ended has its own count, and the stop's number holds only the other one");
    }

    // ---------------------------------------------------------------- a start after a stop

    [Fact]
    public async Task StartAsync_ShouldSendAndCountAfresh_WhenTheBridgeWasStoppedWithEventsWaiting()
    {
        using var rig = new Rig { Connected = false };
        using var bridge = await rig.StartAsync();
        rig.Deliver(3);
        var first = await EndsAsync(bridge.StopAsync(CancellationToken.None));
        var afterTheFirst = (rig.Failed, rig.Published, rig.Log.StoppedWith(3), rig.Log.Warnings.Length);

        rig.NextClient = new FakeClient { IsConnected = true, Confirms = true, Mode = Publishes.AtOnce };
        await rig.StartAgainAsync(bridge);
        rig.Deliver(5);
        var whileRunning = (rig.Publisher.Calls, rig.Published);
        var second = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (first, second).Should().Be((true, true));
        afterTheFirst.Should().Be((3L, 0L, 1, 1));
        whileRunning.Should().Be((5, 5L), "a bridge that was started again sends what the bus delivers");
        (rig.Failed, rig.Published, rig.Publisher.Confirmations, rig.Publisher.Disposals, rig.Log.Warnings.Length)
            .Should().Be((3L, 5L, 1, 1, 1), "the second stop confirms its own events and does not count the first one's again");
    }

    [Fact]
    public async Task StartAsync_ShouldLeaveLateEndingsToTheirOwnRun_WhenThePublishesOfAnEarlierRunEndAfterIt()
    {
        using var rig = new Rig { Connected = false, Publishes = Publishes.IgnoringCancellation, CancelledPublishLimit = Short };
        using var bridge = await rig.StartAsync();
        rig.Deliver(2);
        var first = await EndsAsync(bridge.StopAsync(CancellationToken.None));
        var earlier = rig.Publisher;

        rig.NextClient = new FakeClient();
        await rig.StartAgainAsync(bridge);
        rig.Deliver(3);
        await Task.Run(() => earlier.Complete(0), TestContext.Current.CancellationToken); // on a pool thread its dispatch ends inside the call
        await Task.Run(() => earlier.Fail(1), TestContext.Current.CancellationToken);
        var afterTheLateEndings = (rig.Failed, rig.Published, rig.Log.Warnings.Length);
        var second = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (first, second).Should().Be((true, true));
        afterTheLateEndings.Should().Be((2L, 0L, 1), "the first stop had already counted both");
        (rig.Failed, rig.Published, rig.Log.StoppedWith(2), rig.Log.StoppedWith(3), rig.Log.Warnings.Length)
            .Should().Be((5L, 0L, 1, 1, 2), "the second stop gives up its own three, whatever the first run's publishes do");
    }

    [Fact]
    public async Task StartAsync_ShouldWaitForTheStop_WhenItOverlapsOne()
    {
        using var rig = new Rig();
        using var bridge = await rig.StartAsync();
        rig.Deliver(2);
        var earlier = rig.Publisher;
        rig.NextClient = new FakeClient { IsConnected = true, Confirms = true, Mode = Publishes.AtOnce };

        var stop = bridge.StopAsync(CancellationToken.None); // waits for the two publishes
        rig.Bus.ExpectAnotherSubscription();
        var start = bridge.StartAsync(CancellationToken.None);
        var whileStopping = (start.IsCompleted, rig.Clients);
        earlier.CompleteAll();
        var ended = (await EndsAsync(stop), await EndsAsync(start), await EndsAsync(rig.Bus.Subscribed));
        rig.Deliver(4);
        var running = (rig.Clients, rig.Publisher.Calls, rig.Publisher.Disposals, bridge.ExecuteTask!.IsCompleted);
        var second = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        whileStopping.Should().Be((false, 1), "the start opens nothing while the stop is still using the first connection");
        ended.Should().Be((true, true, true));
        running.Should().Be((2, 4, 0, false), "the stop ended the first run only");
        (second, rig.Published, rig.Failed, earlier.Disposals, rig.Publisher.Disposals, rig.Log.Warnings.Length)
            .Should().Be((true, 6L, 0L, 1, 1, 0));
    }

    [Fact]
    public async Task StartAsync_ShouldWaitForTheStop_WhenTheRunBeingStoppedHadAlreadyEnded()
    {
        using var rig = new Rig { Subscribes = true, FirstSubscriberFails = true };
        using var bridge = await rig.StartAsync();
        var failed = await EndsAsync(bridge.ExecuteTask!); // the subscriber could not connect; the publisher still sends
        rig.Deliver(1);
        var earlier = rig.Publisher;
        rig.NextClient = new FakeClient { IsConnected = true, Confirms = true, Mode = Publishes.AtOnce };

        var stop = bridge.StopAsync(CancellationToken.None); // waits for the publish
        rig.Bus.ExpectAnotherSubscription();
        var start = bridge.StartAsync(CancellationToken.None);
        var startedTooSoon = await EndsWithinAWindowAsync(start);
        var whileStopping = (startedTooSoon, rig.Clients);
        earlier.CompleteAll();
        var ended = (await EndsAsync(stop), await EndsAsync(start), await EndsAsync(rig.Bus.Subscribed));
        var consuming = await EndsAsync(rig.Subscriber.Subscribed); // the last thing a start opens
        rig.Deliver(2);

        failed.Should().BeTrue();
        whileStopping.Should().Be((false, 1), "the stop still uses the first connection, although its run has nothing left to execute");
        ended.Should().Be((true, true, true));
        (consuming, rig.Clients, bridge.ExecuteTask!.IsCompleted, earlier.Disposals, rig.Publisher.Disposals, rig.Publisher.Calls)
            .Should().Be((true, 2, false, 1, 0, 2), "the stop ended the first run only");
    }

    [Fact]
    public async Task StopAsync_ShouldWaitForItsOwnPublishes_WhenAPublishOfAnEarlierRunEndsLate()
    {
        using var rig = new Rig { Connected = false, Publishes = Publishes.IgnoringCancellation, CancelledPublishLimit = Short };
        using var bridge = await rig.StartAsync();
        rig.Deliver(1);
        var first = await EndsAsync(bridge.StopAsync(CancellationToken.None));
        var earlier = rig.Publisher;

        rig.NextClient = new FakeClient { IsConnected = true, Confirms = true };
        await rig.StartAgainAsync(bridge);
        rig.Deliver(2);
        await Task.Run(() => earlier.Complete(0), TestContext.Current.CancellationToken); // on a pool thread its dispatch ends inside the call
        var stop = bridge.StopAsync(CancellationToken.None);
        await Task.Run(() => rig.Publisher.Complete(0), TestContext.Current.CancellationToken);
        var endedTooSoon = await EndsWithinAWindowAsync(stop);
        rig.Publisher.Complete(1);
        var second = await EndsAsync(stop);

        (first, endedTooSoon, second).Should().Be((true, false, true), "one of the second run's two publishes is still in flight");
        (rig.Published, rig.Failed, rig.Publisher.Confirmations, rig.Log.StoppedWith(1), rig.Log.Warnings.Length)
            .Should().Be((2L, 1L, 1, 1, 1), "the second run sent both of its events, and only the first run gave one up");
    }

    [Fact]
    public async Task StartAsync_ShouldStartNothing_WhenItsTokenIsCancelledWhileItWaitsForAStop()
    {
        using var rig = new Rig();
        using var bridge = await rig.StartAsync();
        rig.Deliver(1);
        using var starting = new CancellationTokenSource();

        var stop = bridge.StopAsync(CancellationToken.None);
        var start = bridge.StartAsync(starting.Token);
        await starting.CancelAsync();
        var thrown = await Record.ExceptionAsync(() => start.WaitAsync(Fence, TestContext.Current.CancellationToken));
        rig.Publisher.CompleteAll();
        var ended = await EndsAsync(stop);

        thrown.Should().BeAssignableTo<OperationCanceledException>("the caller is told that the bridge did not start");
        (ended, rig.Clients, rig.Published).Should().Be((true, 1, 1L));
    }

    [Fact]
    public async Task StartAsync_ShouldWaitForTheEarlierConnect_WhenTheStopGaveUpOnIt()
    {
        var connect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rig = new Rig { FirstConnect = connect.Task };
        using var bridge = await rig.StartAsync();
        await bridge.StopAsync(new CancellationToken(canceled: true)); // returns while the connect is still open
        var earlier = rig.Publisher;
        rig.NextClient = new FakeClient { IsConnected = true, Confirms = true, Mode = Publishes.AtOnce };

        rig.Bus.ExpectAnotherSubscription();
        var start = bridge.StartAsync(CancellationToken.None);
        var startedTooSoon = await EndsWithinAWindowAsync(start);
        var whileConnecting = (startedTooSoon, rig.Clients);
        connect.TrySetResult(); // the first connection arrives only now
        var started = await EndsAsync(start) && await EndsAsync(rig.Bus.Subscribed);
        rig.Deliver(1);

        whileConnecting.Should().Be((false, 1));
        (started, rig.Clients, earlier.Disposals, rig.Publisher.Disposals, rig.Publisher.Calls)
            .Should().Be((true, 2, 1, 0, 1), "the late connection is closed by its own run, and the new run keeps its own");
    }

    [Fact]
    public async Task StartAsync_ShouldChangeNothing_WhenTheBridgeAlreadyRuns()
    {
        using var rig = new Rig { Publishes = Publishes.AtOnce };
        using var bridge = await rig.StartAsync();
        var running = bridge.ExecuteTask;

        await bridge.StartAsync(CancellationToken.None);
        rig.Deliver(1);

        (rig.Clients, rig.Publisher.Calls, ReferenceEquals(bridge.ExecuteTask, running)).Should().Be((1, 1, true));
    }

    [Fact]
    public async Task StartAsync_ShouldSend_WhenTheBridgeWasStoppedBeforeItsFirstStart()
    {
        using var rig = new Rig { Publishes = Publishes.AtOnce };
        using var bridge = rig.Build();
        await bridge.StopAsync(CancellationToken.None);

        await rig.StartAgainAsync(bridge);
        rig.Deliver(2);

        (rig.Publisher.Calls, rig.Published).Should().Be((2, 2L));
    }

    [Fact]
    public async Task StartAsync_ShouldReleaseTheFailedRunFirst_WhenTheSubscriberCouldNotConnect()
    {
        using var rig = new Rig { Subscribes = true, FirstSubscriberFails = true, Publishes = Publishes.AtOnce };
        using var bridge = await rig.StartAsync();
        var failed = await EndsAsync(bridge.ExecuteTask!);
        var earlier = rig.Publisher;
        rig.NextClient = new FakeClient { IsConnected = true, Confirms = true, Mode = Publishes.AtOnce };

        await rig.StartAgainAsync(bridge);
        rig.Deliver(1);

        (failed, earlier.Disposals, earlier.Calls, rig.Publisher.Calls, bridge.ExecuteTask!.IsCompleted)
            .Should().Be((true, 1, 0, 1, false), "the failed run's connection is closed before another is opened");
    }

    [Fact]
    public async Task StartAsync_ShouldThrow_WhenTheBridgeWasDisposed()
    {
        using var rig = new Rig();
        var bridge = await rig.StartAsync();
        bridge.Dispose();

        var start = () => bridge.StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<ObjectDisposedException>();
        rig.Clients.Should().Be(1, "nothing would release what a disposed bridge opened");
    }

    [Fact]
    public async Task StartAsync_ShouldCountAndLogEveryEvent_WhenTheConnectionItIsGivenWasAlreadyClosed()
    {
        using var rig = new Rig { Publishes = Publishes.AtOnce };
        using var bridge = await rig.StartAsync();
        await bridge.StopAsync(CancellationToken.None);

        await rig.StartAgainAsync(bridge); // the factory hands over the client that the stop closed
        rig.Publisher.Throws = new ObjectDisposedException("the client");
        rig.Deliver(2);
        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (ended, rig.Published, rig.Failed, rig.Log.Count(PublishFailedEvent), rig.Log.Warnings.Length)
            .Should().Be((true, 0L, 2L, 2, 2), "a connection that is not the bridge's to open again never loses an event in silence");
    }

    // ---------------------------------------------------------------- the host's own code throws

    [Fact]
    public async Task StopAsync_ShouldCountAndRelease_WhenTheLoggerThrows()
    {
        using var rig = new Rig { Connected = false };
        rig.Log.ThrowsOnWarning = true;
        using var bridge = await rig.StartAsync();
        rig.Deliver(3);

        var thrown = await Record.ExceptionAsync(() => EndAsync(bridge, stopped: true));

        (thrown, rig.Failed, rig.Log.StoppedWith(3), rig.Publisher.Disposals)
            .Should().Be((null, 3L, 1, 1), "a logger that throws costs the line, never the count or the release");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ending_ShouldReleaseBothConnectionsOnce_WhenTheLoggerThrowsAndTheirDisposalsFail(bool stopped)
    {
        using var rig = new Rig { Connected = false, Subscribes = true, DisposalsFail = true };
        rig.Log.ThrowsOnWarning = true;
        using var bridge = await rig.StartAsync();
        rig.Deliver(3);

        var thrown = await Record.ExceptionAsync(() => EndAsync(bridge, stopped));
        var executeEnded = await EndsAsync(bridge.ExecuteTask!);

        (thrown, executeEnded, bridge.ExecuteTask!.IsFaulted, rig.Failed, rig.Subscriber.Disposals, rig.Publisher.Disposals)
            .Should().Be((null, true, false, 3L, 1, 1), "nothing the host's logger does ends the release early");
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task StopAsync_ShouldCloseTheConnectAndLeaveTheBridgeUsable_WhenTheLoggerThrowsWhileAnAbandonedConnectIsClosed(
        bool clientFailsToo, int failedCloses)
    {
        using var server = new LoopbackNatsServer();
        var log = new StopLog { ThrowsOnWarning = true };
        var bus = new HandBus();
        var sockets = new FirstSocketFailsToClose();
        using var bridge = BuildDefault(server, bus, log, sockets: sockets);
        await bridge.StartAsync(CancellationToken.None);
        var connecting = await EndsAsync(sockets.First.Reading); // the client has the socket and waits for a greeting that never comes

        var run = bridge.ExecuteTask!;
        log.ThrowsOnTheClientsLines = clientFailsToo; // the client logs its own close, and fails on that before it closes the socket
        var thrown = await Record.ExceptionAsync(() => EndAsync(bridge, stopped: true));
        log.ThrowsOnTheClientsLines = false;
        var stopped = (run.IsCompleted, run.IsFaulted, sockets.First.Disposals > 0);
        var reported = (log.Count(DisposeFailedEvent), log.Count(ConnectFailedEvent));

        await bridge.StartAsync(CancellationToken.None);
        var started = await EndsAsync(bus.Subscribed);
        bus.Deliver(Rig.Event());
        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        connecting.Should().BeTrue();
        thrown.Should().BeNull();
        stopped.Should().Be((true, false, true), "a logger that throws costs the line, and the run ends as a stopped one");
        reported.Should().Be((failedCloses, 0), "each failed close was offered to the logger, and none is taken for a failed connect");
        (started, ended, server.Connections, server.Published).Should().Be((true, true, 1, 1), "the next start connects and sends");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ending_ShouldWriteTheLineAndReleaseTheClient_WhenAListenerThrowsOnTheFailedCount(bool stopped)
    {
        using var rig = new Rig { Connected = false, ThrowOnCount = "asterisk.push.nats.events.failed" };
        using var bridge = await rig.StartAsync();
        rig.Deliver(3);

        var thrown = await Record.ExceptionAsync(() => EndAsync(bridge, stopped));

        (thrown, rig.Log.StoppedWith(3), rig.Log.Warnings.Length, rig.Publisher.Disposals)
            .Should().Be((null, 1, 1, 1), "a listener that throws costs neither the line nor the release");
    }

    [Fact]
    public async Task Dispatch_ShouldNotCountAFailure_WhenAListenerThrowsOnThePublishedCount()
    {
        using var rig = new Rig { Publishes = Publishes.AtOnce, ThrowOnCount = "asterisk.push.nats.events.published" };
        using var bridge = await rig.StartAsync();

        rig.Deliver(1); // the publish completes at once, so the dispatch ends inside the delivery

        (rig.Published, rig.Failed, rig.Log.Warnings.Length)
            .Should().Be((1L, 0L, 0), "the event was handed over, whatever the host's listener does");
    }

    [Fact]
    public async Task Dispatch_ShouldCountAFailureAndLeaveNothingToConfirm_WhenAnEventIsNotSerialized()
    {
        using var rig = new Rig { SerializerThrows = new InvalidOperationException("the event has no payload"), BrokerConfirms = false };
        using var bridge = await rig.StartAsync();
        rig.Deliver(1);

        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (ended, rig.Failed, rig.Publisher.Calls, rig.Publisher.Confirmations, rig.Log.Count(SerializeFailedEvent), rig.Log.Warnings.Length)
            .Should().Be((true, 1L, 0, 0, 1, 1), "the event has its own line, and the stop has nothing to add");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dispatch_ShouldCountTheEventAtOnce_WhenTheProcessRunsOutOfMemoryOnIt(bool whileSerializing)
    {
        using var rig = new Rig { SerializerThrows = whileSerializing ? OutOfMemory() : null, Connected = false };
        rig.Publisher.Throws = whileSerializing ? null : OutOfMemory();
        using var bridge = await rig.StartAsync();
        rig.Deliver(4); // the dispatch ends inside the delivery

        var whileRunning = (rig.Failed, rig.Published);
        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        whileRunning.Should().Be((4L, 0L), "the loss is visible while the bridge goes on");
        (ended, rig.Failed, rig.Published, rig.Log.Warnings.Length)
            .Should().Be((true, 4L, 0L, 0), "the stop neither counts nor describes again what was already counted");
    }

    [Fact]
    public async Task Dispatch_ShouldLetOutOfMemoryThrough_WhenAListenerThrowsOnTheFailedCount()
    {
        var failure = OutOfMemory();
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<UnobservedTaskExceptionEventArgs> observe = (_, unobserved) =>
        {
            if (unobserved.Exception.InnerExceptions.Contains(failure)) seen.TrySetResult();
        };
        using var rig = new Rig { SerializerThrows = failure, ThrowOnCount = "asterisk.push.nats.events.failed" };
        using var bridge = await rig.StartAsync();
        TaskScheduler.UnobservedTaskException += observe;
        try
        {
            rig.Deliver(1);
            for (var i = 0; i < 100 && !seen.Task.IsCompleted; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
                await Task.Yield();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= observe;
        }

        (seen.Task.IsCompleted, rig.Failed).Should().Be((true, 1L), "the bridge counts the event and handles nothing else");
    }

    // ---------------------------------------------------------------- the edge between the bridge and the bus

    [Fact]
    public async Task StopAsync_ShouldNeitherSendNorCount_WhenTheBusFinishesADeliveryAfterTheStopBegan()
    {
        using var rig = new Rig { Publishes = Publishes.AtOnce };
        using var bridge = await rig.StartAsync();
        rig.Bus.WhenUnsubscribed = () => rig.Deliver(1); // a delivery already under way when the bridge leaves the bus

        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (ended, rig.Publisher.Calls, rig.Published, rig.Failed, rig.Log.Warnings.Length)
            .Should().Be((true, 0, 0L, 0L, 0), "the bridge had left the bus: the event is not its own any more");
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task ConsumeFromNatsAsync_ShouldReportAClosedConnection_OnlyWhenTheBridgeIsNotStopping(bool stopping, int warnings)
    {
        using var rig = new Rig();
        using var bridge = rig.Build();
        using var stop = new CancellationTokenSource();
        rig.Subscriber.Subscribing = () =>
        {
            if (stopping) stop.Cancel(); // the stop lands after the loop's own check, and closes the connection
            throw new ObjectDisposedException("the connection");
        };

        await bridge.ConsumeFromNatsAsync(rig.Subscriber, "asterisk.sdk.stop.>", new NatsSubscribeOptions(), stop.Token);

        rig.Log.Warnings.Should().HaveCount(warnings, "only the bridge's own stop makes a closed connection expected");
    }

    // ---------------------------------------------------------------- the client is connected

    [Fact]
    public async Task StopAsync_ShouldLetThePublishesFinish_WhenTheClientIsConnected()
    {
        using var rig = new Rig();
        using var bridge = await rig.StartAsync();
        rig.Deliver(3);

        var stop = bridge.StopAsync(CancellationToken.None); // runs up to its first wait
        rig.Publisher.CompleteAll();
        var ended = await EndsAsync(stop);

        (ended, rig.Published, rig.Failed, rig.Publisher.Confirmations, rig.Log.Warnings.Length)
            .Should().Be((true, 3L, 0L, 1, 0), "the stop waits for them, then asks the broker once");
    }

    [Fact]
    public async Task StopAsync_ShouldAskForNoConfirmation_WhenEveryPublishInFlightIsRefused()
    {
        using var rig = new Rig { BrokerConfirms = false };
        using var bridge = await rig.StartAsync();
        rig.Deliver(1);

        var stop = bridge.StopAsync(CancellationToken.None);
        rig.Publisher.Fail(0);
        var ended = await EndsAsync(stop);

        (ended, rig.Failed, rig.Publisher.Confirmations, rig.Log.Count(PublishFailedEvent), rig.Log.Warnings.Length)
            .Should().Be((true, 1L, 0, 1, 1), "nothing was handed over, so there is nothing to confirm or report");
    }

    [Fact]
    public async Task StopAsync_ShouldReportAMissingConfirmation_WhenTheBrokerIsSilent()
    {
        using var rig = new Rig { Publishes = Publishes.AtOnce, BrokerConfirms = false, SendLimit = Short };
        using var bridge = await rig.StartAsync();
        rig.Deliver(2);

        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (ended, rig.Published, rig.Failed, rig.Publisher.Confirmations, rig.Log.StoppedWith(0), rig.Log.Warnings.Length)
            .Should().Be((true, 2L, 0L, 1, 1, 1), "the events stay counted as published, and the line says nobody confirmed them");
    }

    [Fact]
    public async Task StopAsync_ShouldNotTakeTheNextConnectionsAnswer_WhenTheConnectionBreaksDuringTheStop()
    {
        using var rig = new Rig();
        using var bridge = await rig.StartAsync();
        rig.Deliver(2);

        var stop = bridge.StopAsync(CancellationToken.None);
        rig.Publisher.ConnectionId = ("fake", 2); // broke and came back while the stop waited for the publishes
        rig.Publisher.CompleteAll();
        var ended = await EndsAsync(stop);

        (ended, rig.Published, rig.Failed, rig.Publisher.Confirmations, rig.Log.StoppedWith(0), rig.Log.Warnings.Length)
            .Should().Be((true, 2L, 0L, 1, 1, 1), "an answer on the second connection confirms nothing of the first");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopAsync_ShouldStopWaiting_WhenTheHostsTokenIsCancelled(bool alreadyCancelled)
    {
        using var rig = new Rig();
        using var bridge = await rig.StartAsync();
        rig.Deliver(3);
        using var host = new CancellationTokenSource();
        if (alreadyCancelled) await host.CancelAsync();

        var stop = bridge.StopAsync(host.Token);
        await host.CancelAsync();
        var ended = await EndsAsync(stop);

        (ended, rig.Failed, rig.Publisher.Confirmations, rig.Log.StoppedWith(3), rig.Log.Warnings.Length)
            .Should().Be((true, 3L, 0, 1, 1), "the host's budget is over: what is left is given up and reported");
    }

    [Fact]
    public async Task StopAsync_ShouldAskForNothing_WhenTheBridgeTookNoEvent()
    {
        using var rig = new Rig { BrokerConfirms = false };
        using var bridge = await rig.StartAsync();

        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (ended, rig.Publisher.Confirmations, rig.Log.Warnings.Length).Should().Be((true, 0, 0), "there is nothing to send or to report");
    }

    [Fact]
    public async Task StopAsync_ShouldWaitTwoSecondsAtMost_WhenNoLimitIsGiven()
    {
        using var rig = new Rig();
        using var bridge = await rig.StartAsync(defaults: true);

        (bridge.SendLimit, bridge.CancelledPublishLimit).Should().Be((TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)));
    }

    // ---------------------------------------------------------------- the real client over a loopback server

    [Fact]
    public async Task StopAsync_ShouldKeepTheConnectionOpenUntilTheServerAnswers_WhenEventsWereHandedOver()
    {
        using var server = new LoopbackNatsServer();
        var log = new StopLog();
        var bus = new HandBus();
        using var bridge = await StartDefaultAsync(server, bus, log);
        for (var i = 0; i < LoopbackNatsServer.Events; i++) bus.Deliver(Rig.Event());

        var stop = bridge.StopAsync(CancellationToken.None);
        var asked = await EndsAsync(server.StopPing);
        var whileUnanswered = (asked, server.Published, stop.IsCompleted, server.FirstClosed.IsCompleted);
        server.Answer();
        var ended = await EndsAsync(stop);
        var closed = await EndsAsync(server.FirstClosed);

        whileUnanswered.Should().Be((true, LoopbackNatsServer.Events, false, false), "the server has read every event and the socket is still open");
        (ended, closed, log.Warnings.Length).Should().Be((true, true, 0), "the answer lets the stop close the connection in silence");
    }

    [Fact]
    public async Task StopAsync_ShouldReportAMissingConfirmation_WhenTheServerClosesTheConnectionInsteadOfAnswering()
    {
        using var server = new LoopbackNatsServer { ClosesAtTheStopPing = true };
        var log = new StopLog();
        var bus = new HandBus();
        using var bridge = await StartDefaultAsync(server, bus, log);
        for (var i = 0; i < LoopbackNatsServer.Events; i++) bus.Deliver(Rig.Event());

        var ended = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (ended, server.Published, log.StoppedWith(0), log.Count(StoppedEvent))
            .Should().Be((true, LoopbackNatsServer.Events, 1, 1), "nobody confirmed what the first connection was handed");
    }

    [Fact]
    public async Task StartAsync_ShouldOpenANewConnectionForBothDirections_WhenTheDefaultOneWasClosedByAStop()
    {
        using var server = new LoopbackNatsServer();
        server.Answer();
        var log = new StopLog();
        var bus = new HandBus();
        using var bridge = await StartDefaultAsync(server, bus, log, subscribes: true);
        var firstSubscribed = await EndsAsync(server.Subscribed(1));
        for (var i = 0; i < LoopbackNatsServer.Events; i++) bus.Deliver(Rig.Event());
        var first = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        bus.ExpectAnotherSubscription();
        await bridge.StartAsync(CancellationToken.None);
        var started = await EndsAsync(bus.Subscribed);
        var secondSubscribed = await EndsAsync(server.Subscribed(2));
        for (var i = 0; i < 5; i++) bus.Deliver(Rig.Event());
        var second = await EndsAsync(bridge.StopAsync(CancellationToken.None));

        (firstSubscribed, first, started, secondSubscribed, second).Should().Be((true, true, true, true, true));
        (server.Published, server.Connections)
            .Should().Be((LoopbackNatsServer.Events + 5, 2), "the second run has one connection of its own, and the server read all it sent");
        log.Warnings.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- what the counters say they count

    [Fact]
    public void Descriptions_ShouldSayWhatIsCounted_WhenAnExporterReadsThem()
    {
        var read = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        using var listener = new MeterListener { InstrumentPublished = (instrument, _) => read[instrument.Name] = instrument.Description };
        using var metrics = new NatsMetrics();
        listener.Start();

        read["asterisk.push.nats.events.published"].Should().Contain("handed to the NATS client").And.Contain("Not a receipt");
        read["asterisk.push.nats.events.failed"].Should()
            .Contain("not serialized").And.Contain("refused by the client").And.Contain("still waiting when the bridge stopped");
    }

    // ---------------------------------------------------------------- harness

    /// <summary>Awaits <paramref name="task"/> behind the fence and reports whether it ended.</summary>
    private static async Task<bool> EndsAsync(Task task) =>
        await BoundedWait.WhenAnyAsync(task, token => Task.Delay(Fence, token)) == task; // fence-allow: GUARD-TIMEOUT — failure bound on a signal, never the winning arm of a green run

    /// <summary>Whether <paramref name="task"/> ends although what it has to wait for has not happened yet.</summary>
    private static async Task<bool> EndsWithinAWindowAsync(Task task) =>
        await BoundedWait.WhenAnyAsync(task, token => Task.Delay(TimeSpan.FromMilliseconds(300), token)) == task; // fence-allow: SETTLE — a negative needs a bounded window; the test then lets the task end and that decides the positive

    // Only the runtime may throw it; a test has to raise it itself.
#pragma warning disable CA1859, CA2201, MA0012
    private static Exception OutOfMemory() => new OutOfMemoryException();
#pragma warning restore CA1859, CA2201, MA0012

    private static Task EndAsync(NatsBridge bridge, bool stopped) =>
        (stopped ? bridge.StopAsync(CancellationToken.None) : Task.Run(bridge.Dispose)).WaitAsync(Fence);

    private static async Task<NatsBridge> StartDefaultAsync(LoopbackNatsServer server, HandBus bus, StopLog log, bool subscribes = false)
    {
        var bridge = BuildDefault(server, bus, log, subscribes);
        await bridge.StartAsync(CancellationToken.None);
        await bus.Subscribed.WaitAsync(Fence, TestContext.Current.CancellationToken);
        return bridge;
    }

    private static NatsBridge BuildDefault(
        LoopbackNatsServer server, HandBus bus, StopLog log, bool subscribes = false, INatsSocketConnectionFactory? sockets = null)
    {
        var options = Options.Create(new NatsBridgeOptions
        {
            Url = $"nats://127.0.0.1:{server.Port}",
            SubjectPrefix = "asterisk.sdk",
            NodeId = "stop",
            Subscribe = subscribes ? new NatsSubscribeOptions { SubjectFilters = ["asterisk.sdk.stop.>"] } : null,
        });
        var serializer = new DefaultNatsPayloadSerializer(options);
        var deserializer = new DefaultNatsPayloadDeserializer();
        return sockets is null
            ? new NatsBridge(bus, options, serializer, deserializer, log) { SendLimit = Timeout.InfiniteTimeSpan }
            : new NatsBridge(bus, options, serializer, deserializer, log, sockets) { SendLimit = Timeout.InfiniteTimeSpan };
    }

    /// <summary>How a publish of the fake client ends.</summary>
    private enum Publishes
    {
        /// <summary>It waits until the test ends it or its token is cancelled, like the NATS client's own.</summary>
        WhenToldOrCancelled,

        /// <summary>It waits until the test ends it, whatever its token says.</summary>
        IgnoringCancellation,

        /// <summary>It is handed over inside the call.</summary>
        AtOnce,
    }

    /// <summary>One bridge over fakes, its two counters, its lines, and the order in which its release did things.</summary>
    private sealed class Rig : IDisposable
    {
        public const string Marker = "marker";

        private readonly MeterListener _listener = new();
        private readonly NatsMetrics _metrics = new();
        private readonly ConcurrentQueue<string> _steps = new();
        private readonly TaskCompletionSource _connecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _published;
        private long _failed;
        private int _clients;
        private int _subscribers;

        public bool Connected { get; init; } = true;
        public bool BrokerConfirms { get; init; } = true;
        public bool Subscribes { get; init; }
        public bool DisposalsFail { get; init; }
        public Exception? SerializerThrows { get; init; }
        public Publishes Publishes { get; init; }
        public string? ThrowOnCount { get; init; }
        public TimeSpan SendLimit { get; init; } = Timeout.InfiniteTimeSpan;
        public TimeSpan CancelledPublishLimit { get; init; } = Timeout.InfiniteTimeSpan;

        public HandBus Bus { get; } = new();

        /// <summary>The client of the latest start.</summary>
        public FakeClient Publisher { get; private set; } = new();

        /// <summary>What the next start is given; without one it gets the same client again.</summary>
        public FakeClient? NextClient { get; set; }

        /// <summary>How many times a start asked for a client.</summary>
        public int Clients => Volatile.Read(ref _clients);

        /// <summary>Holds the first start's connect, whatever its token says.</summary>
        public Task? FirstConnect { get; init; }

        public bool FirstSubscriberFails { get; init; }
        public FakeSubscriber Subscriber { get; } = new();
        public StopLog Log { get; } = new();
        public long Published => Interlocked.Read(ref _published);
        public long Failed => Interlocked.Read(ref _failed);
        public string[] Steps => [.. _steps];

        public static HeldEvent Event() => new()
        {
            Metadata = new PushEventMetadata(Marker, Marker, DateTimeOffset.UnixEpoch, Marker, $"{Marker}.topic"),
        };

        public void Deliver(int events)
        {
            for (var i = 0; i < events; i++) Bus.Deliver(Event());
        }

        public async Task<NatsBridge> StartAsync(bool defaults = false)
        {
            var bridge = Build(defaults);
            await bridge.StartAsync(CancellationToken.None);
            if (FirstConnect is null) await Bus.Subscribed.WaitAsync(Fence, TestContext.Current.CancellationToken);
            else await _connecting.Task.WaitAsync(Fence, TestContext.Current.CancellationToken);
            if (Subscribes && !FirstSubscriberFails) await Subscriber.Subscribed.WaitAsync(Fence, TestContext.Current.CancellationToken);
            return bridge;
        }

        public async Task StartAgainAsync(NatsBridge bridge)
        {
            Bus.ExpectAnotherSubscription();
            await bridge.StartAsync(CancellationToken.None);
            await Bus.Subscribed.WaitAsync(Fence, TestContext.Current.CancellationToken);
        }

        public NatsBridge Build(bool defaults = false)
        {
            _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => Count(instrument.Name, value));
            _listener.Start();
            _listener.EnableMeasurementEvents(_metrics.EventsPublished);
            _listener.EnableMeasurementEvents(_metrics.EventsFailed);
            Log.ReadFailed = () => Failed;
            Log.OnStopLine = () => _steps.Enqueue("line");
            Publisher.OnDisposed = () => _steps.Enqueue("disposed");
            Publisher.IsConnected = Connected;
            Publisher.Confirms = BrokerConfirms;
            Publisher.Mode = Publishes;
            Publisher.DisposalFails = Subscriber.DisposalFails = DisposalsFail;

            var options = Options.Create(new NatsBridgeOptions
            {
                Url = $"nats://{Marker}:4222",
                SubjectPrefix = "asterisk.sdk",
                Subscribe = Subscribes ? new NatsSubscribeOptions { SubjectFilters = ["asterisk.sdk.stop.>"] } : null,
            });
            Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsPublisher>> publisher = async (_, _) =>
            {
                _connecting.TrySetResult();
                var given = Publisher; // read before the wait: a late connect hands over its own client
                if (Interlocked.Increment(ref _clients) == 1)
                {
                    if (FirstConnect is not null) await FirstConnect;
                }
                else if (NextClient is { } next)
                {
                    given = Publisher = next;
                }
                return given;
            };
            Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsSubscriber>> subscriber = (_, _) =>
                Interlocked.Increment(ref _subscribers) == 1 && FirstSubscriberFails
                    ? ValueTask.FromException<INatsSubscriber>(new InvalidOperationException("the subscriber could not connect"))
                    : new(Subscriber);
            INatsPayloadSerializer serializer = SerializerThrows is { } failure ? new FailingSerializer(failure) : new DefaultNatsPayloadSerializer(options);
            var deserializer = new DefaultNatsPayloadDeserializer();
            var logger = new Logger<NatsBridge>(Log);
            return defaults
                ? new NatsBridge(Bus, options, serializer, deserializer, _metrics, logger, publisher, subscriber)
                : new NatsBridge(Bus, options, serializer, deserializer, _metrics, logger, publisher, subscriber)
                {
                    SendLimit = SendLimit,
                    CancelledPublishLimit = CancelledPublishLimit,
                };
        }

        private void Count(string instrument, long value)
        {
            if (instrument.EndsWith(".failed", StringComparison.Ordinal))
            {
                Interlocked.Add(ref _failed, value);
                _steps.Enqueue($"counted {value}");
            }
            else
            {
                Interlocked.Add(ref _published, value);
            }
            if (instrument == ThrowOnCount) throw new InvalidOperationException("the host's metric listener failed");
        }

        public void Dispose()
        {
            _listener.Dispose();
            _metrics.Dispose();
        }
    }

    private sealed record HeldEvent : PushEvent
    {
        public override string EventType => "stop.held";
    }

    private sealed class FailingSerializer(Exception failure) : INatsPayloadSerializer
    {
        public byte[] Serialize(PushEvent evt) => throw failure;
    }

    /// <summary>A NATS client whose publishes, confirmation and disposal the test decides.</summary>
    private sealed class FakeClient : INatsPublisher, INatsConfirmingPublisher
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _publishes = new();
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        private int _confirmations;
        private int _disposals;

        public bool IsConnected { get; set; }
        public (string? ServerId, ulong? ClientId) ConnectionId { get; set; } = ("fake", 1);
        public bool Confirms { get; set; }
        public bool DisposalFails { get; set; }
        public Publishes Mode { get; set; }

        /// <summary>The publish that the client refuses, instead of ending cancelled, when its token is cancelled.</summary>
        public int? RefusedWhenCancelled { get; set; }

        /// <summary>What a publish throws inside the call; nothing when null.</summary>
        public Exception? Throws { get; set; }

        /// <summary>Completes once a publish was cancelled, whatever that publish does about it.</summary>
        public Task Cancelled => _cancelled.Task;

        public Action? OnDisposed { get; set; }
        public int Calls => Volatile.Read(ref _calls);
        public int Confirmations => Volatile.Read(ref _confirmations);
        public int Disposals => Volatile.Read(ref _disposals);

        public ValueTask PublishAsync(string subject, byte[] payload, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls) - 1;
            if (Throws is { } failure) throw failure;
            if (Mode == Publishes.AtOnce) return ValueTask.CompletedTask;

            // Continuations run inside the call that ends it, so the test knows the dispatch has gone on.
            var publish = _publishes.GetOrAdd(call, _ => new TaskCompletionSource());
            cancellationToken.Register(() => _cancelled.TrySetResult());
            if (Mode == Publishes.WhenToldOrCancelled)
            {
                cancellationToken.Register(() =>
                {
                    if (call == RefusedWhenCancelled) Fail(call);
                    else publish.TrySetCanceled(cancellationToken);
                });
            }
            return new ValueTask(publish.Task);
        }

        public void Cancel(int call) => _publishes[call].TrySetCanceled(CancellationToken.None);

        public void Complete(int call) => _publishes[call].TrySetResult();

        public void CompleteAll()
        {
            foreach (var publish in _publishes.Values) publish.TrySetResult();
        }

        public void Fail(int call) => _publishes[call].TrySetException(new InvalidOperationException("the client refused the publish"));

        public async ValueTask ConfirmAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _confirmations);
            if (!Confirms) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // fence-allow: SIMULATED-WORK — a silent broker: only the token ends it
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            OnDisposed?.Invoke();
            return DisposalFails ? ValueTask.FromException(new InvalidOperationException("the disposal failed")) : ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSubscriber : INatsSubscriber
    {
        private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposals;

        public bool DisposalFails { get; set; }

        /// <summary>Runs when the bridge subscribes.</summary>
        public Action? Subscribing { get; set; }

        public int Disposals => Volatile.Read(ref _disposals);
        public Task Subscribed => _subscribed.Task;

        public async IAsyncEnumerable<NatsSubscriberMessage> SubscribeAsync(
            string subject, string? queueGroup, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            _subscribed.TrySetResult();
            Subscribing?.Invoke();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // fence-allow: SIMULATED-WORK — a subscription with no message: only the token ends it
            yield break;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            return DisposalFails ? ValueTask.FromException(new InvalidOperationException("the disposal failed")) : ValueTask.CompletedTask;
        }
    }

    /// <summary>A Push bus the test delivers with, on its own thread.</summary>
    private sealed class HandBus : IPushEventBus, IObservable<PushEvent>, IDisposable
    {
        private TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IObserver<PushEvent>? _observer;

        public Task Subscribed => _subscribed.Task;

        /// <summary>From here on, <see cref="Subscribed"/> is the next subscription's.</summary>
        public void ExpectAnotherSubscription() => _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Runs when the bridge leaves the bus.</summary>
        public Action? WhenUnsubscribed { get; set; }

        /// <summary>Delivers to the bridge even after it left, as a bus does with a delivery already under way.</summary>
        public void Deliver(PushEvent pushEvent) => _observer!.OnNext(pushEvent);

        public ValueTask PublishAsync<TEvent>(TEvent pushEvent, CancellationToken ct = default) where TEvent : PushEvent =>
            ValueTask.CompletedTask;

        public IObservable<PushEvent> AsObservable() => this;

        public IObservable<TEvent> OfType<TEvent>() where TEvent : PushEvent => throw new NotSupportedException();

        public IDisposable Subscribe(IObserver<PushEvent> observer)
        {
            _observer = observer;
            _subscribed.TrySetResult();
            return this;
        }

        public void Dispose() => WhenUnsubscribed?.Invoke();
    }

    /// <summary>Keeps the bridge's own lines at Warning or above; the NATS client's categories are disabled.</summary>
    private sealed class StopLog : ILoggerFactory
    {
        private readonly ConcurrentQueue<(int Id, string Text)> _lines = new();

        public bool ThrowsOnWarning { get; set; }

        /// <summary>Whether a line of the NATS client's own, which is never kept, throws.</summary>
        public bool ThrowsOnTheClientsLines { get; set; }

        public Func<long>? ReadFailed { get; set; }
        public Action? OnStopLine { get; set; }

        /// <summary>The failed count at the moment the stop's line was written.</summary>
        public long? FailedWhenTheLineWasWritten { get; private set; }

        public string[] Warnings => [.. _lines.Select(line => line.Text)];

        public int Count(int eventId) => _lines.Count(line => line.Id == eventId);

        public int StoppedWith(int notSent) =>
            _lines.Count(line => line.Id == StoppedEvent && line.Text.StartsWith($"NATS bridge stopped with {notSent} event(s)", StringComparison.Ordinal));

        public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName.EndsWith(nameof(NatsBridge), StringComparison.Ordinal));

        public void AddProvider(ILoggerProvider provider)
        {
            // a fixed sink: nothing else receives these lines
        }

        public void Dispose()
        {
            // nothing to release: the lines are read after the bridge ended
        }

        private sealed class Sink(StopLog log, bool enabled) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => enabled ? logLevel >= LogLevel.Warning : log.ThrowsOnTheClientsLines;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                if (!enabled) throw new InvalidOperationException("the host's logger failed on a line of the client");
                if (eventId.Id == StoppedEvent)
                {
                    log.FailedWhenTheLineWasWritten = log.ReadFailed?.Invoke();
                    log.OnStopLine?.Invoke();
                }
                log._lines.Enqueue((eventId.Id, formatter(state, exception)));
                if (log.ThrowsOnWarning) throw new InvalidOperationException("the host's logger failed");
            }
        }
    }

    /// <summary>Gives the first connect a socket that no server greets and whose close fails, and every later one a TCP socket.</summary>
    private sealed class FirstSocketFailsToClose : INatsSocketConnectionFactory
    {
        private int _connects;

        public SilentSocket First { get; } = new();

        public async ValueTask<INatsSocketConnection> ConnectAsync(Uri uri, NatsOpts opts, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _connects) == 1) return First;

            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, uri.Port, cancellationToken);
                return new TcpSocket(socket);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public sealed class SilentSocket : INatsSocketConnection
        {
            private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<int> _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _disposals;

            /// <summary>Completes once the client waits for the server's greeting.</summary>
            public Task Reading => _reading.Task;

            public int Disposals => Volatile.Read(ref _disposals);

            public ValueTask<int> SendAsync(ReadOnlyMemory<byte> buffer) => new(buffer.Length);

            public ValueTask<int> ReceiveAsync(Memory<byte> buffer)
            {
                _reading.TrySetResult();
                return new(_received.Task);
            }

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _disposals);
                _received.TrySetResult(0); // the read ends as on a closed socket
                return ValueTask.FromException(new InvalidOperationException("the close failed"));
            }
        }

        private sealed class TcpSocket(Socket socket) : INatsSocketConnection
        {
            public ValueTask<int> SendAsync(ReadOnlyMemory<byte> buffer) => socket.SendAsync(buffer, SocketFlags.None);

            public ValueTask<int> ReceiveAsync(Memory<byte> buffer) => socket.ReceiveAsync(buffer, SocketFlags.None);

            public ValueTask DisposeAsync()
            {
                socket.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>
    /// A NATS-shaped loopback server. The client sends two PINGs of its own when it connects, and they are answered. The
    /// first PING after <see cref="Events"/> events is the stop's: the test decides whether it is answered or the
    /// connection is closed instead.
    /// </summary>
    private sealed class LoopbackNatsServer : IDisposable
    {
        public const int Events = 20;

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _ending = new();
        private readonly ConcurrentBag<Socket> _sockets = [];
        private readonly TaskCompletionSource _stopPing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource[] _subscribed =
            [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
        private int _published;
        private int _connections;

        public LoopbackNatsServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }
        public bool ClosesAtTheStopPing { get; init; }
        public int Published => Volatile.Read(ref _published);
        public int Connections => Volatile.Read(ref _connections);
        public Task StopPing => _stopPing.Task;

        /// <summary>Completes when that connection, the first or the second, has subscribed.</summary>
        public Task Subscribed(int connection) => _subscribed[connection - 1].Task;
        public Task FirstClosed => _firstClosed.Task;

        public void Answer() => _answer.TrySetResult();

        public void Dispose()
        {
            _ending.Cancel();
            _listener.Stop();
            foreach (var socket in _sockets) socket.Dispose();
            _ending.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                for (var connection = 1; ; connection++)
                {
                    var socket = await _listener.AcceptSocketAsync(_ending.Token);
                    _sockets.Add(socket);
                    Interlocked.Increment(ref _connections);
                    _ = ServeAsync(socket, connection);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // the test disposed the server
            }
        }

        private async Task ServeAsync(Socket socket, int connection)
        {
            try
            {
                await using var stream = new NetworkStream(socket, ownsSocket: true);
                await stream.WriteAsync(
                    Encoding.ASCII.GetBytes(
                        $"INFO {{\"server_id\":\"stop\",\"version\":\"2.10.0\",\"proto\":1,\"headers\":true,\"max_payload\":1048576,\"client_id\":{connection}}}\r\n"),
                    _ending.Token);
                using var reader = new StreamReader(stream, Encoding.ASCII);
                while (await reader.ReadLineAsync(_ending.Token) is { } line)
                {
                    if (line.StartsWith("PUB ", StringComparison.Ordinal)) Interlocked.Increment(ref _published);
                    if (line.StartsWith("SUB asterisk.sdk.stop.", StringComparison.Ordinal)) _subscribed[connection - 1].TrySetResult();
                    if (line != "PING") continue;
                    if (connection == 1 && Published == Events)
                    {
                        _stopPing.TrySetResult();
                        if (ClosesAtTheStopPing) return;
                        await _answer.Task.WaitAsync(_ending.Token);
                    }
                    await stream.WriteAsync("PONG\r\n"u8.ToArray(), _ending.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // the client reset the connection, or the test disposed the server
            }
            finally
            {
                if (connection == 1) _firstClosed.TrySetResult();
            }
        }
    }
}
