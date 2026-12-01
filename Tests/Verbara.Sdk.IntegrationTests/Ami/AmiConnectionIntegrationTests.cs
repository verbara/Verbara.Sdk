using Verbara.Sdk;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.IntegrationTests.Infrastructure;
using FluentAssertions;

namespace Verbara.Sdk.IntegrationTests.Ami;

[Collection("Integration")]
[Trait("Category", "Integration")]
public sealed class AmiConnectionIntegrationTests : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture;
    private AmiConnection? _connection;

    public AmiConnectionIntegrationTests(IntegrationFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        _connection = AsteriskFixture.CreateAmiConnection(_fixture);
        await _connection.ConnectAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
    }

    [Fact]
    public void Connect_ShouldSetStateToConnected()
    {
        _connection!.State.Should().Be(AmiConnectionState.Connected);
    }

    [Fact]
    public void Connect_ShouldDetectAsteriskVersion()
    {
        _connection!.AsteriskVersion.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task SendPingAction_ShouldReturnSuccess()
    {
        var response = await _connection!.SendActionAsync(new PingAction(), TestContext.Current.CancellationToken);
        response.Response.Should().Be("Success");
    }

    [Fact]
    public async Task SendCoreStatusAction_ShouldReturnCoreStatus()
    {
        var response = await _connection!.SendActionAsync(new CoreStatusAction(), TestContext.Current.CancellationToken);
        response.Response.Should().Be("Success");
    }

    [Fact]
    public async Task SendCoreSettingsAction_ShouldReturnSettings()
    {
        var response = await _connection!.SendActionAsync(new CoreSettingsAction(), TestContext.Current.CancellationToken);
        response.Response.Should().Be("Success");
    }

    [Fact]
    public async Task Subscribe_ShouldReceiveEvents()
    {
        var receivedEvent = new TaskCompletionSource<ManagerEvent>();
        using var sub = _connection!.Subscribe(new TestObserver(receivedEvent));

        // Trigger an event by originating a call that will fail quickly
        await _connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/100@default",
            Context = "default",
            Exten = "100",
            Priority = 1,
            IsAsync = true,
            Timeout = 5000
        }, TestContext.Current.CancellationToken);

        var evt = await receivedEvent.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        evt.Should().NotBeNull();
    }

    [Fact]
    public async Task Disconnect_ShouldSetStateToDisconnected()
    {
        await _connection!.DisconnectAsync(TestContext.Current.CancellationToken);
        _connection.State.Should().Be(AmiConnectionState.Disconnected);
        _connection = null; // Prevent DisposeAsync from double-disconnecting
    }

    [Fact]
    public async Task SendMultipleActions_ShouldCorrelateResponses()
    {
        var task1 = _connection!.SendActionAsync(new PingAction(), TestContext.Current.CancellationToken);
        var task2 = _connection.SendActionAsync(new CoreStatusAction(), TestContext.Current.CancellationToken);

        var responses = await Task.WhenAll(task1.AsTask(), task2.AsTask());
        responses.Should().HaveCount(2);
        responses.Should().AllSatisfy(r => r.Response.Should().Be("Success"));
    }

    [Fact]
    public async Task SendQueueStatusAction_ShouldReturnEvents()
    {
        var events = new List<ManagerEvent>();
        await foreach (var evt in _connection!.SendEventGeneratingActionAsync(new QueueStatusAction(), TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        // Even if no queues are configured, the action should complete without error
        events.Should().NotBeNull();
    }

    [Fact]
    public async Task SendCommandAction_ShouldReturnOutput()
    {
        var response = await _connection!.SendActionAsync(new CommandAction { Command = "core show version" }, TestContext.Current.CancellationToken);
        response.Should().NotBeNull();
    }

    private sealed class TestObserver(TaskCompletionSource<ManagerEvent> tcs) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value) => tcs.TrySetResult(value);
        public void OnError(Exception error) => tcs.TrySetException(error);
        public void OnCompleted() { }
    }
}
