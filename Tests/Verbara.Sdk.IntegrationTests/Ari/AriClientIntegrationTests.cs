using Verbara.Sdk;
using Verbara.Sdk.Ari.Client;
using Verbara.Sdk.Ari.Events;
using Verbara.Sdk.IntegrationTests.Infrastructure;
using FluentAssertions;

namespace Verbara.Sdk.IntegrationTests.Ari;

[Collection("Integration")]
[Trait("Category", "Integration")]
public sealed class AriClientIntegrationTests : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture;
    private AriClient? _client;

    public AriClientIntegrationTests(IntegrationFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        _client = AsteriskFixture.CreateAriClient(_fixture);
        await _client.ConnectAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null) await _client.DisposeAsync();
    }

    [Fact]
    public void Connect_ShouldSetIsConnectedToTrue()
    {
        _client!.IsConnected.Should().BeTrue();
    }

    [Fact]
    public async Task CreateChannel_ShouldReturnChannel()
    {
        var channel = await _client!.Channels.CreateAsync("Local/100@default", AsteriskFixture.AriApp, TestContext.Current.CancellationToken);
        channel.Should().NotBeNull();
        channel.Id.Should().NotBeNullOrEmpty();

        // Clean up
        try { await _client.Channels.HangupAsync(channel.Id, TestContext.Current.CancellationToken); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* best effort */ }
    }

    [Fact]
    public async Task CreateBridge_ShouldReturnBridge()
    {
        var bridge = await _client!.Bridges.CreateAsync("mixing", "test-bridge", TestContext.Current.CancellationToken);
        bridge.Should().NotBeNull();
        bridge.Id.Should().NotBeNullOrEmpty();

        // Clean up
        try { await _client.Bridges.DestroyAsync(bridge.Id, TestContext.Current.CancellationToken); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* best effort */ }
    }

    [Fact]
    public async Task Subscribe_ShouldReceiveEvents()
    {
        var eventReceived = new TaskCompletionSource<AriEvent>();
        using var sub = _client!.Subscribe(new TestObserver(eventReceived));

        // Create a channel to trigger StasisStart
        var channel = await _client.Channels.CreateAsync("Local/300@default", AsteriskFixture.AriApp, TestContext.Current.CancellationToken);

        try
        {
            var evt = await eventReceived.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            evt.Should().NotBeNull();
            evt.Type.Should().NotBeNullOrEmpty();
        }
        finally
        {
            try { await _client.Channels.HangupAsync(channel.Id, TestContext.Current.CancellationToken); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* best effort */ }
        }
    }

    [Fact]
    public async Task Disconnect_ShouldSetIsConnectedToFalse()
    {
        await _client!.DisconnectAsync(TestContext.Current.CancellationToken);
        _client.IsConnected.Should().BeFalse();
        _client = null;
    }

    [Fact]
    public async Task CreateBridgeAndAddChannel_ShouldWork()
    {
        var bridge = await _client!.Bridges.CreateAsync("mixing", "test-bridge-add", TestContext.Current.CancellationToken);

        // Subscribe BEFORE creating the channel so we don't miss StasisStart.
        var stasisStarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = _client.Subscribe(new StasisStartObserver(stasisStarted));

        var channel = await _client.Channels.CreateAsync("Local/100@default", AsteriskFixture.AriApp, TestContext.Current.CancellationToken);

        try
        {
            // Wait for Asterisk to actually attach the channel to the Stasis app
            // before adding it to the bridge. Channels.CreateAsync returns as soon
            // as Asterisk accepts the request — the channel enters Stasis slightly
            // later, and AddChannelAsync racing ahead produces a 422
            // "Channel not in Stasis application" error.
            var startedChannelId = await stasisStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            startedChannelId.Should().Be(channel.Id);

            await _client.Bridges.AddChannelAsync(bridge.Id, channel.Id, TestContext.Current.CancellationToken);

            var updatedBridge = await _client.Bridges.GetAsync(bridge.Id, TestContext.Current.CancellationToken);
            updatedBridge.Channels.Should().Contain(channel.Id);
        }
        finally
        {
            try { await _client.Channels.HangupAsync(channel.Id, TestContext.Current.CancellationToken); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* best effort */ }
            try { await _client.Bridges.DestroyAsync(bridge.Id, TestContext.Current.CancellationToken); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* best effort */ }
        }
    }

    private sealed class TestObserver(TaskCompletionSource<AriEvent> tcs) : IObserver<AriEvent>
    {
        public void OnNext(AriEvent value) => tcs.TrySetResult(value);
        public void OnError(Exception error) => tcs.TrySetException(error);
        public void OnCompleted() { }
    }

    private sealed class StasisStartObserver(TaskCompletionSource<string> tcs) : IObserver<AriEvent>
    {
        public void OnNext(AriEvent value)
        {
            if (value is StasisStartEvent start && start.Channel?.Id is { } id)
                tcs.TrySetResult(id);
        }
        public void OnError(Exception error) => tcs.TrySetException(error);
        public void OnCompleted() { }
    }
}
