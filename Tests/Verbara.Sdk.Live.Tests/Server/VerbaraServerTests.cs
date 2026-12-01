using System.Diagnostics.CodeAnalysis;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Live.Server;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Verbara.Sdk.Live.Tests.Server;

[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class VerbaraServerTests : IAsyncLifetime
{
    private readonly IAmiConnection _connection;
    private readonly VerbaraServer _sut;
    private IObserver<ManagerEvent>? _capturedObserver;

    public VerbaraServerTests()
    {
        _connection = Substitute.For<IAmiConnection>();

        // Capture the observer when Subscribe is called
        _connection.Subscribe(Arg.Do<IObserver<ManagerEvent>>(obs => _capturedObserver = obs))
            .Returns(Substitute.For<IDisposable>());

        // Return empty event streams for initial state load
        _connection.SendEventGeneratingActionAsync(Arg.Any<ManagerAction>(), Arg.Any<CancellationToken>())
            .Returns(EmptyAsyncEnumerable());

        _sut = new VerbaraServer(_connection, NullLogger<VerbaraServer>.Instance);
    }

    /// <summary>Bound on the class cleanup, so a hang there fails the test instead of stalling the lane.</summary>
    private static readonly TimeSpan CleanupBound = TimeSpan.FromSeconds(30);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => new(ReleaseAsync().WaitAsync(CleanupBound));

    private async Task ReleaseAsync()
    {
        await _sut.DisposeAsync();
    }

    private static async IAsyncEnumerable<ManagerEvent> EmptyAsyncEnumerable()
    {
        await Task.CompletedTask;
        yield break;
    }

    [Fact]
    public async Task StartAsync_ShouldSubscribeToConnection()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _connection.Received(1).Subscribe(Arg.Any<IObserver<ManagerEvent>>());
        _capturedObserver.Should().NotBeNull();
    }

    [Fact]
    public async Task StartAsync_ShouldPopulateChannelsFromStatusAction()
    {
        // Return a StatusEvent for initial state
        var statusEvent = new Verbara.Sdk.Ami.Events.StatusEvent
        {
            UniqueId = "123.1",
            Channel = "PJSIP/2000-001",
        };
        _connection.SendEventGeneratingActionAsync(Arg.Any<ManagerAction>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                if (callInfo.Arg<ManagerAction>() is StatusAction)
                    return ToAsyncEnumerable(statusEvent);
                return EmptyAsyncEnumerable();
            });

        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _sut.Channels.ChannelCount.Should().Be(1);
    }

    [Fact]
    public async Task EventObserver_ShouldRouteNewChannelEvent_ToChannelManager()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);
        _capturedObserver.Should().NotBeNull();

        var evt = new NewChannelEvent
        {
            UniqueId = "999.1",
            Channel = "PJSIP/5000-001",
            ChannelState = "Up",
            CallerIdNum = "5551234"
        };
        _capturedObserver!.OnNext(evt);

        _sut.Channels.ChannelCount.Should().Be(1);
        _sut.Channels.GetByUniqueId("999.1").Should().NotBeNull();
    }

    [Fact]
    public async Task EventObserver_ShouldRouteHangupEvent_ToChannelManager()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        // Add channel first
        _capturedObserver!.OnNext(new NewChannelEvent
        {
            UniqueId = "999.1", Channel = "PJSIP/5000-001", ChannelState = "Up"
        });
        _sut.Channels.ChannelCount.Should().Be(1);

        // Hangup
        _capturedObserver.OnNext(new HangupEvent
        {
            UniqueId = "999.1", Cause = 16
        });
        _sut.Channels.ChannelCount.Should().Be(0);
    }

    [Fact]
    public async Task EventObserver_ShouldRouteQueueMemberAddedEvent_ToQueueManager()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _capturedObserver!.OnNext(new QueueMemberAddedEvent
        {
            Queue = "support",
            Interface = "PJSIP/2000",
            MemberName = "Agent 2000",
            Penalty = 0,
            Paused = false,
            Status = 1
        });

        _sut.Queues.QueueCount.Should().Be(1);
    }

    [Fact]
    public async Task EventObserver_ShouldRouteAgentLoginEvent_ToAgentManager()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _capturedObserver!.OnNext(new AgentLoginEvent
        {
            Agent = "1001",
            Channel = "PJSIP/1001"
        });

        _sut.Agents.AgentCount.Should().Be(1);
        _sut.Agents.GetById("1001").Should().NotBeNull();
    }

    [Fact]
    public async Task DisposeAsync_ShouldUnsubscribeFromConnection()
    {
        var subscription = Substitute.For<IDisposable>();
        _connection.Subscribe(Arg.Any<IObserver<ManagerEvent>>()).Returns(subscription);

        await _sut.StartAsync(TestContext.Current.CancellationToken);
        await _sut.DisposeAsync();

        subscription.Received(1).Dispose();
    }

    [Fact]
    public async Task ConnectionLost_ShouldFire_WhenObserverOnError()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        Exception? firedWith = null;
        _sut.ConnectionLost += ex => firedWith = ex;

        var testEx = new InvalidOperationException("connection lost");
        _capturedObserver!.OnError(testEx);

        firedWith.Should().BeSameAs(testEx);
    }

    [Fact]
    public async Task ConnectionLost_ShouldFire_WhenObserverOnCompleted()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        var fired = false;
        _sut.ConnectionLost += _ => fired = true;

        _capturedObserver!.OnCompleted();

        fired.Should().BeTrue();
    }

    [Fact]
    public async Task OriginateAsync_ShouldDelegateToConnection()
    {
        var originateResponse = new Verbara.Sdk.Ami.Events.OriginateResponseEvent
        {
            Response = "Success",
            Channel = "PJSIP/2000-001"
        };
        _connection.SendEventGeneratingActionAsync(Arg.Any<ManagerAction>(), Arg.Any<CancellationToken>())
            .Returns(ToAsyncEnumerable(originateResponse));

        await _sut.StartAsync(TestContext.Current.CancellationToken);

        var result = await _sut.OriginateAsync("PJSIP/2000", "default", "100", cancellationToken: TestContext.Current.CancellationToken);

        result.Success.Should().BeTrue();
        result.ChannelId.Should().Be("PJSIP/2000-001");
    }

    [Fact]
    public async Task StartAsync_ShouldPopulateQueuesFromQueueStatusAction()
    {
        var queueParams = new Verbara.Sdk.Ami.Events.QueueParamsEvent
        {
            Queue = "sales",
            Max = 10,
            Strategy = "ringall"
        };
        _connection.SendEventGeneratingActionAsync(Arg.Any<ManagerAction>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                if (callInfo.Arg<ManagerAction>() is QueueStatusAction)
                    return ToAsyncEnumerable(queueParams);
                return EmptyAsyncEnumerable();
            });

        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _sut.Queues.QueueCount.Should().Be(1);
    }

    [Fact]
    public async Task StartAsync_ShouldPopulateAgentsFromAgentsAction()
    {
        var agentEvent = new Verbara.Sdk.Ami.Events.AgentsEvent
        {
            Agent = "2001",
            Status = "AGENT_IDLE"
        };
        _connection.SendEventGeneratingActionAsync(Arg.Any<ManagerAction>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                if (callInfo.Arg<ManagerAction>() is AgentsAction)
                    return ToAsyncEnumerable(agentEvent);
                return EmptyAsyncEnumerable();
            });

        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _sut.Agents.AgentCount.Should().Be(1);
    }

    [Fact]
    public async Task StartAsync_ShouldPopulateChannelsAndQueues_WhenAgentsActionReturnsEmpty()
    {
        var statusEvent = new Verbara.Sdk.Ami.Events.StatusEvent
        {
            UniqueId = "500.1",
            Channel = "PJSIP/5000-001",
        };
        var queueParams = new Verbara.Sdk.Ami.Events.QueueParamsEvent
        {
            Queue = "support",
            Max = 5,
            Strategy = "ringall"
        };
        _connection.SendEventGeneratingActionAsync(Arg.Any<ManagerAction>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => callInfo.Arg<ManagerAction>() switch
            {
                StatusAction => ToAsyncEnumerable(statusEvent),
                QueueStatusAction => ToAsyncEnumerable(queueParams),
                _ => EmptyAsyncEnumerable(), // AgentsAction → empty
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await _sut.StartAsync(cts.Token);

        _sut.Channels.ChannelCount.Should().Be(1);
        _sut.Queues.QueueCount.Should().Be(1);
        _sut.Agents.AgentCount.Should().Be(0);
    }

    private static async IAsyncEnumerable<ManagerEvent> ToAsyncEnumerable(ManagerEvent evt)
    {
        await Task.CompletedTask;
        yield return evt;
    }
}
