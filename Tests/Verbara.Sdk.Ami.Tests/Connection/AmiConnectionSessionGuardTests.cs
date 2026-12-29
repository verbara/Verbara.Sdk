using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Responses;
using Verbara.Sdk.Enums;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// The connection's two counts the session engine reads with its loss mark: the <c>Events</c> and <c>Filter</c> actions
/// written on each AMI session (an action that can change what Asterisk sends on the session), and the faults its
/// observers threw.
/// </summary>
public sealed class AmiConnectionSessionGuardTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _peerCts = new();

        public AmiConnection Connection { get; private set; } = null!;

        public PipedSocket Peer { get; set; } = null!;

        public PipedSocketFactory Factory { get; } = new();

        public static async Task<Rig> StartAsync(bool autoReconnect = false)
        {
            var rig = new Rig();
            rig.Connection = new AmiConnection(Options.Create(new AmiConnectionOptions
            {
                Hostname = "localhost",
                Username = "admin",
                Password = "secret",
                ConnectionTimeout = PipedSocketFactory.ConnectLimit,
                DefaultResponseTimeout = PipedSocketFactory.ConnectLimit,
                EnableHeartbeat = false,
                AutoReconnect = autoReconnect,
                ReconnectInitialDelay = TimeSpan.FromMilliseconds(1),
                DefaultEventTimeout = TimeSpan.Zero,
            }), rig.Factory, NullLogger<AmiConnection>.Instance);
            var loggedIn = rig.LoginNextAsync();
            await rig.Connection.ConnectAsync().AsTask().WaitAsync(Bound);
            rig.Peer = await loggedIn.WaitAsync(Bound);
            return rig;
        }

        public Task<PipedSocket> LoginNextAsync() => Task.Run(async () =>
        {
            var peer = await Factory.NextAsync(_peerCts.Token);
            await peer.CompleteLoginAsync(_peerCts.Token);
            return peer;
        }, _peerCts.Token);

        /// <summary>Sends <paramref name="action"/> through the plain path and answers it.</summary>
        public async Task SendAsync(ManagerAction action)
        {
            var sent = Connection.SendActionAsync(action).AsTask();
            var written = await Peer.ReadActionAsync(_peerCts.Token).WaitAsync(Bound)
                ?? throw new InvalidOperationException("The session ended before the action was written.");
            (await Peer.RespondAsync("Success", PipedSocket.ActionIdOf(written))).Should().BeTrue();
            await sent.WaitAsync(Bound);
        }

        /// <summary>Sends <paramref name="action"/> through the typed path and answers it.</summary>
        public async Task SendTypedAsync(ManagerAction action)
        {
            var sent = Connection.SendActionAsync<ManagerResponse>(action).AsTask();
            var written = await Peer.ReadActionAsync(_peerCts.Token).WaitAsync(Bound)
                ?? throw new InvalidOperationException("The session ended before the action was written.");
            (await Peer.RespondAsync("Success", PipedSocket.ActionIdOf(written))).Should().BeTrue();
            await sent.WaitAsync(Bound);
        }

        /// <summary>Starts <paramref name="action"/> through the event-generating path and waits until it is written.</summary>
        public async Task SendGeneratingAsync(ManagerAction action)
        {
            var enumerator = Connection.SendEventGeneratingActionAsync(action, TestContext.Current.CancellationToken)
                .GetAsyncEnumerator(TestContext.Current.CancellationToken);
            var moving = enumerator.MoveNextAsync().AsTask();
            var written = await Peer.ReadActionAsync(_peerCts.Token).WaitAsync(Bound)
                ?? throw new InvalidOperationException("The session ended before the action was written.");
            (await Peer.RespondAsync("Error", PipedSocket.ActionIdOf(written))).Should().BeTrue();
            try
            {
                await moving.WaitAsync(Bound);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not TimeoutException)
            {
                // The refusal ends the enumeration; only the write is under test.
            }
            await enumerator.DisposeAsync();
        }

        public long Session => Connection.DeliveredLossMark.Session;

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
            await _peerCts.CancelAsync();
            _peerCts.Dispose();
        }
    }

    [Fact]
    public async Task SessionShapingActions_ShouldCountEventsAndFilterOnEverySendPath_WhenTheyAreWritten()
    {
        await using var rig = await Rig.StartAsync();
        var before = rig.Connection.SessionShapingActions(rig.Session);

        await rig.SendAsync(new FilterAction { Operation = "Add", Filter = "!Event: Newexten" });
        await rig.SendTypedAsync(new EventsAction { EventMask = "on" });
        await rig.SendGeneratingAsync(new RawAction("FILTER"));
        await rig.SendAsync(new RawAction("events"));
        await rig.SendAsync(new PingAction());

        using var scope = new AssertionScope();
        before.Should().Be(0, "nothing was written on the session yet");
        rig.Connection.SessionShapingActions(rig.Session).Should().Be(4,
            "every Events or Filter action counts, typed or raw, whatever its case, on each send path; a Ping does not");
    }

    [Fact]
    public async Task SessionShapingActions_ShouldStartAtZero_WhenTheConnectionReconnectsToANewSession()
    {
        await using var rig = await Rig.StartAsync(autoReconnect: true);
        await rig.SendAsync(new FilterAction { Operation = "Add", Filter = "!Event: Newexten" });
        var first = rig.Session;

        var next = rig.LoginNextAsync();
        rig.Peer.CloseFromPeer();
        rig.Peer = await next.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await BoundedReconnectAsync(rig);

        using var scope = new AssertionScope();
        rig.Session.Should().BeGreaterThan(first, "premise: a new AMI session");
        rig.Connection.SessionShapingActions(first).Should().Be(1, "the earlier session keeps its count");
        rig.Connection.SessionShapingActions(rig.Session).Should().Be(0, "the new session has had none");
    }

    [Fact]
    public async Task SessionShapingActions_ShouldNotCount_WhenTheSendFindsTheSessionEnded()
    {
        await using var rig = await Rig.StartAsync();
        var session = rig.Session;
        rig.Peer.CloseFromPeer();
        var deadline = DateTime.UtcNow + Bound;
        while (rig.Connection.StateAndSession.State == AmiConnectionState.Connected && DateTime.UtcNow < deadline)
            await Task.Yield();

        var send = async () => await rig.Connection
            .SendActionAsync(new FilterAction { Operation = "Add", Filter = "!Event: Newexten" },
                TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);

        await send.Should().ThrowAsync<AmiNotConnectedException>("premise: the session is over");
        rig.Connection.SessionShapingActions(session).Should().Be(0,
            "a send counts only on the session its one state-and-session read found connected");
    }

    private static async Task BoundedReconnectAsync(Rig rig)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (rig.Connection.State != AmiConnectionState.Connected || rig.Session < 2)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The connection did not reconnect.");
            await Task.Yield();
        }
    }

    [Fact]
    public async Task ObserverFaultCount_ShouldCountEachObserverFault_WhenAnObserverThrows()
    {
        await using var rig = await Rig.StartAsync();
        using var thrower = rig.Connection.Subscribe(new Throwing());
        var before = rig.Connection.ObserverFaultCount;

        (await rig.Peer.WriteEventAsync("PeerStatus", [new("Peer", "PJSIP/x")])).Should().BeTrue();
        (await rig.Peer.WriteEventAsync("PeerStatus", [new("Peer", "PJSIP/y")])).Should().BeTrue();
        await rig.SendAsync(new PingAction());
        var deadline = DateTime.UtcNow + Bound;
        while (rig.Connection.ObserverFaultCount < before + 2 && DateTime.UtcNow < deadline)
            await Task.Yield();

        rig.Connection.ObserverFaultCount.Should().Be(before + 2, "each event the observer threw on is one fault");
    }

    private sealed class Throwing : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value) => throw new InvalidOperationException("observer fault");

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }
}
