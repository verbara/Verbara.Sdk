using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Client;
using Verbara.Sdk.Ari.Internal;
using Verbara.Sdk.Ari.Tests.TestSupport;
using Verbara.Sdk.Enums;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ari.Tests.Client;

/// <summary>
/// What an ARI client delivers from the events it has buffered when its caller ends it, and how what it does not
/// deliver is counted. A caller's <c>DisposeAsync</c> or <c>DisconnectAsync</c> delivers no buffered event after the
/// dispatch in progress, waits for that dispatch only, and reports the rest once: one Warning and one measurement
/// on <c>ari.events.dropped</c> tagged <c>reason=caller_ending</c>. A loss nobody asked for still delivers every
/// buffered event, in order. The buffer belongs to one connection, with one consumer. A full buffer's discards are
/// counted, tagged <c>reason=buffer_full</c>.
/// </summary>
/// <remarks>
/// <para>
/// Measured before the rule (20 and 200 buffered events behind a held dispatch, 10 runs each): a disposal delivered
/// every one of them after it was called and waited for all of them, 5.0 s for 20 at 250 ms each and 50.0 s for 200;
/// a disconnect returned at once while every buffered event kept reaching the observers; and a client connected
/// again after a disconnect read its buffer with two consumers, out of order in half of the runs.
/// </para>
/// <para>
/// A dispatch is held on a gate inside the observer's first <c>OnNext</c>. The gate is opened only once the client's
/// event pump has been told to stop, read through reflection on the pump's private <c>_cts</c>, so a delivery after
/// that point is one the rule forbids, never one that raced the ending. The pump is reached through the client's
/// private <c>_pump</c> field, also by reflection. Every wait is bounded by <see cref="WaitLimit"/>.
/// </para>
/// </remarks>
[Collection(AriEventsDroppedGroup.Name)]
public sealed class AriClientEventDeliveryTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private const int Buffered = 20;

    private static readonly FieldInfo PumpField =
        typeof(AriClient).GetField("_pump", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly FieldInfo ConnectionGateField =
        typeof(AriClient).GetField("_connectionGate", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly FieldInfo SocketField =
        typeof(AriClient).GetField("_webSocket", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly FieldInfo SourceField =
        typeof(AriClient).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly FieldInfo PumpStopField =
        typeof(AriEventPump).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly FieldInfo PumpConsumerField =
        typeof(AriEventPump).GetField("_consumerTask", BindingFlags.NonPublic | BindingFlags.Instance)!;

    [Fact]
    public async Task DisposeAsync_ShouldDeliverNoneOfTheBufferedEvents_WhenAnObserverIsHeld()
    {
        await using var peer = new EventPeer(Buffered + 1);
        using var observer = new GatedObserver();
        var sut = new AriClient(Options(peer.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        var pump = await HeldWithBufferedAsync(sut, observer, Buffered);

        observer.MarkEnding();
        var dispose = sut.DisposeAsync().AsTask();
        var stopped = await StopRequestedAsync(pump, dispose);
        var returnedWhileHeld = dispose.IsCompleted;
        observer.Open();
        await dispose.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            stopped.Should().BeTrue("the disposal tells the pump to stop");
            returnedWhileHeld.Should().BeFalse("the disposal waits for the dispatch in progress");
            observer.AfterEnding.Should().Be(0, "no buffered event is delivered after the caller's ending");
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldReportTheDroppedEventsOnce_WhenEventsAreBuffered()
    {
        using var dropped = new DroppedCapture();
        await using var peer = new EventPeer(Buffered + 1);
        using var observer = new GatedObserver();
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(peer.Port), logger);
        using var subscription = sut.Subscribe(observer);
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        var pump = await HeldWithBufferedAsync(sut, observer, Buffered);

        var dispose = sut.DisposeAsync().AsTask();
        await StopRequestedAsync(pump, dispose);
        observer.Open();
        await dispose.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            dropped.Tagged("caller_ending").Should().Equal([(long)Buffered], "one measurement carries the count");
            logger.Entries.Where(e => e.EventId.Name == "EventsDiscardedOnCallerEnding")
                .Should().ContainSingle("the count is logged once").Which.Level.Should().Be(LogLevel.Warning);
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldReportNothing_WhenNothingIsBuffered()
    {
        // Control: nothing buffered, nothing reported, with or without the rule.
        using var dropped = new DroppedCapture();
        await using var peer = new EventPeer(1);
        using var observer = new GatedObserver();
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(peer.Port), logger);
        using var subscription = sut.Subscribe(observer);
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        await HeldWithBufferedAsync(sut, observer, 0);

        var dispose = sut.DisposeAsync().AsTask();
        observer.Open();
        await dispose.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            dropped.Tagged("caller_ending").Should().BeEmpty();
            logger.Entries.Should().NotContain(e => e.EventId.Name == "EventsDiscardedOnCallerEnding");
        }
    }

    [Fact]
    public async Task DisconnectAsync_ShouldDeliverNoneOfTheBufferedEvents_WhenAnObserverIsHeld()
    {
        using var dropped = new DroppedCapture();
        await using var peer = new EventPeer(Buffered + 1);
        using var observer = new GatedObserver();
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(peer.Port), logger);
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var pump = await HeldWithBufferedAsync(sut, observer, Buffered);

            observer.MarkEnding();
            var disconnect = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            var stopped = await StopRequestedAsync(pump, disconnect);
            var returnedWhileHeld = disconnect.IsCompleted;
            observer.Open();
            await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await WaitForAsync(() => observer.Total == Buffered + 1 || ((Task?)PumpConsumerField.GetValue(pump))?.IsCompleted == true);

            using (new AssertionScope())
            {
                stopped.Should().BeTrue("the disconnect releases the connection's buffer");
                returnedWhileHeld.Should().BeFalse("the disconnect waits for the dispatch in progress");
                observer.AfterEnding.Should().Be(0, "no buffered event is delivered after the caller's disconnect");
                dropped.Tagged("caller_ending").Should().Equal([(long)Buffered]);
                logger.Entries.Should().ContainSingle(e => e.EventId.Name == "EventsDiscardedOnCallerEnding");
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldNotReportTheDropsAgain_WhenTheClientWasDisconnectedFirst()
    {
        using var dropped = new DroppedCapture();
        await using var peer = new EventPeer(Buffered + 1);
        using var observer = new GatedObserver();
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(peer.Port), logger);
        using var subscription = sut.Subscribe(observer);
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        var pump = await HeldWithBufferedAsync(sut, observer, Buffered);

        observer.MarkEnding();
        var disconnect = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
        await StopRequestedAsync(pump, disconnect);
        var dispose = sut.DisposeAsync().AsTask();
        observer.Open();
        await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
        await dispose.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            dropped.Tagged("caller_ending").Should().Equal(
                [(long)Buffered - observer.AfterEnding], "the drops are reported once in total, with what was not delivered");
            logger.Entries.Where(e => e.EventId.Name == "EventsDiscardedOnCallerEnding").Should().ContainSingle();
            observer.AfterEnding.Should().Be(0);
        }
    }

    [Fact]
    public async Task DisconnectAsync_ShouldNotWaitForTheCallingDispatch_WhenAnObserverCallsItFromItsOnNext()
    {
        // An observer that ends the client from inside its own OnNext and blocks on it. The disconnect does not wait
        // for that dispatch, which is waiting for it; the buffer behind it is released, and reported, once the
        // dispatch has returned.
        using var dropped = new DroppedCapture();
        await using var peer = new EventPeer(Buffered + 1);
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(peer.Port), logger);
        using var observer = new DisconnectingObserver(sut);
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var returned = await observer.Disconnected.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var reported = await WaitForAsync(() => dropped.Tagged("caller_ending").Count == 1);

            using (new AssertionScope())
            {
                returned.Should().BeTrue("the disconnect returned while the dispatch that called it was still running");
                sut.State.Should().Be(AriConnectionState.Disconnected);
                reported.Should().BeTrue("the buffer behind the calling dispatch is reported once that dispatch returned");
                observer.Total.Should().Be(1, "no buffered event is delivered after the caller's disconnect");
            }
        }
        finally
        {
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task EventLoop_ShouldDeliverEveryBufferedEventInOrder_WhenTheConnectionIsLost()
    {
        // Control: a loss nobody asked for keeps delivering the buffer, in the order received.
        await using var peer = new EventPeer(Buffered + 1, closeAfterSending: true);
        using var observer = new GatedObserver();
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(peer.Port, autoReconnect: true), logger);
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await HeldWithBufferedAsync(sut, observer, Buffered);

            peer.Close();
            (await WaitForAsync(() => sut.State == AriConnectionState.Reconnecting)).Should().BeTrue("the socket dropped");
            observer.Open();
            var all = await WaitForAsync(() => observer.Total == Buffered + 1);

            using (new AssertionScope())
            {
                all.Should().BeTrue("every buffered event is delivered after a loss");
                observer.Indexes.Should().Equal(Enumerable.Range(0, Buffered + 1), "in the order the far end sent them");
                logger.Entries.Should().NotContain(e => e.EventId.Name == "EventsDiscardedOnCallerEnding");
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldReadTheNewConnectionWithOneConsumer_WhenCalledAgainAfterADisconnect()
    {
        const int events = 50;
        await using var peer = new EventPeer(0, secondConnectionEvents: events);
        using var observer = new GatedObserver(holdFirst: false);
        var sut = new AriClient(Options(peer.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var firstConsumer = ConsumerOf(sut);
            await sut.DisconnectAsync(TestContext.Current.CancellationToken);
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var secondConsumer = ConsumerOf(sut);
            var all = await WaitForAsync(() => observer.Total == events);
            var firstEnded = await BoundedWait.WhenAnyAsync(firstConsumer, token => Task.Delay(WaitLimit, token)) == firstConsumer; // fence-allow: GUARD-TIMEOUT — bounds a wait on a task that should already have ended

            using (new AssertionScope())
            {
                firstEnded.Should().BeTrue("the first connection's consumer ended with its disconnect");
                secondConsumer.IsCompleted.Should().BeFalse("the new connection is read by its own consumer");
                all.Should().BeTrue();
                observer.Indexes.Should().Equal(Enumerable.Range(0, events), "each event once, in order");
            }
        }
        finally
        {
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// A connect made after a loss does not wait for the events the lost connection left: it is ready at once, and its own
    /// events are delivered after those, in order and one at a time. Its token has bounded the dial and nothing after it.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldReturnConnectedAndDeliverAfterTheLostConnection_WhenThatOneIsStillDelivering()
    {
        const int events = 5;
        await using var farEnd = new AriFarEnd();
        using var observer = new GatedObserver();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        using var callers = new CancellationTokenSource();
        try
        {
            await LoseBehindAHeldDispatchAsync(sut, farEnd, observer);

            var connect = sut.ConnectAsync(callers.Token).AsTask();
            var returned = await CompletesAsync(connect);
            var whileHeld = sut.State;
            var deliveredWhileHeld = observer.Total;
            await callers.CancelAsync();
            await farEnd.WhenUpgraded(2).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await SendAsync(farEnd, Buffered + 1, events);
            observer.Open();
            var all = await WaitForAsync(() => observer.Total == Buffered + 1 + events);

            using (new AssertionScope())
            {
                returned.Should().BeTrue("the connect does not wait for the lost connection's events");
                whileHeld.Should().Be(AriConnectionState.Connected);
                deliveredWhileHeld.Should().Be(1, "premise: the lost connection's first event is still being handled");
                all.Should().BeTrue("nothing is lost, and cancelling the token after the connect ends nothing");
                observer.Indexes.Should().Equal(Enumerable.Range(0, Buffered + 1 + events), "the lost connection's events come first");
                observer.MostAtOnce.Should().Be(1);
                sut.State.Should().Be(AriConnectionState.Connected);
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>An observer that, on an event of the lost connection, waits for the client to be connected again sees it connected.</summary>
    [Fact]
    public async Task ConnectAsync_ShouldLetAnObserverSeeItConnected_WhenThatObserverWaitsForItInsideALostConnectionsEvent()
    {
        await using var farEnd = new AriFarEnd();
        AriClient? client = null;
        bool? seen = null;
        using var observer = new GatedObserver(afterHold: () => seen = SpinWait.SpinUntil(() => client!.IsConnected, WaitLimit)); // fence-allow: LOOP-DRIVER — the observer under test polls the state, as a consumer does; bounded by WaitLimit
        var sut = client = new AriClient(Options(farEnd.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        try
        {
            await LoseBehindAHeldDispatchAsync(sut, farEnd, observer);

            var connect = sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
            observer.Open();
            await connect.WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);
            var all = await WaitForAsync(() => observer.Total == Buffered + 1);

            using (new AssertionScope())
            {
                seen.Should().BeTrue("the connect does not wait for the observer that is waiting for it");
                all.Should().BeTrue();
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>The same observer can make the connect itself, and block on it.</summary>
    [Fact]
    public async Task ConnectAsync_ShouldReturn_WhenAnObserverBlocksOnItInsideALostConnectionsEvent()
    {
        await using var farEnd = new AriFarEnd();
        AriClient? client = null;
        var returned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observer = new GatedObserver(afterHold: () => returned.SetResult(client!.ConnectAsync().AsTask().Wait(WaitLimit)));
        var sut = client = new AriClient(Options(farEnd.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        try
        {
            await LoseBehindAHeldDispatchAsync(sut, farEnd, observer);
            observer.Open();

            (await returned.Task.WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken))
                .Should().BeTrue("the connect does not wait for the event it was called from");
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// A caller that ends the client while the new connection still delivers the lost one's events ends that delivery too: as
    /// with the events of the connection itself, the event being handled is waited for and nothing follows it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ending_ShouldDeliverNothingOfTheLostConnectionOnceItReturns_WhenANewConnectionIsStillDeliveringIt(bool dispose)
    {
        using var dropped = new DroppedCapture();
        await using var farEnd = new AriFarEnd();
        using var observer = new GatedObserver();
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(farEnd.Port), logger);
        using var subscription = sut.Subscribe(observer);
        try
        {
            var lost = await LoseBehindAHeldDispatchAsync(sut, farEnd, observer);
            var connect = sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
            (await WaitForAsync(() => !ReferenceEquals(PumpField.GetValue(sut), lost))).Should().BeTrue("premise: the second dial is over");

            observer.MarkEnding();
            var ending = dispose ? sut.DisposeAsync().AsTask() : sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            var stopped = await StopRequestedAsync(lost, ending);
            var returnedWhileHeld = ending.IsCompleted;
            observer.Open();
            await ending.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await Record.ExceptionAsync(() => connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            await Record.ExceptionAsync(() => ((Task)PumpConsumerField.GetValue(lost)!).WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            using (new AssertionScope())
            {
                stopped.Should().BeTrue("the ending reaches the lost connection's buffer through the new connection's");
                returnedWhileHeld.Should().BeFalse("the ending waits for the event being handled");
                observer.AfterEnding.Should().Be(0, "no event of the lost connection follows the ending");
                dropped.Tagged("caller_ending").Should().Equal([(long)Buffered], "what it did not deliver is reported once");
                logger.Entries.Should().ContainSingle(e => e.EventId.Name == "EventsDiscardedOnCallerEnding");
                sut.State.Should().Be(AriConnectionState.Disconnected);
                PumpField.GetValue(sut).Should().BeNull();
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// Connections can be lost faster than an observer handles their events. Each one's events wait for the previous ones',
    /// and an ending reaches all of them.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_ShouldKeepTheOrderAndTheEndingAcrossEveryLostConnection_WhenASecondOneIsLostToo(bool end)
    {
        const int events = 3;
        using var dropped = new DroppedCapture();
        await using var farEnd = new AriFarEnd();
        using var observer = new GatedObserver();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        try
        {
            var first = await LoseBehindAHeldDispatchAsync(sut, farEnd, observer);
            (await CompletesAsync(sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask()))
                .Should().BeTrue("the second connect does not wait for the first connection's events");
            await farEnd.WhenUpgraded(2).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await SendAsync(farEnd, Buffered + 1, events);
            (await WaitForAsync(() => ((AriEventPump)PumpField.GetValue(sut)!).PendingCount == events)).Should().BeTrue();
            farEnd.Drop();
            await sut.EventLoop!.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(3).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await SendAsync(farEnd, Buffered + 1 + events, events);
            var third = (AriEventPump)PumpField.GetValue(sut)!;
            (await WaitForAsync(() => third.PendingCount == events)).Should().BeTrue();

            if (end)
            {
                var disconnect = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
                var stopped = await StopRequestedAsync(first, disconnect);
                observer.Open();
                await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

                using (new AssertionScope())
                {
                    stopped.Should().BeTrue("the ending reaches the first connection's buffer");
                    observer.Indexes.Should().Equal([0], "only the event being handled was delivered");
                    dropped.Tagged("caller_ending").Should().Equal([(long)(Buffered + (2 * events))], "all three buffers, reported once");
                }
            }
            else
            {
                observer.Open();
                await WaitForAsync(() => observer.Total == Buffered + 1 + (2 * events));

                using (new AssertionScope())
                {
                    observer.Indexes.Should().Equal(Enumerable.Range(0, Buffered + 1 + (2 * events)));
                    observer.MostAtOnce.Should().Be(1);
                }
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>A client that loses connection after connection does not keep what it delivered of each of them.</summary>
    [Fact]
    public async Task ConnectAsync_ShouldLetGoOfALostConnectionsBuffer_WhenItsEventsHaveBeenDelivered()
    {
        await using var farEnd = new AriFarEnd();
        using var observer = new GatedObserver();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        try
        {
            var lost = await LoseAndForgetAsync(sut, farEnd, observer);
            await sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            observer.Open();
            await farEnd.WhenUpgraded(2).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await SendAsync(farEnd, Buffered + 1, 1);
            (await WaitForAsync(() => observer.Total == Buffered + 2)).Should().BeTrue("the new connection is delivering");

            var collected = await WaitForAsync(() =>
            {
                _ = GC.GetTotalMemory(forceFullCollection: true);
                return !lost.IsAlive;
            });

            collected.Should().BeTrue("nothing holds the lost connection's buffer once it has been delivered");
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// A disconnect made from inside an observer's event does not wait for that event. A connection made after it does not
    /// deliver until that event has been handled: an observer never gets two events at once.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldNotDeliverDuringAnEarlierEvent_WhenAnObserverDisconnectedFromInsideThatEvent()
    {
        await using var farEnd = new AriFarEnd();
        AriClient? client = null;
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stillHandling = new ThreadHold();
        using var observer = new GatedObserver(afterHold: () =>
        {
            client!.DisconnectAsync().AsTask().Wait(WaitLimit);
            client.ConnectAsync().AsTask().Wait(WaitLimit);
            reconnected.SetResult();
            stillHandling.Hold(WaitLimit * 3);
        });
        var sut = client = new AriClient(Options(farEnd.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await SendAsync(farEnd, 0, 1);
            await observer.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            observer.Open();
            await reconnected.Task.WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(2).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await SendAsync(farEnd, 1, 1);
            await WaitForAsync(() => observer.Total == 2 || ((AriEventPump)PumpField.GetValue(sut)!).PendingCount == 1);
            var whileHandling = observer.Total;
            stillHandling.Release();
            var delivered = await WaitForAsync(() => observer.Total == 2);

            using (new AssertionScope())
            {
                whileHandling.Should().Be(1, "the new connection's event waits for the one being handled");
                delivered.Should().BeTrue("and is delivered after it");
                observer.MostAtOnce.Should().Be(1);
            }
        }
        finally
        {
            stillHandling.Free();
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// The same when the disconnect came from elsewhere and the caller connects again without waiting for it: the new
    /// connection waits for the event the disconnect has still to wait for, and keeps its own state when that disconnect
    /// returns. It holds from the disconnect's request on, also while it is still waiting for Asterisk to answer its close, and
    /// after a second disconnect, which finds no buffer to end.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ConnectAsync_ShouldNotDeliverDuringAnEarlierEvent_WhenTheDisconnectIsStillWaitingForThatEvent(bool closeAnswered, bool disconnectedTwice)
    {
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (closeAnswered)
            answer.SetResult();
        await using var farEnd = new AriFarEnd { BeforeCloseAnswer = connection => connection == 1 ? answer.Task : Task.CompletedTask };
        using var observer = new GatedObserver();
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(farEnd.Port), logger);
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await SendAsync(farEnd, 0, 1);
            await observer.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var held = (AriEventPump)PumpField.GetValue(sut)!;
            var disconnect = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            // The release is what refuses a write to the buffer, and the last thing the disconnect waits for.
            if (closeAnswered)
                (await WaitForAsync(() => !held.TryEnqueue(new AriEvent { Type = "Probe-99" }))).Should().BeTrue("premise: the disconnect waits for the observer");
            var again = disconnectedTwice ? sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask() : Task.CompletedTask;
            await sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(2).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await SendAsync(farEnd, 1, 1);
            await WaitForAsync(() => observer.Total == 2 || ((AriEventPump)PumpField.GetValue(sut)!).PendingCount == 1);
            var whileHandling = observer.Total;
            observer.Open();
            answer.TrySetResult();
            await Task.WhenAll(disconnect, again).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var delivered = await WaitForAsync(() => observer.Total == 2);

            using (new AssertionScope())
            {
                whileHandling.Should().Be(1, "the new connection's event waits for the one being handled");
                delivered.Should().BeTrue("and is delivered after it");
                observer.MostAtOnce.Should().Be(1);
                sut.State.Should().Be(AriConnectionState.Connected, "the state is the newer connect's by then");
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// A caller that connects again without waiting for its disconnect has two connections for a moment: the one that is
    /// closing, still read for Asterisk's answer, and the new one. What the first still receives, and its end, change nothing
    /// for the second: it is not dialled again, released, read by the other's loop or read as disconnected.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ConnectAsync_ShouldKeepTheNewConnection_WhenTheDisconnectedOneEndsAfterIt(bool autoReconnect, bool receivesMeanwhile)
    {
        const int events = 5;
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var farEnd = new AriFarEnd { BeforeCloseAnswer = connection => connection == 1 ? answer.Task : Task.CompletedTask };
        using var observer = new GatedObserver(holdFirst: false);
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(farEnd.Port, autoReconnect), logger);
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(1).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var firstLoop = sut.EventLoop!;
            var firstSocket = (ClientWebSocket)SocketField.GetValue(sut)!;
            var firstSource = (CancellationTokenSource)SourceField.GetValue(sut)!;
            var disconnect = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            await sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(2).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var stillClosing = !firstLoop.IsCompleted && !disconnect.IsCompleted;
            if (receivesMeanwhile)
            {
                await farEnd.SendAsync("Probe-99", connection: 1);
                (await WaitForAsync(() => logger.Entries.Count(e => e.EventId.Name == "EventReceived") == 1 || firstLoop.IsCompleted))
                    .Should().BeTrue("premise: the first connection has received the event");
            }

            answer.SetResult();
            await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var fault = await Record.ExceptionAsync(() => SendAsync(farEnd, 0, events));
            var all = await WaitForAsync(() => observer.Total == events);

            using (new AssertionScope())
            {
                stillClosing.Should().BeTrue("premise: the disconnect was waiting for the answer to its close");
                fault.Should().BeNull("the new connection is still open");
                all.Should().BeTrue("and still read");
                observer.Indexes.Should().Equal(Enumerable.Range(0, events), "by one loop, and only its own events are delivered");
                sut.State.Should().Be(AriConnectionState.Connected);
                sut.EventLoop!.IsCompleted.Should().BeFalse();
                firstLoop.IsCompleted.Should().BeTrue("the ended connection's loop is over");
                FluentActions.Invoking(() => firstSource.Token).Should().Throw<ObjectDisposedException>("and has released what it ran on");
                (await Record.ExceptionAsync(() => firstSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None)))
                    .Should().BeOfType<ObjectDisposedException>();
                logger.Entries.Should().NotContain(e => e.EventId.Name == "Reconnecting", "a disconnect does not reconnect");
                farEnd.Dials.Should().Be(2);
            }
        }
        finally
        {
            answer.TrySetResult();
            await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// The same when the disconnected connection was lost before, and is about to dial again as the caller asks: it dials
    /// nothing, and the new connection keeps its place.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldKeepTheNewConnection_WhenTheDisconnectedOneWasAboutToDialAgain()
    {
        await using var farEnd = new AriFarEnd();
        using var observer = new GatedObserver(holdFirst: false);
        var redial = new ThreadHold();
        var logger = new RecordingLogger { OnReconnecting = () => redial.Hold(WaitLimit * 3) };
        var sut = new AriClient(RedialOptions(farEnd.Port), logger);
        using var subscription = sut.Subscribe(observer);
        var disconnecting = new ThreadHold();
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(1).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var firstLoop = sut.EventLoop!;
            farEnd.Drop();
            await redial.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var disconnect = await DisconnectHeldAfterItsRequestAsync(sut, disconnecting);
            await sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(2).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            redial.Release();
            var ended = await CompletesAsync(firstLoop);
            disconnecting.Release();
            await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await SendAsync(farEnd, 0, 1);
            var delivered = await WaitForAsync(() => observer.Total == 1);

            using (new AssertionScope())
            {
                ended.Should().BeTrue("the disconnect's request is enough to end the loop");
                farEnd.Dials.Should().Be(2, "it does not dial again");
                delivered.Should().BeTrue();
                sut.State.Should().Be(AriConnectionState.Connected);
            }
        }
        finally
        {
            redial.Free();
            disconnecting.Free();
            await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>However a redial under way ends, once its connection was disconnected the state is the newer connect's.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 0, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 1, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 0, true)]
    public async Task ConnectAsync_ShouldKeepItsState_WhenTheDisconnectedConnectionsRedialFailsAfterIt(HttpStatusCode status, int maxAttempts, bool backoffFails)
    {
        await using var farEnd = new AriFarEnd { DialStatus = dial => dial == 2 ? (int)status : 101 };
        var clock = new HookedClock();
        var options = RedialOptions(farEnd.Port, maxAttempts);
        var sut = new AriClient(options, new RecordingLogger()) { TimeProvider = clock };
        var redial = new ThreadHold();
        var disconnecting = new ThreadHold();
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(1).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var firstLoop = sut.EventLoop!;
            clock.OnNextRelease = () => redial.Hold(WaitLimit * 3);
            farEnd.Drop();
            await redial.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var disconnect = await DisconnectHeldAfterItsRequestAsync(sut, disconnecting);
            await sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            if (backoffFails)
                options.Value.ReconnectInitialDelay = TimeSpan.FromSeconds(-1);

            redial.Release();
            var ended = await CompletesAsync(firstLoop);
            var state = sut.State;
            disconnecting.Release();
            await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                ended.Should().BeTrue("premise: the failed redial ended the loop");
                state.Should().Be(AriConnectionState.Connected);
                sut.State.Should().Be(AriConnectionState.Connected);
                farEnd.Dials.Should().Be(3);
            }
        }
        finally
        {
            redial.Free();
            disconnecting.Free();
            await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// A connect made while another has not returned is refused, as an AMI connection refuses it: it dials nothing, and the
    /// first goes on and ends as if it had been alone.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_ShouldThrowInvalidOperationAndDialNothing_WhenAnEarlierConnectHasNotReturned(bool autoReconnect)
    {
        await using var farEnd = new AriFarEnd();
        using var observer = new GatedObserver(holdFirst: false);
        var clock = new HookedClock();
        var sut = new AriClient(Options(farEnd.Port, autoReconnect), new RecordingLogger()) { TimeProvider = clock };
        using var subscription = sut.Subscribe(observer);
        var dialled = new ThreadHold();
        clock.OnNextRelease = () => dialled.Hold(WaitLimit * 3);
        try
        {
            var first = sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
            await dialled.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            var fault = await Record.ExceptionAsync(() => sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            var whileConnecting = sut.State;
            dialled.Release();
            await first.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await SendAsync(farEnd, 0, 1);
            var delivered = await WaitForAsync(() => observer.Total == 1);
            var dials = farEnd.Dials;
            await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);
            var closed = await farEnd.WhenEnded(1).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                fault.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("Connecting");
                whileConnecting.Should().Be(AriConnectionState.Connecting, "the refused connect writes no state");
                delivered.Should().BeTrue("the first connection is read");
                dials.Should().Be(1, "only one of the two dials");
                closed.Should().BeTrue("and the disposal closes it");
            }
        }
        finally
        {
            dialled.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// A connect made on a connected client takes the live connection's place: that one is closed with a close frame before the
    /// new one is dialled, its events still buffered are delivered first, and it neither reconnects nor writes the state.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_ShouldCloseTheLiveConnectionFirst_WhenTheClientIsConnected(bool autoReconnect)
    {
        const int events = 5;
        var dialsAtClose = 0;
        AriFarEnd? peer = null;
        await using var farEnd = new AriFarEnd
        {
            BeforeCloseAnswer = _ =>
            {
                Interlocked.CompareExchange(ref dialsAtClose, peer!.Dials, 0);
                return Task.CompletedTask;
            },
        };
        peer = farEnd;
        using var observer = new GatedObserver();
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(farEnd.Port, autoReconnect), logger);
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await SendAsync(farEnd, 0, Buffered + 1);
            await HeldWithBufferedAsync(sut, observer, Buffered);
            var firstLoop = sut.EventLoop!;

            await sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(2).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var firstEnded = farEnd.WhenEnded(1);
            var closed = await CompletesAsync(firstEnded) && await firstEnded;
            var firstLoopOver = firstLoop.IsCompleted;
            await SendAsync(farEnd, Buffered + 1, events);
            observer.Open();
            var all = await WaitForAsync(() => observer.Total == Buffered + 1 + events);

            using (new AssertionScope())
            {
                closed.Should().BeTrue("the live connection is closed, with a close frame");
                dialsAtClose.Should().Be(1, "before the new one is dialled");
                firstLoopOver.Should().BeTrue();
                all.Should().BeTrue("and nothing it had received is lost");
                observer.Indexes.Should().Equal(Enumerable.Range(0, Buffered + 1 + events));
                observer.MostAtOnce.Should().Be(1);
                logger.Entries.Should().NotContain(e => e.EventId.Name == "Reconnecting");
                farEnd.Dials.Should().Be(2);
                sut.State.Should().Be(AriConnectionState.Connected);
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>An ending that lands while a connect still closes the connection it replaces ends both, and nothing is dialled.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ending_ShouldEndBothConnections_WhenAConnectIsStillClosingTheEarlierOne(bool dispose)
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var farEnd = new AriFarEnd
        {
            BeforeCloseAnswer = _ =>
            {
                closing.TrySetResult();
                return answer.Task;
            },
        };
        // The bound never runs: only the ending can end the wait for the answer.
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger()) { TimeProvider = new FakeTimeProvider() };
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var firstLoop = sut.EventLoop!;
            var connect = sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
            await closing.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            var ending = dispose ? sut.DisposeAsync().AsTask() : sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            var returned = await CompletesAsync(ending);
            var fault = await Record.ExceptionAsync(() => connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            using (new AssertionScope())
            {
                returned.Should().BeTrue();
                fault.Should().BeAssignableTo<OperationCanceledException>();
                firstLoop.IsCompleted.Should().BeTrue("the replaced connection's loop is over when the ending returns");
                farEnd.Dials.Should().Be(1);
                sut.State.Should().Be(AriConnectionState.Disconnected);
            }
        }
        finally
        {
            answer.TrySetResult();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// With nothing reconnecting it, a connection lost without a close frame leaves the client disconnected, as one Asterisk
    /// closes does, and the events it had received are still delivered.
    /// </summary>
    [Fact]
    public async Task EventLoop_ShouldLeaveStateDisconnected_WhenTheConnectionIsLostWithoutAClose()
    {
        await using var farEnd = new AriFarEnd();
        using var observer = new GatedObserver();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        try
        {
            await LoseBehindAHeldDispatchAsync(sut, farEnd, observer);
            var state = sut.State;
            observer.Open();
            var all = await WaitForAsync(() => observer.Total == Buffered + 1);

            using (new AssertionScope())
            {
                state.Should().Be(AriConnectionState.Disconnected, "no events loop runs and nothing dials again");
                sut.IsConnected.Should().BeFalse();
                all.Should().BeTrue();
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>What a lost connection ran on is released by the connect that follows it, not left to the garbage collector.</summary>
    [Fact]
    public async Task ConnectAsync_ShouldReleaseTheLostConnectionsSource_WhenItsLoopIsOver()
    {
        await using var farEnd = new AriFarEnd();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(1).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var lost = (CancellationTokenSource)SourceField.GetValue(sut)!;
            farEnd.Drop();
            await sut.EventLoop!.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            await sut.ConnectAsync(TestContext.Current.CancellationToken);

            lost.Invoking(source => source.Token).Should().Throw<ObjectDisposedException>();
        }
        finally
        {
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// However many endings a caller makes, each returns only once the event being handled has been, and the stream is
    /// completed after it: also when the first ending was called from inside that event and did not wait for it.
    /// </summary>
    [Theory]
    [InlineData("disconnect", true)]
    [InlineData("disconnect", false)]
    [InlineData("disconnect-inside", true)]
    [InlineData("disconnect-inside", false)]
    [InlineData("dispose", true)]
    public async Task SecondEnding_ShouldWaitForTheEventBeingHandled_WhenAnEarlierEndingIsStillWaiting(string earlier, bool dispose)
    {
        await using var farEnd = new AriFarEnd();
        AriClient? client = null;
        using var observer = new GatedObserver(beforeHold: earlier == "disconnect-inside"
            ? () => client!.DisconnectAsync().AsTask().Wait(WaitLimit)
            : null);
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        client = sut;
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var pump = (AriEventPump)PumpField.GetValue(sut)!;
            await SendAsync(farEnd, 0, 1);
            await observer.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var first = earlier switch
            {
                "disconnect" => sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask(),
                "dispose" => sut.DisposeAsync().AsTask(),
                _ => Task.CompletedTask,
            };
            // The release is what refuses a write to the buffer, and the last thing the first ending waits for.
            (await WaitForAsync(() => !pump.TryEnqueue(new AriEvent { Type = "Probe-99" }))).Should().BeTrue("premise: the first ending waits for the observer");

            // Everything but the event is over, so the second ending reaches its wait, or its end, before it yields.
            var second = dispose ? sut.DisposeAsync().AsTask() : sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            var returnedMeanwhile = second.IsCompleted;
            observer.Open();
            await Task.WhenAll(first, second).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                returnedMeanwhile.Should().BeFalse("the event is still being handled");
                observer.CompletedWhileHandling.Should().BeFalse("the end of the stream comes after the last event");
                observer.Completions.Should().Be(1);
                observer.Total.Should().Be(1);
                sut.State.Should().Be(AriConnectionState.Disconnected);
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// A disposal called from inside an event does not wait for that event, and completes the stream once it has returned: an
    /// observer still to be handed that event gets it before the end.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_ShouldReturnAndCompleteTheStreamAfterTheEvent_WhenCalledFromInsideIt()
    {
        await using var farEnd = new AriFarEnd();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        bool? returned = null;
        using var disposing = new GatedObserver(beforeHold: () => returned = sut.DisposeAsync().AsTask().Wait(WaitLimit));
        using var later = new GatedObserver(holdFirst: false);
        using var subscription = sut.Subscribe(disposing);
        using var laterSubscription = sut.Subscribe(later);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await SendAsync(farEnd, 0, 1);
            await disposing.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            disposing.Open();
            var completed = await WaitForAsync(() => later.Completions == 1 && disposing.Completions == 1);

            using (new AssertionScope())
            {
                returned.Should().BeTrue("the disposal does not wait for the event that called it");
                completed.Should().BeTrue();
                disposing.CompletedWhileHandling.Should().BeFalse();
                later.Total.Should().Be(1);
                later.EventsAfterCompletion.Should().Be(0, "nothing follows the end of the stream");
            }
        }
        finally
        {
            disposing.Free();
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldReturn_WhenAnObserverBlocksOnAnotherDisposalInsideTheCompletion()
    {
        var sut = new AriClient(Options(1), new RecordingLogger());
        bool? returned = null;
        using var observer = new GatedObserver(onCompleted: () => returned = sut.DisposeAsync().AsTask().Wait(WaitLimit));
        using var subscription = sut.Subscribe(observer);

        await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);

        returned.Should().BeTrue("the second disposal does not wait for the one whose completion called it");
    }

    /// <summary>
    /// A second ending leaves the close to the first: the close frame goes out, and Asterisk's answer is still waited for.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SecondEnding_ShouldNotSuppressTheCloseFrame_WhenADisconnectHasNotSentItYet(bool dispose)
    {
        await using var farEnd = new AriFarEnd();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        var disconnecting = new ThreadHold();
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(1).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var first = await DisconnectHeldAfterItsRequestAsync(sut, disconnecting);

            var second = dispose ? sut.DisposeAsync().AsTask() : sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            var returnedMeanwhile = second.IsCompleted;
            disconnecting.Release();
            await Task.WhenAll(first, second).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var closed = await farEnd.WhenEnded(1).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                returnedMeanwhile.Should().BeFalse("the first ending has not closed the connection yet");
                closed.Should().BeTrue("an ending on an open connection sends a close frame");
            }
        }
        finally
        {
            disconnecting.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// The same with the calls the other way round: the disposal is asked for first, and the disconnect lands before the
    /// disposal has acted. The close frame still goes out.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_ShouldNotSuppressTheCloseFrame_WhenADisconnectLandsBeforeItActs()
    {
        await using var farEnd = new AriFarEnd();
        var disposing = new ThreadHold();
        var disconnecting = new ThreadHold();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger()) { DisposalRequested = () => disposing.Hold(WaitLimit * 3) };
        var disposal = Task.CompletedTask;
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(1).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var loop = sut.EventLoop!;
            disposal = Task.Run(() => sut.DisposeAsync().AsTask(), TestContext.Current.CancellationToken);
            await disposing.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var disconnect = await DisconnectHeldAfterItsRequestAsync(sut, disconnecting);

            disposing.Release();
            var window = Task.Delay(300, TestContext.Current.CancellationToken); // fence-allow: SETTLE — the negative "the disposal does not end the connection before the disconnect's frame" needs a bounded window; the frame below decides the positive
            var endedMeanwhile = await Task.WhenAny(loop, disposal, window) != window;
            disconnecting.Release();
            await Task.WhenAll(disconnect, disposal).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var closed = await farEnd.WhenEnded(1).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                endedMeanwhile.Should().BeFalse("the disconnect has not sent its close frame yet");
                closed.Should().BeTrue("an ending on an open connection sends a close frame");
                sut.State.Should().Be(AriConnectionState.Disconnected);
            }
        }
        finally
        {
            disposing.Free();
            disconnecting.Free();
            await disposal.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await sut.DisposeAsync();
        }
    }

    /// <summary>A second ending does not cut the wait for Asterisk's answer: both return once it has come.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SecondEnding_ShouldWaitForTheAnswer_WhenADisconnectIsWaitingForIt(bool dispose)
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var farEnd = new AriFarEnd
        {
            BeforeCloseAnswer = _ =>
            {
                closing.TrySetResult();
                return answer.Task;
            },
        };
        // The bound never runs: only the answer can end the wait.
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger()) { TimeProvider = new FakeTimeProvider() };
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var first = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            await closing.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            var second = dispose ? sut.DisposeAsync().AsTask() : sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            var window = Task.Delay(300, TestContext.Current.CancellationToken); // fence-allow: SETTLE — the negative "neither has returned before the answer" needs a bounded window; the answer below decides the positive
            var returnedMeanwhile = await Task.WhenAny(first, second, window) != window;
            answer.SetResult();
            await Task.WhenAll(first, second).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            returnedMeanwhile.Should().BeFalse("the first disconnect waits for the answer, and the second ending for the first");
        }
        finally
        {
            answer.TrySetResult();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// An ending called from inside an event does not wait for that event, also when an earlier ending from elsewhere has
    /// taken the buffer and is waiting for it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SecondEnding_ShouldReturn_WhenCalledFromInsideTheEventAnEarlierEndingWaitsFor(bool dispose)
    {
        await using var farEnd = new AriFarEnd();
        AriClient? client = null;
        var returned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observer = new GatedObserver(afterHold: () => returned.SetResult(
            (dispose ? client!.DisposeAsync().AsTask() : client!.DisconnectAsync().AsTask()).Wait(WaitLimit)));
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        client = sut;
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var pump = (AriEventPump)PumpField.GetValue(sut)!;
            await SendAsync(farEnd, 0, 1);
            await observer.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var first = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            (await WaitForAsync(() => !pump.TryEnqueue(new AriEvent { Type = "Probe-99" }))).Should().BeTrue("premise: the first ending waits for the observer");

            observer.Open();

            (await returned.Task.WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken)).Should().BeTrue("it cannot wait for the event it is called from");
            await first.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>No event is delivered before the client reads as connected, however early Asterisk sends it.</summary>
    [Fact]
    public async Task ConnectAsync_ShouldDeliverNothingBeforeItReadsAsConnected_WhenAnEventComesWithTheUpgrade()
    {
        await using var farEnd = new AriFarEnd();
        AriClient? client = null;
        AriConnectionState? seen = null;
        using var observer = new GatedObserver(beforeHold: () => seen = client!.State);
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        client = sut;
        using var subscription = sut.Subscribe(observer);
        try
        {
            var sending = SendAsync(farEnd, 0, 1); // waits for the upgrade, not for the client
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await sending;
            await observer.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            seen.Should().Be(AriConnectionState.Connected);
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>A second disconnect whose token is cancelled does not wait for the answer, and cuts the close the first waits for.</summary>
    [Fact]
    public async Task DisconnectAsync_ShouldCutTheCloseUnderWay_WhenItsTokenIsCancelled()
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var farEnd = new AriFarEnd
        {
            BeforeCloseAnswer = _ =>
            {
                closing.TrySetResult();
                return answer.Task;
            },
        };
        // The bound never runs: only the token can end the wait.
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger()) { TimeProvider = new FakeTimeProvider() };
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var first = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            await closing.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            await sut.DisconnectAsync(new CancellationToken(canceled: true)).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await first.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            sut.State.Should().Be(AriConnectionState.Disconnected);
        }
        finally
        {
            answer.TrySetResult();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// A disconnect of a connect still under way leaves the connection an earlier disconnect is closing to that one: it is
    /// still read for Asterisk's answer, not cut.
    /// </summary>
    [Fact]
    public async Task DisconnectAsync_ShouldNotCutAnEarlierDisconnectsClose_WhenItEndsANewerConnect()
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var farEnd = new AriFarEnd
        {
            BeforeCloseAnswer = _ =>
            {
                closing.TrySetResult();
                return answer.Task;
            },
        };
        var clock = new HookedClock();
        var logger = new RecordingLogger();
        var sut = new AriClient(Options(farEnd.Port), logger) { TimeProvider = clock };
        var dialled = new ThreadHold();
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var firstLoop = sut.EventLoop!;
            var earlier = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            await closing.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            clock.OnNextRelease = () => dialled.Hold(WaitLimit * 3);
            var connect = sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
            await dialled.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            var second = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            dialled.Release();
            var fault = await Record.ExceptionAsync(() => connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            await farEnd.SendAsync("Probe-0", connection: 1);
            await WaitForAsync(() => logger.Entries.Any(e => e.EventId.Name == "EventReceived") || firstLoop.IsCompleted);
            var stillRead = logger.Entries.Any(e => e.EventId.Name == "EventReceived");
            answer.SetResult();
            await Task.WhenAll(earlier, second).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                fault.Should().BeAssignableTo<OperationCanceledException>("premise: the second disconnect ended the newer connect");
                stillRead.Should().BeTrue("the first connection is read until Asterisk answers its close");
                sut.State.Should().Be(AriConnectionState.Disconnected);
            }
        }
        finally
        {
            dialled.Free();
            answer.TrySetResult();
            await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// A disconnect whose token is cancelled, made while a newer connect dials, ends that connect and does not wait for the
    /// answer an earlier disconnect waits for; it does not cut that wait either. Also when a third disconnect already waits.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsync_ShouldNotWaitForAnEarlierDisconnectsClose_WhenItsTokenIsCancelledDuringANewerConnect(bool anotherWaits)
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialling = new ThreadHold();
        await using var farEnd = new AriFarEnd
        {
            DialStatus = dial =>
            {
                if (dial == 2)
                    dialling.Hold(WaitLimit * 3);
                return 101;
            },
            BeforeCloseAnswer = _ =>
            {
                closing.TrySetResult();
                return answer.Task;
            },
        };
        // The bound never runs: only the answer ends the first disconnect, and only its token the last one.
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger()) { TimeProvider = new FakeTimeProvider() };
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var firstLoop = sut.EventLoop!;
            var earlier = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            await closing.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var connect = sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
            await dialling.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var another = anotherWaits ? sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask() : Task.CompletedTask;

            var returned = await CompletesAsync(sut.DisconnectAsync(new CancellationToken(canceled: true)).AsTask());
            var cut = firstLoop.IsCompleted || earlier.IsCompleted;
            var fault = await Record.ExceptionAsync(() => connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            answer.SetResult();
            await Task.WhenAll(earlier, another).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                returned.Should().BeTrue("a disconnect whose token is cancelled waits for no answer");
                cut.Should().BeFalse("the first disconnect still waits for its answer");
                fault.Should().BeAssignableTo<OperationCanceledException>("the disconnect ended the newer connect");
                sut.State.Should().Be(AriConnectionState.Disconnected);
            }
        }
        finally
        {
            dialling.Free();
            answer.TrySetResult();
            await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// A cancelled token does not make a disconnect leave running what it ends itself: the live connection a connect was
    /// replacing is over when the call returns.
    /// </summary>
    [Fact]
    public async Task DisconnectAsync_ShouldReturnOnceTheReplacedConnectionIsOver_WhenItsTokenIsCancelledDuringTheReplacement()
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var farEnd = new AriFarEnd
        {
            BeforeCloseAnswer = _ =>
            {
                closing.TrySetResult();
                return answer.Task;
            },
        };
        // The old connection's loop is held reading an event. The bound never runs: only the disconnect can end the wait
        // for the answer.
        var reading = new ThreadHold();
        var logger = new RecordingLogger { OnEventReceived = () => reading.Hold(WaitLimit * 3) };
        var sut = new AriClient(Options(farEnd.Port), logger) { TimeProvider = new FakeTimeProvider() };
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var firstLoop = sut.EventLoop!;
            await farEnd.SendAsync("Probe-0", connection: 1);
            await reading.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var connect = sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
            await closing.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            var disconnect = sut.DisconnectAsync(new CancellationToken(canceled: true)).AsTask();
            var window = Task.Delay(300, TestContext.Current.CancellationToken); // fence-allow: SETTLE — the negative "it has not returned while the old connection is still read" needs a bounded window
            var returnedMeanwhile = await Task.WhenAny(disconnect, window) != window;
            reading.Release();
            await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var over = firstLoop.IsCompleted;
            var fault = await Record.ExceptionAsync(() => connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            using (new AssertionScope())
            {
                returnedMeanwhile.Should().BeFalse("the replaced connection is still being ended");
                over.Should().BeTrue("the replaced connection's loop is over when the disconnect returns");
                fault.Should().BeAssignableTo<OperationCanceledException>();
            }
        }
        finally
        {
            reading.Free();
            answer.TrySetResult();
            await sut.DisposeAsync();
        }
    }

    /// <summary>A redial that succeeds once the disconnect was asked for does not make the client read as connected again.</summary>
    [Fact]
    public async Task DisconnectAsync_ShouldNotReadAsConnectedAgain_WhenARedialSucceedsAfterItsRequest()
    {
        await using var farEnd = new AriFarEnd();
        var clock = new HookedClock();
        var logger = new RecordingLogger();
        var sut = new AriClient(RedialOptions(farEnd.Port), logger) { TimeProvider = clock };
        var redial = new ThreadHold();
        var disconnecting = new ThreadHold();
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await farEnd.WhenUpgraded(1).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            clock.OnNextRelease = () => redial.Hold(WaitLimit * 3);
            farEnd.Drop();
            await redial.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var disconnect = await DisconnectHeldAfterItsRequestAsync(sut, disconnecting);

            redial.Release();
            var redialled = await WaitForAsync(() => logger.Entries.Any(e => e.EventId.Name == "ReconnectedSuccess"));
            var state = sut.State;
            disconnecting.Release();
            await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                redialled.Should().BeTrue("premise: the redial succeeded while the disconnect was under way");
                state.Should().Be(AriConnectionState.Disconnecting);
                sut.State.Should().Be(AriConnectionState.Disconnected);
            }
        }
        finally
        {
            redial.Free();
            disconnecting.Free();
            await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// While the lost connection's events are delivered, the new connection's wait in its own buffer. When that one fills it
    /// discards its own oldest, counted as any full buffer's discards are; the lost connection's events are all delivered.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldDiscardItsOwnOldestEventsCounted_WhenItsBufferFillsBehindTheLostConnection()
    {
        const int overflow = 3;
        using var dropped = new DroppedCapture(expectedBufferFull: overflow);
        await using var peer = new EventPeer(1, closeAfterSending: true, secondConnectionEvents: AriEventPump.DefaultCapacity + overflow);
        using var observer = new GatedObserver();
        var sut = new AriClient(Options(peer.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await observer.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            peer.Close();
            await sut.EventLoop!.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            var connect = sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
            var counted = await CompletesAsync(dropped.BufferFullReached);
            observer.Open();
            await connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await WaitForAsync(() => observer.Total == 1 + AriEventPump.DefaultCapacity);

            using (new AssertionScope())
            {
                counted.Should().BeTrue("the new connection is read while the lost one's event is handled");
                dropped.Tagged("buffer_full").Should().Equal(Enumerable.Repeat(1L, overflow));
                observer.Indexes.Should().Equal(
                    [0, .. Enumerable.Range(overflow, AriEventPump.DefaultCapacity)], "the new connection's oldest events made room");
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// The state is the last thing a connect publishes: a caller that acts on <c>IsConnected</c> from another thread finds the
    /// buffer and the events loop it has to end. The connect is stopped between the end of its dial and that publication by
    /// holding the lock it publishes under.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldNotReadAsConnectedYet_WhenItsDialIsOverAndItsConnectionIsNotPublished()
    {
        await using var farEnd = new AriFarEnd();
        var clock = new HookedClock();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger()) { TimeProvider = clock };
        Task<(bool Stopped, AriConnectionState State, object? Pump)>? look = null;
        clock.OnNextRelease = () =>
        {
            var connecting = Thread.CurrentThread;
            var goingOn = false;
            using var locked = new ManualResetEventSlim();
            look = Task.Run(() =>
            {
                lock ((Lock)ConnectionGateField.GetValue(sut)!)
                {
                    locked.Set();
                    // fence-allow: LOOP-DRIVER — a thread that waits for a lock raises no signal; bounded by WaitLimit
                    var stopped = SpinWait.SpinUntil(
                        () => Volatile.Read(ref goingOn) && connecting.ThreadState.HasFlag(ThreadState.WaitSleepJoin), WaitLimit);
                    return (stopped, sut.State, PumpField.GetValue(sut));
                }
            });
            locked.Wait(WaitLimit);
            Volatile.Write(ref goingOn, true);
        };
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit * 2, TestContext.Current.CancellationToken);
            var seen = await look!;

            using (new AssertionScope())
            {
                seen.Stopped.Should().BeTrue("premise: the connect waits to publish its connection");
                seen.Pump.Should().BeNull("premise: it has published none of it");
                seen.State.Should().Be(AriConnectionState.Connecting);
                sut.State.Should().Be(AriConnectionState.Connected);
                PumpField.GetValue(sut).Should().NotBeNull();
                sut.EventLoop.Should().NotBeNull();
            }
        }
        finally
        {
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// The dial ends while a disconnect is under way: asked for, and not yet at the point where it cancels the connection.
    /// The connect withdraws on the request itself.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldEndDisconnectedAndLeaveNothing_WhenItsDialEndsWhileADisconnectIsUnderWay()
    {
        await using var farEnd = new AriFarEnd();
        var clock = new HookedClock();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger()) { TimeProvider = clock };
        var requested = new ThreadHold();
        Task? disconnect = null;
        clock.OnNextRelease = () =>
        {
            // The disconnect asks for its close's bound after it has published its request and before it cancels anything.
            clock.OnNextTimer = () => requested.Hold(WaitLimit * 3);
            disconnect = Task.Run(() => sut.DisconnectAsync().AsTask());
            ThreadHold.Block(requested.Held, WaitLimit);
        };
        try
        {
            var fault = await Record.ExceptionAsync(() => sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            var underWay = requested.Held.IsCompleted && !disconnect!.IsCompleted;
            var whenWithdrawn = sut.State;
            requested.Release();
            await disconnect!.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                underWay.Should().BeTrue("premise: the disconnect had not gone past its request");
                fault.Should().BeAssignableTo<OperationCanceledException>();
                whenWithdrawn.Should().Be(AriConnectionState.Disconnected, "an ending the client asked for is not a fault");
                sut.State.Should().Be(AriConnectionState.Disconnected);
                PumpField.GetValue(sut).Should().BeNull("the withdrawn connect leaves no buffer behind");
                (sut.EventLoop?.IsCompleted ?? true).Should().BeTrue("and no events loop");
            }
        }
        finally
        {
            requested.Free();
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// A disposal that waits for an event being handled has not released the client yet, and the client is disposed all the
    /// same: a connect made then dials nothing. What it dialled would outlive the disposal, which has ended every loop it knew of.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldThrowObjectDisposedAndDialNothing_WhenTheDisposalIsStillUnderWay()
    {
        await using var farEnd = new AriFarEnd();
        using var observer = new GatedObserver();
        var clock = new HookedClock();
        var sut = new AriClient(Options(farEnd.Port, autoReconnect: true), new RecordingLogger()) { TimeProvider = clock };
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await SendAsync(farEnd, 0, 1);
            await observer.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            farEnd.Drop();
            (await WaitForAsync(() => sut.State == AriConnectionState.Reconnecting)).Should().BeTrue();
            var dispose = sut.DisposeAsync().AsTask();
            (await WaitForAsync(() => PumpField.GetValue(sut) is null)).Should().BeTrue("premise: the disposal has ended the loop and waits for the observer");
            // A dial, if there is one, ends just before the disposal does.
            clock.OnNextRelease = () =>
            {
                observer.Open();
                dispose.Wait(WaitLimit);
            };

            var fault = await Record.ExceptionAsync(() => sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            using (new AssertionScope())
            {
                fault.Should().BeOfType<ObjectDisposedException>();
                farEnd.Dials.Should().Be(1, "a client already disposed dials nothing");
                sut.State.Should().Be(AriConnectionState.Disconnected);
                sut.EventLoop!.IsCompleted.Should().BeTrue("no events loop outlives the disposal");
            }

            observer.Free();
            await dispose.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldThrowObjectDisposedAndDialNothing_WhenTheClientWasDisposed()
    {
        await using var farEnd = new AriFarEnd();
        var sut = new AriClient(Options(farEnd.Port), new RecordingLogger());
        await sut.DisposeAsync();

        var fault = await Record.ExceptionAsync(() => sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

        using (new AssertionScope())
        {
            fault.Should().BeOfType<ObjectDisposedException>();
            farEnd.Dials.Should().Be(0, "a second disposal does nothing, so a connection made now could never be closed");
            sut.State.Should().Be(AriConnectionState.Disconnected);
            PumpField.GetValue(sut).Should().BeNull();
            sut.EventLoop.Should().BeNull();
        }
    }

    [Fact]
    public async Task EventLoop_ShouldCountEachDiscardTaggedBufferFull_WhenTheBufferIsFull()
    {
        // The buffer holds AriEventPump.DefaultCapacity events; three more than that arrive behind a held dispatch,
        // and the buffer discards its three oldest. The peer sends the rest only once the first event's dispatch is
        // held: sent at once, a consumer that took its first event after the overflow left one more discarded.
        const int overflow = 3;
        using var dropped = new DroppedCapture(expectedBufferFull: overflow);
        await using var peer = new EventPeer(1 + AriEventPump.DefaultCapacity + overflow, restAfterGo: true);
        using var observer = new GatedObserver();
        var sut = new AriClient(Options(peer.Port), new RecordingLogger());
        using var subscription = sut.Subscribe(observer);
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await observer.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            peer.SendRest();
            var counted = await BoundedWait.WhenAnyAsync(dropped.BufferFullReached, token => Task.Delay(WaitLimit, token)) == dropped.BufferFullReached; // fence-allow: GUARD-TIMEOUT — bounds the wait for the counter

            using (new AssertionScope())
            {
                counted.Should().BeTrue("each discarded event is counted");
                dropped.Tagged("buffer_full").Should().Equal(Enumerable.Repeat(1L, overflow), "one measurement per discarded event");
            }
        }
        finally
        {
            observer.Free();
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task TryEnqueue_ShouldNotCountBufferFull_WhenThePumpWasReleasedByTheCallersEnding()
    {
        // Control: a write refused by a released pump is not a full buffer.
        using var dropped = new DroppedCapture();
        await using var peer = new EventPeer(0);
        var sut = new AriClient(Options(peer.Port), new RecordingLogger());
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        var pump = (AriEventPump)PumpField.GetValue(sut)!;
        await sut.DisposeAsync();

        pump.TryEnqueue(new AriEvent { Type = "Late" });

        dropped.Tagged("buffer_full").Should().BeEmpty();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static IOptions<AriClientOptions> Options(int port, bool autoReconnect = false) =>
        Microsoft.Extensions.Options.Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app",
            AutoReconnect = autoReconnect,
            // A loss waits in the backoff instead of dialling: these tests are about the buffer, not the redial.
            ReconnectInitialDelay = TimeSpan.FromMinutes(10),
            ReconnectMaxDelay = TimeSpan.FromMinutes(10),
        });

    /// <summary>A client that dials again as soon as it loses its connection.</summary>
    private static IOptions<AriClientOptions> RedialOptions(int port, int maxAttempts = 0)
    {
        var options = Options(port, autoReconnect: true);
        options.Value.ReconnectInitialDelay = TimeSpan.Zero;
        options.Value.MaxReconnectAttempts = maxAttempts;
        return options;
    }

    /// <summary>
    /// Starts a disconnect and returns it held right after its request: it has told the buffer to stop, which runs
    /// <paramref name="hold"/>, and has not looked at the socket or cancelled anything yet.
    /// </summary>
    private static async Task<Task> DisconnectHeldAfterItsRequestAsync(AriClient sut, ThreadHold hold)
    {
        var stop = (CancellationTokenSource)PumpStopField.GetValue(PumpField.GetValue(sut)!)!;
        stop.Token.Register(() => hold.Hold(WaitLimit * 3));
        var disconnect = sut.DisconnectAsync().AsTask();
        await hold.Held.WaitAsync(WaitLimit);
        return disconnect;
    }

    /// <summary>
    /// Waits for the observer's first dispatch to be held and <paramref name="buffered"/> events to be pending
    /// behind it, and returns the connection's pump.
    /// </summary>
    private static async Task<AriEventPump> HeldWithBufferedAsync(AriClient sut, GatedObserver observer, int buffered)
    {
        await observer.Held.WaitAsync(WaitLimit);
        var pump = (AriEventPump)PumpField.GetValue(sut)!;
        (await WaitForAsync(() => pump.PendingCount == buffered)).Should().BeTrue($"{buffered} events are buffered");
        return pump;
    }

    /// <summary>
    /// Connects, has the far end send <c>Probe-0</c> and <see cref="Buffered"/> more, holds the dispatch of the first with the
    /// rest buffered, and loses the connection, with nothing reconnecting it. Returns the lost connection's pump.
    /// </summary>
    private static async Task<AriEventPump> LoseBehindAHeldDispatchAsync(AriClient sut, AriFarEnd farEnd, GatedObserver observer)
    {
        await sut.ConnectAsync();
        await SendAsync(farEnd, 0, Buffered + 1);
        var pump = await HeldWithBufferedAsync(sut, observer, Buffered);
        farEnd.Drop();
        await sut.EventLoop!.WaitAsync(WaitLimit);
        return pump;
    }

    /// <summary>The same, keeping no strong reference to the pump in the caller's frame.</summary>
    private static async Task<WeakReference> LoseAndForgetAsync(AriClient sut, AriFarEnd farEnd, GatedObserver observer) =>
        new(await LoseBehindAHeldDispatchAsync(sut, farEnd, observer));

    private static async Task SendAsync(AriFarEnd farEnd, int first, int count)
    {
        for (var i = first; i < first + count; i++)
            await farEnd.SendAsync(string.Create(CultureInfo.InvariantCulture, $"Probe-{i}"));
    }

    /// <summary>Whether <paramref name="task"/> ends within <see cref="WaitLimit"/>, however it ends.</summary>
    private static async Task<bool> CompletesAsync(Task task) =>
        await BoundedWait.WhenAnyAsync(task, token => Task.Delay(WaitLimit, token)) == task; // fence-allow: GUARD-TIMEOUT — bounds a wait on the task under test

    /// <summary>
    /// Waits until the pump has been told to stop, or the ending has returned without telling it. True when it was
    /// told to stop.
    /// </summary>
    private static async Task<bool> StopRequestedAsync(AriEventPump pump, Task ending)
    {
        var stop = (CancellationTokenSource)PumpStopField.GetValue(pump)!;
        await WaitForAsync(() => IsCancellationRequested(stop) || ending.IsCompleted);
        return IsCancellationRequested(stop);
    }

    private static bool IsCancellationRequested(CancellationTokenSource source)
    {
        try
        {
            return source.IsCancellationRequested;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>The consumer reading the client's current buffer; a completed task when there is none.</summary>
    private static Task ConsumerOf(AriClient sut) =>
        PumpField.GetValue(sut) is AriEventPump pump && PumpConsumerField.GetValue(pump) is Task consumer
            ? consumer
            : Task.CompletedTask;

    private static async Task<bool> WaitForAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return true;
            await Task.Delay(5); // fence-allow: LOOP-DRIVER — the client exposes no signal for its buffer's state; bounded by WaitLimit
        }

        return predicate();
    }

    /// <summary>
    /// An observer whose first <c>OnNext</c> is held until <see cref="Open"/>. It counts every event, the events it
    /// received after <see cref="MarkEnding"/>, and keeps the index each event carries, in arrival order, and the most events
    /// it was handed at once. <c>beforeHold</c> and <c>afterHold</c> run inside the held <c>OnNext</c>, before it is held and once
    /// it is opened; <c>onCompleted</c> inside its <c>OnCompleted</c>.
    /// </summary>
    private sealed class GatedObserver(
        bool holdFirst = true, Action? afterHold = null, Action? beforeHold = null, Action? onCompleted = null) : IObserver<AriEvent>, IDisposable
    {
        private readonly ThreadHold _hold = new();
        private readonly List<int> _indexes = [];
        private readonly Lock _lock = new();
        private int _total;
        private int _afterEnding;
        private int _inside;
        private int _mostAtOnce;
        private int _completions;
        private int _afterCompletion;
        private bool _completedWhileHandling;
        private volatile bool _ending;

        public int Completions => Volatile.Read(ref _completions);

        /// <summary>Whether the end of the stream reached it during one of its events.</summary>
        public bool CompletedWhileHandling => Volatile.Read(ref _completedWhileHandling);

        public int EventsAfterCompletion => Volatile.Read(ref _afterCompletion);

        public Task Held => _hold.Held;

        public int Total => Volatile.Read(ref _total);

        public int AfterEnding => Volatile.Read(ref _afterEnding);

        public int MostAtOnce
        {
            get { lock (_lock) return _mostAtOnce; }
        }

        public IReadOnlyList<int> Indexes
        {
            get { lock (_lock) return [.. _indexes]; }
        }

        public void MarkEnding() => _ending = true;

        /// <summary>Lets the held dispatch go on; fails when the hold had already run out.</summary>
        public void Open() => _hold.Release();

        /// <summary>Lets the held dispatch go on without judging the hold: for cleanup.</summary>
        public void Free() => _hold.Free();

        public void OnNext(AriEvent value)
        {
            bool first;
            lock (_lock)
            {
                _indexes.Add(int.Parse(value.Type!.AsSpan("Probe-".Length), CultureInfo.InvariantCulture));
                _mostAtOnce = Math.Max(_mostAtOnce, ++_inside);
                first = _indexes.Count == 1;
                Volatile.Write(ref _total, _indexes.Count);
                if (_completions > 0)
                    _afterCompletion++;
            }

            if (first && holdFirst)
            {
                beforeHold?.Invoke();
                _hold.Hold(WaitLimit * 3);
                afterHold?.Invoke();
            }
            else if (_ending)
            {
                Interlocked.Increment(ref _afterEnding);
            }

            lock (_lock)
                _inside--;
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
            lock (_lock)
            {
                _completedWhileHandling |= _inside > 0;
                _completions++;
            }

            onCompleted?.Invoke();
        }

        public void Dispose()
        {
            _hold.Free();
        }
    }

    /// <summary>
    /// An observer whose first <c>OnNext</c> waits until <see cref="Buffered"/> events are pending behind it, then
    /// disconnects the client and blocks on the disconnect, with its own limit. <see cref="Disconnected"/> carries
    /// whether the disconnect returned inside that limit.
    /// </summary>
    private sealed class DisconnectingObserver(AriClient client) : IObserver<AriEvent>, IDisposable
    {
        private readonly TaskCompletionSource<bool> _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _total;

        public Task<bool> Disconnected => _disconnected.Task;

        public int Total => Volatile.Read(ref _total);

        public void OnNext(AriEvent value)
        {
            if (Interlocked.Increment(ref _total) != 1)
                return;

            var pump = (AriEventPump)PumpField.GetValue(client)!;
            SpinWait.SpinUntil(() => pump.PendingCount == Buffered, WaitLimit); // fence-allow: LOOP-DRIVER — the pump exposes no signal for its buffer's state; bounded by WaitLimit
            _disconnected.TrySetResult(client.DisconnectAsync().AsTask().Wait(WaitLimit));
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }

        public void Dispose() => _disconnected.TrySetResult(false);
    }

    /// <summary>Keeps every measurement of <c>ari.events.dropped</c>, by its <c>reason</c> tag.</summary>
    private sealed class DroppedCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string? Reason, long Value)> _measurements = [];
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource _bufferFull = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _expectedBufferFull;

        public DroppedCapture(int expectedBufferFull = int.MaxValue)
        {
            _expectedBufferFull = expectedBufferFull;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Verbara.Sdk.Ari" && instrument.Name == "ari.events.dropped")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>(OnMeasurement);
            _listener.Start();
        }

        /// <summary>Completes once the expected number of <c>buffer_full</c> measurements has been recorded.</summary>
        public Task BufferFullReached => _bufferFull.Task;

        public IReadOnlyList<long> Tagged(string reason)
        {
            lock (_gate)
                return [.. _measurements.Where(m => m.Reason == reason).Select(m => m.Value)];
        }

        public void Dispose() => _listener.Dispose();

        private void OnMeasurement(
            Instrument instrument, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        {
            string? reason = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "reason")
                    reason = tag.Value as string;
            }

            lock (_gate)
            {
                _measurements.Add((reason, measurement));
                if (_measurements.Count(m => m.Reason == "buffer_full") >= _expectedBufferFull)
                    _bufferFull.TrySetResult();
            }
        }
    }

    /// <summary>Keeps what the client logged.</summary>
    private sealed class RecordingLogger : ILogger<AriClient>
    {
        private readonly List<(LogLevel Level, EventId EventId)> _entries = [];
        private readonly Lock _gate = new();

        public IReadOnlyList<(LogLevel Level, EventId EventId)> Entries
        {
            get { lock (_gate) return [.. _entries]; }
        }

        /// <summary>Runs on the events loop, when it logs that it is about to wait its backoff and dial again.</summary>
        public Action? OnReconnecting { get; init; }

        /// <summary>Runs on the events loop, for every event it has read and not yet buffered.</summary>
        public Action? OnEventReceived { get; init; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate) _entries.Add((logLevel, eventId));
            if (eventId.Name == "Reconnecting")
                OnReconnecting?.Invoke();
            if (eventId.Name == "EventReceived")
                OnEventReceived?.Invoke();
        }
    }

    /// <summary>
    /// The Asterisk side: answers each dial and sends events <c>Probe-0</c>, <c>Probe-1</c>, … on it — the first dial
    /// <c>events</c> of them, the second <c>secondConnectionEvents</c> — then answers the client's close. With
    /// <c>closeAfterSending</c> the first connection is instead dropped when the test calls <see cref="Close"/>. With
    /// <c>restAfterGo</c> the first dial sends <c>Probe-0</c> alone and the rest once the test calls <see cref="SendRest"/>.
    /// </summary>
    private sealed class EventPeer : IAsyncDisposable
    {
        private readonly TcpListener _server = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _close = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _rest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _events;
        private readonly int _secondEvents;
        private readonly bool _closeAfterSending;
        private readonly bool _restAfterGo;
        private readonly Task _run;

        public EventPeer(int events, bool closeAfterSending = false, int secondConnectionEvents = 0, bool restAfterGo = false)
        {
            _restAfterGo = restAfterGo;
            _events = events;
            _secondEvents = secondConnectionEvents;
            _closeAfterSending = closeAfterSending;
            _server.Start();
            Port = ((IPEndPoint)_server.LocalEndpoint).Port;
            _run = Task.Run(RunAsync);
        }

        public int Port { get; }

        public void Close() => _close.TrySetResult();

        /// <summary>Lets a <c>restAfterGo</c> peer send what follows <c>Probe-0</c>.</summary>
        public void SendRest() => _rest.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _server.Stop();
            await _run.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            _stop.Dispose();
        }

        private async Task RunAsync()
        {
            var ct = _stop.Token;
            List<Task> serving = [];
            try
            {
                for (var dial = 1; !ct.IsCancellationRequested; dial++)
                {
                    var connection = await _server.AcceptTcpClientAsync(ct);
                    var events = dial switch { 1 => _events, 2 => _secondEvents, _ => -1 };
                    serving.Add(ServeAsync(connection, events, _closeAfterSending && dial == 1, _restAfterGo && dial == 1, ct));
                }
            }
            catch (OperationCanceledException)
            {
                // Disposed.
            }
            catch (SocketException)
            {
                // The listener was stopped under the accept.
            }

            foreach (var task in serving)
                await task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }

        private async Task ServeAsync(TcpClient connection, int events, bool closeAfterSending, bool restAfterGo, CancellationToken ct)
        {
            using var held = connection;
            if (events < 0)
            {
                // A reconnect dial: held unanswered until disposal.
                await Task.Delay(Timeout.Infinite, ct); // fence-allow: GUARD-TIMEOUT — Timeout.Infinite; disposal is the only arm
                return;
            }

            var stream = connection.GetStream();
            var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, ct);
            await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, ct);
            using var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
            for (var i = 0; i < events; i++)
            {
                var json = Encoding.UTF8.GetBytes($$"""{"type":"Probe-{{i}}","application":"test-app"}""");
                await ws.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, ct);
                if (i == 0 && restAfterGo)
                    await _rest.Task.WaitAsync(ct);
            }

            if (closeAfterSending)
            {
                await _close.Task.WaitAsync(ct);
                connection.Client.LingerState = new LingerOption(true, 0);
                return;
            }

            var buffer = new byte[256];
            try
            {
                while (true)
                {
                    var result = await ws.ReceiveAsync(buffer.AsMemory(), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct);
                        return;
                    }
                }
            }
            catch (WebSocketException)
            {
                // The client aborted the socket instead of closing it.
            }
            catch (IOException)
            {
                // The same, seen from the stream.
            }
        }
    }
}
