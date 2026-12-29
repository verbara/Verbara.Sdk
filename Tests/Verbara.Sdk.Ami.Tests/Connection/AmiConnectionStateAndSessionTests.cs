using System.Collections.Concurrent;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Enums;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// <see cref="IAmiConnection.StateAndSession"/> on the SDK's connection: the state and the number of the most recent
/// session to reach <see cref="AmiConnectionState.Connected"/>, read together and synchronously. The number starts at 0,
/// is 1 once the first session connects, moves on only when a new session connects, and does not wait for
/// <see cref="AmiConnection.StateChanged"/> or <see cref="AmiConnection.Reconnected"/> to be delivered.
/// </summary>
/// <remarks>
/// A real <see cref="AmiConnection"/> over the in-memory <see cref="PipedSocket"/> harness. Every read is taken through
/// <see cref="IAmiConnection"/>, where the member is declared, while the connection is parked where the test holds it:
/// a connect attempt waits for its banner until the test plays the peer, the reconnect loop waits out a backoff far
/// longer than the test, or an event of the new session has been dispatched. Every wait is bounded by
/// <see cref="Bound"/>, a hang bound a healthy run never reaches.
/// </remarks>
public sealed class AmiConnectionStateAndSessionTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>The message the torn-read test fails with; the widened-window control matches on it.</summary>
    internal const string TornPair = "a read paired Connected with the lost session's number";

    [Fact]
    public async Task StateAndSession_ShouldReadInitialAndZero_ThenConnectedAndOne_WhenTheFirstSessionConnects()
    {
        using var peerCts = new CancellationTokenSource(Bound * 3);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, autoReconnect: false, TimeSpan.FromMilliseconds(1));
        IAmiConnection reads = connection;

        var beforeAnyConnect = reads.StateAndSession;
        var connect = connection.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
        var first = await sockets.NextAsync(peerCts.Token).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var connecting = reads.StateAndSession;
        await first.CompleteLoginAsync(peerCts.Token).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await connect.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var connected = reads.StateAndSession;

        using (new AssertionScope())
        {
            Pair(beforeAnyConnect).Should().Be((AmiConnectionState.Initial, 0L), "no session has connected yet");
            Pair(connecting).Should().Be((AmiConnectionState.Connecting, 0L), "the first session has not connected yet");
            Pair(connected).Should().Be((AmiConnectionState.Connected, 1L), "sessions are numbered from one");
        }
    }

    [Fact]
    public async Task StateAndSession_ShouldNumberEachConnectionFromOne_WhenTwoConnectionsAreConnectedOnce()
    {
        using var peerCts = new CancellationTokenSource(Bound * 3);
        var firstSockets = new PipedSocketFactory();
        var secondSockets = new PipedSocketFactory();
        await using var first = Create(firstSockets, autoReconnect: false, TimeSpan.FromMilliseconds(1));
        await using var second = Create(secondSockets, autoReconnect: false, TimeSpan.FromMilliseconds(1));

        await ConnectSessionAsync(first, firstSockets, peerCts.Token);
        await ConnectSessionAsync(second, secondSockets, peerCts.Token);
        var fromFirst = ((IAmiConnection)first).StateAndSession;
        var fromSecond = ((IAmiConnection)second).StateAndSession;

        using (new AssertionScope())
        {
            Pair(fromFirst).Should().Be((AmiConnectionState.Connected, 1L));
            Pair(fromSecond).Should().Be((AmiConnectionState.Connected, 1L),
                "a number names a session only within its connection object, so snapshots of two connections are not comparable");
        }
    }

    [Fact]
    public async Task StateAndSession_ShouldReadTheNewSession_WhenItConnectsWhileAStateChangedHandlerIsStuck()
    {
        using var peerCts = new CancellationTokenSource(Bound * 3);
        using var stuck = new ManualResetEventSlim();
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, autoReconnect: true, TimeSpan.FromMilliseconds(1));
        IAmiConnection reads = connection;
        try
        {
            await ConnectSessionAsync(connection, sockets, peerCts.Token);
            var loaded = reads.StateAndSession;
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reconnected = 0;
            connection.StateChanged += _ =>
            {
                held.TrySetResult();
                stuck.Wait(Bound * 3, CancellationToken.None);
            };
            connection.Reconnected += () => Interlocked.Increment(ref reconnected);
            var newSessionEvent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.OnEvent += _ =>
            {
                newSessionEvent.TrySetResult();
                return ValueTask.CompletedTask;
            };

            sockets.Created[0].CloseFromPeer();
            await held.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
            var second = await sockets.NextAsync(peerCts.Token).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
            await second.CompleteLoginAsync(peerCts.Token).WaitAsync(Bound, TestContext.Current.CancellationToken);
            // The new session's pump dispatches only once the session is Connected: this event is the causal fence.
            await second.WriteEventAsync("PeerStatus").WaitAsync(Bound, TestContext.Current.CancellationToken);
            await newSessionEvent.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
            var later = reads.StateAndSession;

            using (new AssertionScope())
            {
                Volatile.Read(ref reconnected).Should().Be(0, "premise: Reconnected waits behind the stuck handler");
                reads.State.Should().Be(AmiConnectionState.Connected, "premise: State alone reads Connected at both reads");
                Pair(loaded).Should().Be((AmiConnectionState.Connected, 1L));
                Pair(later).Should().Be((AmiConnectionState.Connected, 2L),
                    "the reconnect is visible at the read, whatever the queue has delivered");
                later.IsSameLiveSessionAs(loaded).Should().BeFalse("the session the reader loaded from was lost");
            }
        }
        finally
        {
            stuck.Set();
        }
    }

    [Fact]
    public async Task StateAndSession_ShouldKeepTheLostNumber_WhileTheLoopIsConnectingTheNextSession()
    {
        using var peerCts = new CancellationTokenSource(Bound * 3);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, autoReconnect: true, TimeSpan.FromMilliseconds(1));
        IAmiConnection reads = connection;
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Reconnected += () => reconnected.TrySetResult();

        await ConnectSessionAsync(connection, sockets, peerCts.Token);
        sockets.Created[0].CloseFromPeer();
        var second = await sockets.NextAsync(peerCts.Token).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var connecting = reads.StateAndSession;
        await second.CompleteLoginAsync(peerCts.Token).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await reconnected.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var connected = reads.StateAndSession;

        using (new AssertionScope())
        {
            Pair(connecting).Should().Be((AmiConnectionState.Connecting, 1L),
                "the attempt has not connected, so the number is still the lost session's");
            Pair(connected).Should().Be((AmiConnectionState.Connected, 2L), "the next session connected");
        }
    }

    [Fact]
    public async Task StateAndSession_ShouldKeepTheNumberThroughReconnectingAndTheCallersEnding_WhenTheLoopIsInItsBackoff()
    {
        using var peerCts = new CancellationTokenSource(Bound * 3);
        var sockets = new PipedSocketFactory();
        // A backoff far longer than the test: the loop stays Reconnecting until the caller ends the connection.
        await using var connection = Create(sockets, autoReconnect: true, TimeSpan.FromHours(1));
        IAmiConnection reads = connection;
        var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.StateChanged += change =>
        {
            if (change.Current == AmiConnectionState.Reconnecting)
                reconnecting.TrySetResult();
        };

        await ConnectSessionAsync(connection, sockets, peerCts.Token);
        sockets.Created[0].CloseFromPeer();
        await reconnecting.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var inBackoff = reads.StateAndSession;
        await connection.DisconnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var ended = reads.StateAndSession;

        using (new AssertionScope())
        {
            Pair(inBackoff).Should().Be((AmiConnectionState.Reconnecting, 1L), "a loss does not move the number");
            Pair(ended).Should().Be((AmiConnectionState.Disconnected, 1L), "nor does the caller's ending");
        }
    }

    [Fact]
    public async Task StateAndSession_ShouldReadTheNextNumber_WhenTheCallerConnectsAgainAfterALossForGood()
    {
        using var peerCts = new CancellationTokenSource(Bound * 3);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, autoReconnect: false, TimeSpan.FromMilliseconds(1));
        IAmiConnection reads = connection;
        var final = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.StateChanged += change =>
        {
            if (change.IsFinal)
                final.TrySetResult();
        };

        await ConnectSessionAsync(connection, sockets, peerCts.Token);
        sockets.Created[0].CloseFromPeer();
        await final.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var lost = reads.StateAndSession;
        await ConnectSessionAsync(connection, sockets, peerCts.Token);
        var again = reads.StateAndSession;

        using (new AssertionScope())
        {
            Pair(lost).Should().Be((AmiConnectionState.Disconnected, 1L), "the loss for good keeps the lost session's number");
            Pair(again).Should().Be((AmiConnectionState.Connected, 2L), "the caller's connect starts the next session");
        }
    }

    /// <summary>
    /// Reads taken while the reconnect loop connects the next session never pair <see cref="AmiConnectionState.Connected"/>
    /// with the lost session's number: the connection never held that pair. A reader that loads the number and the state
    /// separately can return it — the number read during the loss, the state read after the new session connected —
    /// which is the miss a consumer makes when it concludes "same session" across a reconnect.
    /// </summary>
    /// <remarks>
    /// On an unpatched build the window between two separate loads is a few instructions wide and this test passes by
    /// luck as well as by design. The widened-window control inserts a delay inside the read to tell the two apart: a
    /// two-load read fails with <see cref="TornPair"/>, the single-load read does not.
    /// </remarks>
    [Fact]
    public async Task StateAndSession_ShouldNeverPairConnectedWithTheLostNumber_WhenReadWhileTheNextSessionConnects()
    {
        using var peerCts = new CancellationTokenSource(Bound * 3);
        using var readerCts = new CancellationTokenSource(Bound);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets, autoReconnect: true, TimeSpan.FromMilliseconds(1));
        IAmiConnection reads = connection;

        await ConnectSessionAsync(connection, sockets, peerCts.Token);
        sockets.Created[0].CloseFromPeer();
        var second = await sockets.NextAsync(peerCts.Token).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var lostTime = reads.StateAndSession;

        var torn = new ConcurrentQueue<AmiConnectionSnapshot>();
        var firstReadDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(() =>
        {
            var last = default(AmiConnectionSnapshot);
            while (!readerCts.IsCancellationRequested)
            {
                last = reads.StateAndSession;
                if (last is { State: AmiConnectionState.Connected, SessionNumber: 1 })
                    torn.Enqueue(last);
                firstReadDone.TrySetResult();
                if (last.SessionNumber == 2)
                    break;
            }

            return last;
        }, CancellationToken.None);
        await firstReadDone.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await second.CompleteLoginAsync(peerCts.Token).WaitAsync(Bound, TestContext.Current.CancellationToken);
        var lastRead = await reader.WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            Pair(lostTime).Should().Be((AmiConnectionState.Connecting, 1L),
                "premise: the read before the reader started shows the lost session's number, not connected");
            lastRead.SessionNumber.Should().Be(2, "premise: the reader ran until the next session connected");
            torn.Should().BeEmpty(TornPair);
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────────────────────

    private static (AmiConnectionState State, long? SessionNumber) Pair(AmiConnectionSnapshot snapshot) =>
        (snapshot.State, snapshot.SessionNumber);

    private static AmiConnection Create(PipedSocketFactory sockets, bool autoReconnect, TimeSpan reconnectDelay) =>
        new(Options.Create(new AmiConnectionOptions
        {
            Hostname = "localhost",
            Username = "admin",
            Password = "secret",
            ConnectionTimeout = PipedSocketFactory.ConnectLimit,
            DefaultResponseTimeout = PipedSocketFactory.ConnectLimit,
            EnableHeartbeat = false,
            AutoReconnect = autoReconnect,
            ReconnectInitialDelay = reconnectDelay,
            ReconnectMaxDelay = reconnectDelay > TimeSpan.FromSeconds(30) ? reconnectDelay : TimeSpan.FromSeconds(30),
            DefaultEventTimeout = TimeSpan.Zero,
        }), sockets, NullLogger<AmiConnection>.Instance);

    /// <summary>The caller's connect, with the peer of the socket it creates playing the login.</summary>
    private static async Task ConnectSessionAsync(AmiConnection connection, PipedSocketFactory sockets, CancellationToken peer)
    {
        var connect = connection.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
        var socket = await sockets.NextAsync(peer).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        await socket.CompleteLoginAsync(peer).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await connect.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }
}
