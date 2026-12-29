using System.Net.WebSockets;
using System.Reactive.Disposables;
using System.Reactive.Subjects;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ari.Outbound;
using Verbara.Sdk.Ari.Tests.TestSupport;
using Verbara.Sdk.Tests.Shared.Metrics;

namespace Verbara.Sdk.Ari.Tests.Outbound;

/// <summary>
/// An observer of the ARI outbound listener fails, and a host metric listener throws on the count of that failure: the
/// measurement is lost, and nothing else. Out of memory is not such a failure: it gets out.
/// </summary>
[Collection(AriOutboundSubscriberFaultsGroup.Name)]
public sealed class AriOutboundListenerThrowingMeterListenerTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    private const string MeterName = "Verbara.Sdk.Ari";
    private const string SubscriberFaults = "ari.outbound.subscriber_faults";

    [Fact]
    public async Task DisposeAsync_ShouldCompleteTheLaterObserver_WhenAnObserverAndAMeterListenerThrowOnTheCompletion()
    {
        // Arrange — an observer that throws on the completion, then one that records it
        using var metrics = ThrowingMeterListener.OnMeasurement(MeterName, SubscriberFaults);
        var log = new FailingHostLog(HostLoggerFailure.None);
        var listener = CreateListener(log);
        var completed = false;
        using var throwing = listener.OnConnectionAccepted.Subscribe(
            static _ => { }, static () => throw new InvalidOperationException("observer"));
        using var later = listener.OnConnectionAccepted.Subscribe(static _ => { }, () => completed = true);
        await listener.StartAsync(TestContext.Current.CancellationToken);

        // Act
        var disposal = await Record.ExceptionAsync(
            () => listener.DisposeAsync().AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            disposal.Should().BeNull("neither failure is the disposal's");
            completed.Should().BeTrue("the later observer is told no connection will come");
            metrics.Hits.Should().Be(1);
            log.LinesOf("AcceptedObserverFault").Should().ContainSingle("the Warning is still written");
        }
    }

    [Fact]
    public async Task Events_ShouldCompleteTheLaterObserver_WhenAnObserverAndAMeterListenerThrowOnTheCompletion()
    {
        // Arrange — both observers subscribe while the connection is announced, the one that throws first
        using var metrics = ThrowingMeterListener.OnMeasurement(MeterName, SubscriberFaults);
        var log = new FailingHostLog(HostLoggerFailure.None);
        await using var listener = CreateListener(log);
        var announced = new TaskCompletionSource<AriOutboundConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var throwing = new SingleAssignmentDisposable();
        using var later = new SingleAssignmentDisposable();
        using var observer = listener.OnConnectionAccepted.Subscribe(accepted =>
        {
            throwing.Disposable = accepted.Events.Subscribe(
                static _ => { }, static () => throw new InvalidOperationException("observer"));
            later.Disposable = accepted.Events.Subscribe(static _ => { }, () => completed.TrySetResult());
            announced.TrySetResult(accepted);
        });
        await listener.StartAsync(TestContext.Current.CancellationToken);
        using var peer = new ClientWebSocket();
        await peer.ConnectAsync(new Uri($"ws://127.0.0.1:{listener.BoundPort}/ari/events?app=app"), TestContext.Current.CancellationToken)
            .WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        var connection = await announced.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act
        await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, TestContext.Current.CancellationToken);
        var told = await BoundedWait.EndsWithinAsync(completed.Task, SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            told.Should().BeTrue("the later observer is told the connection's events are over");
            metrics.Hits.Should().Be(1);
            log.LinesOf("EventsObserverFault").Should().ContainSingle("the Warning is still written");
            connection.IsConnected.Should().BeFalse("the connection is released");
            listener.ActiveConnections.Should().BeEmpty("the connection is no longer listed");
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnAnObserversFailure()
    {
        // Arrange
        using var metrics = ThrowingMeterListener.OnMeasurement(
            MeterName, SubscriberFaults, failure: ThrowingMeterListener.OutOfMemory);
        var listener = CreateListener(new FailingHostLog(HostLoggerFailure.None));
        using var throwing = listener.OnConnectionAccepted.Subscribe(
            static _ => { }, static () => throw new InvalidOperationException("observer"));
        await listener.StartAsync(TestContext.Current.CancellationToken);

        // Act
        var disposal = await Record.ExceptionAsync(
            () => listener.DisposeAsync().AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        disposal.Should().BeOfType<OutOfMemoryException>();
        metrics.Hits.Should().Be(1);
    }

    [Fact]
    public async Task ConnectionDisposeAsync_ShouldNotCatchOutOfMemory_WhenAMeterListenerThrowsItOnAnObserversFailure()
    {
        // Arrange — a connection no listener serves, whose read already ended: its own disposal completes its events
        using var metrics = ThrowingMeterListener.OnMeasurement(
            MeterName, SubscriberFaults, failure: ThrowingMeterListener.OutOfMemory);
        using var wire = new MemoryStream();
        using var socket = WebSocket.CreateFromStream(wire, new WebSocketCreationOptions { IsServer = true });
        using var subject = new Subject<AriEvent>();
        var connection = new AriOutboundConnection(
            "app", "peer", socket, subject, new FailingHostLog(HostLoggerFailure.None).For<AriOutboundListener>());
        connection.ReadEnded();
        using var throwing = connection.Events.Subscribe(
            static _ => { }, static () => throw new InvalidOperationException("observer"));

        // Act
        var disposal = await Record.ExceptionAsync(
            () => connection.DisposeAsync().AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        disposal.Should().BeOfType<OutOfMemoryException>();
        metrics.Hits.Should().Be(1);
    }

    private static AriOutboundListener CreateListener(FailingHostLog log) =>
        new(
            Options.Create(new AriOutboundListenerOptions
            {
                ListenAddress = "127.0.0.1",
                Port = 0,
                Path = "/ari/events",
                ConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            }),
            log.For<AriOutboundListener>());
}
