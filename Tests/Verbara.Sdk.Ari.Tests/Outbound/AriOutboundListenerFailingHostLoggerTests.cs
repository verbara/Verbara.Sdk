using System.Net.WebSockets;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ari.Outbound;
using Verbara.Sdk.Tests.Shared.Sockets;

namespace Verbara.Sdk.Ari.Tests.Outbound;

/// <summary>
/// A host logger that throws costs the ARI outbound listener the line it was writing and nothing else: it starts,
/// accepts, announces, delivers, ends its connections and stops as if the line had been written.
/// </summary>
public sealed class AriOutboundListenerFailingHostLoggerTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AcceptLoopAsync_ShouldKeepAccepting_WhenTheLoggerThrowsOnTheAcceptFailure()
    {
        // Arrange
        var log = new FailingHostLog(HostLoggerFailure.EveryLineAfterTheFirst);
        var accepts = new AcceptScript(AcceptScript.OutOfDescriptors);
        var listener = CreateListener(log);
        listener.AcceptOverride = accepts.AcceptAsync;
        try
        {
            // Act
            await listener.StartAsync(TestContext.Current.CancellationToken);
            var askedAgain = await BoundedWait.EndsWithinAsync(accepts.AskedAgain, SignalTimeout);

            // Assert
            using (new AssertionScope())
            {
                askedAgain.Should().BeTrue("the failed accept is retried after its backoff");
                log.ThrewOn("AcceptLoopFailed").Should().BeTrue();
                listener.IsRunning.Should().BeTrue();
            }
        }
        finally
        {
            await EndAsync(listener);
        }
    }

    [Fact]
    public async Task StartAsync_ShouldServe_WhenTheLoggerThrows()
    {
        // Arrange
        var log = new FailingHostLog(HostLoggerFailure.EveryLine);
        var listener = CreateListener(log);
        var observer = new ConnectionObserver(listener);
        try
        {
            // Act
            var start = await Record.ExceptionAsync(async () => await listener.StartAsync(TestContext.Current.CancellationToken));

            // Assert
            start.Should().BeNull("the port is bound, and only the line about it failed");
            log.ThrewOn("ListenerStarted").Should().BeTrue();
            listener.IsRunning.Should().BeTrue();
            using var peer = await ConnectAsync(listener);
            (await BoundedWait.EndsWithinAsync(observer.Announced, SignalTimeout)).Should().BeTrue("the listener accepts and serves");
        }
        finally
        {
            await EndAsync(listener);
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldAnnounceTheConnectionAndDeliverItsEvents_WhenTheLoggerThrowsOnItsAcceptance()
    {
        // Arrange
        var log = new FailingHostLog(HostLoggerFailure.On("ConnectionAccepted"));
        var listener = CreateListener(log);
        var observer = new ConnectionObserver(listener);
        try
        {
            await listener.StartAsync(TestContext.Current.CancellationToken);

            // Act
            using var peer = await ConnectAsync(listener);
            var announced = await BoundedWait.EndsWithinAsync(observer.Announced, SignalTimeout);

            // Assert
            log.ThrewOn("ConnectionAccepted").Should().BeTrue();
            announced.Should().BeTrue("the connection is announced");
            await SendEventAsync(peer);
            (await BoundedWait.EndsWithinAsync(observer.Received, SignalTimeout)).Should().BeTrue("its events are delivered");
        }
        finally
        {
            await EndAsync(listener);
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldCompleteTheEventStream_WhenTheLoggerThrowsOnTheClosing()
    {
        // Arrange
        var log = new FailingHostLog(HostLoggerFailure.On("ConnectionClosed"));
        var listener = CreateListener(log);
        var observer = new ConnectionObserver(listener);
        try
        {
            await listener.StartAsync(TestContext.Current.CancellationToken);
            using var peer = await ConnectAsync(listener);
            await observer.Announced.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Act
            await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, TestContext.Current.CancellationToken);
            var completed = await BoundedWait.EndsWithinAsync(observer.Completed, SignalTimeout);

            // Assert
            using (new AssertionScope())
            {
                completed.Should().BeTrue("the observer is told the connection's events are over");
                log.ThrewOn("ConnectionClosed").Should().BeTrue();
                listener.ActiveConnections.Should().BeEmpty();
            }
        }
        finally
        {
            await EndAsync(listener);
        }
    }

    [Fact]
    public async Task StopAsync_ShouldReturnToItsCallerAndToACompletionCallback_WhenTheLoggerThrowsOnTheStop()
    {
        // Arrange — an observer that stops the listener when its connection's events end, and waits for that stop there
        var log = new FailingHostLog(HostLoggerFailure.On("ListenerStopped"));
        var listener = CreateListener(log);
        var nestedReturned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new ConnectionObserver(
            listener,
            () => nestedReturned.TrySetResult(ReturnsWithinTheCallback(listener.StopAsync())));
        try
        {
            await listener.StartAsync(TestContext.Current.CancellationToken);
            using var peer = await ConnectAsync(listener);
            await observer.Announced.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Act — the far end does not answer the close, so the stop itself ends the connection after its bound
            var stop = await Record.ExceptionAsync(
                () => listener.StopAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout + SignalTimeout, TestContext.Current.CancellationToken));

            // Assert
            stop.Should().BeNull("only the line about the stop failed");
            log.ThrewOn("ListenerStopped").Should().BeTrue();
            (await BoundedWait.EndsWithinAsync(nestedReturned.Task, SignalTimeout)).Should().BeTrue("the callback was called");
            (await nestedReturned.Task).Should().BeTrue("the stop called from the callback returned there");
        }
        finally
        {
            await EndAsync(listener);
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldFinish_WhenTheLoggerThrows()
    {
        // Arrange
        var log = new FailingHostLog(HostLoggerFailure.EveryLineAfterTheFirst);
        var listener = CreateListener(log);
        var completed = false;
        using var observer = listener.OnConnectionAccepted.Subscribe(static _ => { }, () => completed = true);
        await listener.StartAsync(TestContext.Current.CancellationToken);

        // Act
        var disposal = await Record.ExceptionAsync(
            () => listener.DisposeAsync().AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            disposal.Should().BeNull("only the line about the stop failed");
            log.ThrewOn("ListenerStopped").Should().BeTrue();
            listener.IsRunning.Should().BeFalse();
            completed.Should().BeTrue("the observers are told no connection will come");
        }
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

    private static async Task<ClientWebSocket> ConnectAsync(AriOutboundListener listener)
    {
        var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{listener.BoundPort}/ari/events?app=app"), TestContext.Current.CancellationToken)
            .WaitAsync(SignalTimeout);
        return client;
    }

    private static Task SendEventAsync(ClientWebSocket peer)
    {
        const string json = """{"type":"StasisStart","application":"app","timestamp":"2026-04-19T10:00:00Z","args":[],"channel":{"id":"ch-1","name":"PJSIP/test","state":"Up"}}""";
        return peer.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, TestContext.Current.CancellationToken);
    }

    /// <summary>Waits on the callback's own thread, as an observer that needs the stop done before it returns does.</summary>
    private static bool ReturnsWithinTheCallback(ValueTask stop) => stop.AsTask().Wait(SignalTimeout);

    /// <summary>Ends the listener whatever its disposal does: the disposal has its own test, and must not hide another's verdict.</summary>
    private static async Task EndAsync(AriOutboundListener listener) =>
        await Record.ExceptionAsync(() => listener.DisposeAsync().AsTask().WaitAsync(SignalTimeout));

    /// <summary>Observes the listener's announcements and the events of the one connection a test makes.</summary>
    private sealed class ConnectionObserver
    {
        private readonly TaskCompletionSource _announced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConnectionObserver(AriOutboundListener listener, Action? onCompleted = null) =>
            _ = listener.OnConnectionAccepted.Subscribe(connection =>
            {
                _ = connection.Events.Subscribe(
                    _ => _received.TrySetResult(),
                    () =>
                    {
                        onCompleted?.Invoke();
                        _completed.TrySetResult();
                    });
                _announced.TrySetResult();
            });

        public Task Announced => _announced.Task;

        public Task Received => _received.Task;

        public Task Completed => _completed.Task;
    }
}
