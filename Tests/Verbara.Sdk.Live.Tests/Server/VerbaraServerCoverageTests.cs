using System.Diagnostics.CodeAnalysis;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Live.Server;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Verbara.Sdk.Live.Tests.Server;

[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class VerbaraServerCoverageTests : IAsyncLifetime
{
    private readonly IAmiConnection _connection;
    private readonly VerbaraServer _sut;
    private IObserver<ManagerEvent>? _capturedObserver;

    public VerbaraServerCoverageTests()
    {
        _connection = Substitute.For<IAmiConnection>();
        _connection.Subscribe(Arg.Do<IObserver<ManagerEvent>>(obs => _capturedObserver = obs))
            .Returns(Substitute.For<IDisposable>());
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
    public async Task EventObserver_OnError_ShouldNotThrow()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        var act = () => _capturedObserver!.OnError(new InvalidOperationException("test"));
        act.Should().NotThrow();
    }

    [Fact]
    public async Task EventObserver_OnCompleted_ShouldFireConnectionLost()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        Exception? capturedEx = null;
        bool fired = false;
        _sut.ConnectionLost += ex =>
        {
            fired = true;
            capturedEx = ex;
        };

        _capturedObserver!.OnCompleted();

        fired.Should().BeTrue();
        capturedEx.Should().BeNull();
    }

    [Fact]
    public async Task EventObserver_OnError_ShouldFireConnectionLost_WithException()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        Exception? capturedEx = null;
        _sut.ConnectionLost += ex => capturedEx = ex;

        var testException = new InvalidOperationException("connection error");
        _capturedObserver!.OnError(testException);

        capturedEx.Should().BeSameAs(testException);
    }

    [Fact]
    public async Task EventObserver_ShouldIgnoreUnknownEventTypes()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        var act = () => _capturedObserver!.OnNext(new ReloadEvent());
        act.Should().NotThrow();
    }

    [Fact]
    public async Task EventObserver_ShouldHandleNewExtenEvent()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _capturedObserver!.OnNext(new NewChannelEvent
        {
            UniqueId = "uid-1", Channel = "PJSIP/100-001", ChannelState = "Up"
        });
        _capturedObserver.OnNext(new NewExtenEvent
        {
            UniqueId = "uid-1", Context = "internal", Exten = "200", Extension = "200", Priority = 2,
            Application = "Dial", AppData = "PJSIP/200"
        });

        var ch = _sut.Channels.GetByUniqueId("uid-1");
        ch.Should().NotBeNull();
        ch!.Context.Should().Be("internal", "the observer hands the Newexten's location to the table");
        ch.Extension.Should().Be("200");
        ch.Priority.Should().Be(2);
        ch.ExtensionHistory.Should().ContainSingle();
    }

    [Fact]
    public async Task EventObserver_ShouldHandleNewCallerIdEvent()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _capturedObserver!.OnNext(new NewChannelEvent
        {
            UniqueId = "uid-1", Channel = "PJSIP/100-001", ChannelState = "Up", CallerIdNum = "<unknown>", CallerIdName = "<unknown>"
        });
        _capturedObserver.OnNext(new NewCallerIdEvent { UniqueId = "uid-1", CallerIdNum = "7100", CallerIdName = "Capture" });

        var ch = _sut.Channels.GetByUniqueId("uid-1");
        ch!.CallerIdNum.Should().Be("7100", "the observer hands the NewCallerid's identity to the table");
        ch.CallerIdName.Should().Be("Capture");
    }

    [Fact]
    public async Task EventObserver_ShouldHandleHangupEvent()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _capturedObserver!.OnNext(new NewChannelEvent
        {
            UniqueId = "uid-1", Channel = "PJSIP/100-001", ChannelState = "Up"
        });
        _capturedObserver.OnNext(new HangupEvent { UniqueId = "uid-1" });

        _sut.Channels.GetByUniqueId("uid-1").Should().BeNull();
    }

    [Fact]
    public async Task EventObserver_ShouldHandlePeerStatusEvent()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        var act = () => _capturedObserver!.OnNext(new PeerStatusEvent
        {
            Peer = "PJSIP/100", PeerStatus = "Registered"
        });
        act.Should().NotThrow();
    }

    [Fact]
    public async Task EventObserver_ShouldHandleVarSetEvent()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        var act = () => _capturedObserver!.OnNext(new VarSetEvent
        {
            UniqueId = "uid-1", Variable = "CHANNEL(musicclass)", Value = "default"
        });
        act.Should().NotThrow();
    }

    [Fact]
    public async Task EventObserver_ShouldHandleMultipleNewChannelEvents()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        for (int i = 0; i < 5; i++)
        {
            _capturedObserver!.OnNext(new NewChannelEvent
            {
                UniqueId = $"uid-{i}", Channel = $"PJSIP/10{i}-001", ChannelState = "Up"
            });
        }

        _sut.Channels.ChannelCount.Should().Be(5);
    }

    [Fact]
    public async Task EventObserver_ShouldHandleMultipleQueueMemberAddedEvents()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _capturedObserver!.OnNext(new QueueMemberAddedEvent
        {
            Queue = "sales", Interface = "PJSIP/2000", MemberName = "Agent 2000", Penalty = 0
        });
        _capturedObserver.OnNext(new QueueMemberAddedEvent
        {
            Queue = "sales", Interface = "PJSIP/2001", MemberName = "Agent 2001", Penalty = 3
        });

        var queue = _sut.Queues.GetByName("sales")!;
        queue.MemberCount.Should().Be(2);
        queue.Members["PJSIP/2001"].Penalty.Should().Be(3);
    }

    [Fact]
    public async Task EventObserver_ShouldHandleAgentRingNoAnswerEvent()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _capturedObserver!.OnNext(new AgentLoginEvent { Agent = "1001", Channel = "PJSIP/1001" });
        _capturedObserver.OnNext(new AgentConnectEvent { Agent = "1001", Channel = "PJSIP/1001-001" });
        _capturedObserver.OnNext(new AgentRingNoAnswerEvent { Agent = "1001" });

        var agent = _sut.Agents.GetById("1001");
        agent.Should().NotBeNull();
    }

    [Fact]
    public async Task EventObserver_ShouldHandleAttendedTransferEvent()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        var act = () => _capturedObserver!.OnNext(new AttendedTransferEvent
        {
            OrigTransfererChannel = "PJSIP/100-001",
            OrigTransfererUniqueid = "uid-1",
            SecondTransfererChannel = "PJSIP/200-001",
            SecondTransfererUniqueid = "uid-2"
        });
        act.Should().NotThrow();
    }

    [Fact]
    public async Task EventObserver_ShouldHandleBlindTransferEvent()
    {
        await _sut.StartAsync(TestContext.Current.CancellationToken);

        var act = () => _capturedObserver!.OnNext(new BlindTransferEvent
        {
            TransfererChannel = "PJSIP/100-001"
        });
        act.Should().NotThrow();
    }
}
