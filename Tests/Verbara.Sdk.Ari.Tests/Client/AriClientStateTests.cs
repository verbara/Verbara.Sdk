using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading.Channels;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Client;
using Verbara.Sdk.Ari.Diagnostics;
using Verbara.Sdk.Ari.Tests.TestSupport;
using Verbara.Sdk.Enums;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ari.Tests.Client;

public sealed class AriClientStateTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    // A consumer compiled against an earlier version may have stored these numbers.
    [Theory]
    [InlineData(AriConnectionState.Initial, 0)]
    [InlineData(AriConnectionState.Connecting, 1)]
    [InlineData(AriConnectionState.Connected, 2)]
    [InlineData(AriConnectionState.Reconnecting, 3)]
    [InlineData(AriConnectionState.Disconnecting, 4)]
    [InlineData(AriConnectionState.Disconnected, 5)]
    [InlineData(AriConnectionState.Faulted, 6)]
    public void AriConnectionState_ShouldKeepItsNumber_WhenRestOnlyIsAppended(AriConnectionState state, int expected)
    {
        ((int)state).Should().Be(expected);
    }

    [Fact]
    public void AriConnectionState_ShouldEndWithRestOnly_WhenListedInNumericOrder()
    {
        Enum.GetValues<AriConnectionState>().Should().EndWith(AriConnectionState.RestOnly);
        Enum.GetValues<AriConnectionState>().Should().HaveCount(8);
    }

    // The reconnect loop's dial bound, as the requirement states it.
    private static readonly TimeSpan ReconnectDialBound = TimeSpan.FromSeconds(5);

    // How long a disconnect waits for the far end to answer its close, as the requirement states it.
    private static readonly TimeSpan CloseBound = TimeSpan.FromSeconds(5);

    // The caller's own dial bound, as the requirement states it: the reconnect dial's.
    private static readonly TimeSpan CallerDialBound = TimeSpan.FromSeconds(5);

    private static AriClient CreateClient()
    {
        var options = Options.Create(new AriClientOptions
        {
            BaseUrl = "http://localhost:8088",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app"
        });
        return new AriClient(options, NullLogger<AriClient>.Instance);
    }

    private static async Task<bool> WaitForAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return true;
            await Task.Delay(10); // fence-allow: LOOP-DRIVER — AriClient exposes State but no state-change signal; bounded by the caller's timeout
        }
        return predicate();
    }

    [Fact]
    public async Task DisposeAsync_ShouldStopReconnecting_WhenDisposedWhileReconnecting()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();

        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var sut = new AriClient(Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app",
            ReconnectInitialDelay = TimeSpan.FromMilliseconds(500)
        }), NullLogger<AriClient>.Instance);
        // The backoff waits on a manual clock that only this test moves, so it cannot end before the disposal
        // however long the steps up to it take on a loaded machine.
        var backoffClock = new FakeTimeProvider();
        sut.ReconnectDelayTimeProvider = backoffClock;

        // Accept the events socket, complete the upgrade, then drop it: the client falls into its backoff.
        var firstConnection = Task.Run(async () =>
        {
            using var accepted = await server.AcceptTcpClientAsync();
            var stream = accepted.GetStream();
            var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, CancellationToken.None);
            await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, CancellationToken.None);
        }, TestContext.Current.CancellationToken);
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        await firstConnection;

        var backoff = await backoffClock.TimersCreated.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
        backoff.DueTime.Should().Be(TimeSpan.FromMilliseconds(500), "dropping the events socket starts the reconnect backoff");
        sut.State.Should().Be(AriConnectionState.Reconnecting);

        await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

        // Several backoff periods later, a disposed client must not have dialled back in.
        backoffClock.Advance(TimeSpan.FromSeconds(5));
        using var window = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var redial = async () =>
        {
            using var late = await server.AcceptTcpClientAsync(window.Token);
        };
        await redial.Should().ThrowAsync<OperationCanceledException>("a disposed client must not reconnect");
        sut.State.Should().Be(AriConnectionState.Disconnected, "disposal ended the reconnect backoff");
    }

    [Fact]
    public async Task ConnectAsync_ShouldFaultAndStopReconnecting_WhenReconnectIsAnsweredUnauthorized()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var serverStop = new CancellationTokenSource();

        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var logger = new RecordingLogger();
        var sut = new AriClient(Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app",
            ReconnectInitialDelay = TimeSpan.FromMilliseconds(20),
            ReconnectMaxDelay = TimeSpan.FromMilliseconds(20),
            // Backstop one dial past the 401: a client that retried it still ends, through ReconnectGaveUp.
            MaxReconnectAttempts = 4
        }), logger);

        // Accept the events socket, complete the upgrade, then drop it: the client starts reconnecting.
        var firstConnection = Task.Run(async () =>
        {
            using var accepted = await server.AcceptTcpClientAsync();
            var stream = accepted.GetStream();
            var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, CancellationToken.None);
            await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, CancellationToken.None);
        }, TestContext.Current.CancellationToken);
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        await firstConnection;

        // Reconnect dials are refused with 503, then 403, both worth retrying, and from then on with 401,
        // which is not. Each dial is counted before it is answered, so the count is final once the loop ends.
        string[] refusals = ["503 Service Unavailable", "403 Forbidden", "401 Unauthorized"];
        var dials = 0;
        var reconnects = Task.Run(async () =>
        {
            while (!serverStop.IsCancellationRequested)
            {
                using var accepted = await server.AcceptTcpClientAsync(serverStop.Token);
                var dial = Interlocked.Increment(ref dials);
                await RefuseUpgradeAsync(accepted.GetStream(), refusals[Math.Min(dial, refusals.Length) - 1], serverStop.Token);
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            // The loop ends on its own, at the 401 or at the backstop; nothing here cancels it first.
            await sut.EventLoop!.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                Volatile.Read(ref dials).Should().Be(3, "the 503 and the 403 are dialled again and the 401 is not");
                logger.Entries.Should().NotContain(
                    e => e.EventId.Name == "ReconnectGaveUp", "the loop stops at the 401, not at MaxReconnectAttempts");
                sut.State.Should().Be(AriConnectionState.Faulted, "credentials refused with 401 are not retried");
                logger.Entries
                    .Where(e => e.EventId.Name == "Reconnecting")
                    .Select(e => e.Properties.Single(p => p.Key == "Attempt").Value)
                    .Should().Equal([1, 2, 3], "the 503 and the 403 are retried and the 401 is not");
            }

            var rejection = logger.Entries.Should().ContainSingle(e => e.EventId.Name == "ReconnectRejected").Subject;
            rejection.Level.Should().Be(LogLevel.Error);
            rejection.Properties.Should().ContainSingle(p => p.Key == "StatusCode").Which.Value.Should().Be(401);
            rejection.Exception.Should().BeOfType<WebSocketException>();
        }
        finally
        {
            await sut.DisposeAsync();
            await serverStop.CancelAsync();
            await reconnects.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Fact]
    public async Task ReconnectLoop_ShouldEndFaultedAndReportOnce_WhenAReconnectAttemptThrowsOutOfMemory()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;

        // The reconnect dial's bound is the first thing an attempt asks the clock for, so a clock armed once the
        // loop announces its first attempt fails that attempt, and no other.
        var clock = new ArmableClock();
        var logger = new ArmingLogger(clock, "Reconnecting");
        var sut = new AriClient(Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app",
            ReconnectInitialDelay = TimeSpan.FromMilliseconds(20),
            ReconnectMaxDelay = TimeSpan.FromMilliseconds(20),
            // Backstop: a loop that took the out-of-memory for a failed attempt ends here, through ReconnectGaveUp.
            MaxReconnectAttempts = 2
        }), logger)
        {
            TimeProvider = clock,
        };

        // Accept the events socket, complete the upgrade, then drop it: the client starts reconnecting.
        var firstConnection = Task.Run(async () =>
        {
            using var accepted = await server.AcceptTcpClientAsync();
            var stream = accepted.GetStream();
            var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, CancellationToken.None);
            await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, CancellationToken.None);
        }, TestContext.Current.CancellationToken);
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        await firstConnection;

        try
        {
            // Nothing awaits the events loop for its outcome, so it ends without throwing and the state carries it.
            await sut.EventLoop!.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                sut.State.Should().Be(AriConnectionState.Faulted, "no loop is left to reconnect, and the state says so");
                // The drop of the first connection is a socket error of its own; the out-of-memory is not reported as one.
                logger.Entries.Should().ContainSingle(e => e.Exception is OutOfMemoryException)
                    .Which.EventId.Name.Should().Be("EventLoopOutOfMemory", "it is reported once, as what it is");
                logger.Entries.Count(e => e.EventId.Name == "Reconnecting").Should().Be(1, "it is not retried");
                logger.Entries.Should().NotContain(e => e.EventId.Name == "ReconnectGaveUp");
            }
        }
        finally
        {
            clock.Disarm(); // the disposal's own bounds run on the same clock
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task EventLoop_ShouldEndFaultedAndReportOnce_WhenOutOfMemoryIsRaisedWhileReceiving()
    {
        // The first event's log line is the seam: the logger throws out-of-memory on it, inside the receive loop of the
        // first connection, not a reconnect.
        var logger = new ThrowOnceLogger("EventReceived");
        await using var peer = new ClosePeer(answerClose: true);
        var sut = new AriClient(CloseOptions(peer.Port), logger);
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        var loop = sut.EventLoop!;

        await loop.WaitAsync(WaitLimit, TestContext.Current.CancellationToken).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);

        using (new AssertionScope())
        {
            loop.Status.Should().Be(TaskStatus.RanToCompletion, "nothing awaits the events loop for its outcome");
            sut.State.Should().Be(AriConnectionState.Faulted, "a client whose events loop is gone does not say Connected");
            logger.Entries.Should().ContainSingle(e => e.Exception is OutOfMemoryException)
                .Which.EventId.Name.Should().Be("EventLoopOutOfMemory", "it is reported once, as what it is");
        }

        var dispose = async () => await sut.DisposeAsync();
        await dispose.Should().NotThrowAsync("the loop's ending was already reported, and the clean-up runs to its end");
        sut.State.Should().Be(AriConnectionState.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldFaultAndStopReconnecting_WhenTheRefusedDialIsNotTheCurrentSocket()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var serverStop = new CancellationTokenSource();
        using var concurrentCaller = new CancellationTokenSource();

        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var logger = new RecordingLogger();
        var sut = new AriClient(Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app",
            ReconnectInitialDelay = TimeSpan.FromMilliseconds(20),
            ReconnectMaxDelay = TimeSpan.FromMilliseconds(20),
            // Backstop: a loop that kept dialling past the 401 ends here, through ReconnectGaveUp,
            // instead of hanging out the wait limit. The fixed loop never reaches attempt 2.
            MaxReconnectAttempts = 3
        }), logger);

        var dropFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectDialed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // One listener, three dials in a fixed order, and the server orders the whole race itself:
        // every step below is released by a previous step completing, never by a clock.
        var serverSide = Task.Run(async () =>
        {
            // Dial 1 — the initial ConnectAsync. Upgraded, then held until the test says to drop it,
            // which is what takes the client into its reconnect loop.
            using (var first = await server.AcceptTcpClientAsync(serverStop.Token))
            {
                var firstStream = first.GetStream();
                var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(firstStream, serverStop.Token);
                await WebSocketAudioServer.SendUpgradeResponseAsync(firstStream, wsKey!, serverStop.Token);
                await dropFirst.Task.WaitAsync(serverStop.Token);
            }

            // Dial 2 — the reconnect loop's first dial. Its request is read and then left unanswered,
            // so the loop stays inside ClientWebSocket.ConnectAsync and cannot reach the listener again.
            using var held = await server.AcceptTcpClientAsync(serverStop.Token);
            var heldStream = held.GetStream();
            await WebSocketAudioServer.ReadUpgradeRequestAsync(heldStream, serverStop.Token);
            reconnectDialed.SetResult();

            // Dial 3 — the concurrent ConnectAsync, never answered. Accepting it is the happens-before
            // edge the 401 waits on: ConnectAsync assigns _webSocket before its only await, so a dial
            // that reached this listener proves the field no longer holds the socket dial 2 opened.
            using var current = await server.AcceptTcpClientAsync(serverStop.Token);
            await WebSocketAudioServer.ReadUpgradeRequestAsync(current.GetStream(), serverStop.Token);

            // Only now refuse the held dial, so the filter runs against a field that is not its socket.
            await heldStream.WriteAsync(RefusalBytes("401 Unauthorized"), serverStop.Token);

            // Anything arriving after this is a loop that did not stop; refuse it at once so the
            // backstop ends the run instead of leaving it to time out.
            while (!serverStop.IsCancellationRequested)
            {
                using var extra = await server.AcceptTcpClientAsync(serverStop.Token);
                await RefuseUpgradeAsync(extra.GetStream(), "503 Service Unavailable", serverStop.Token);
            }
        }, TestContext.Current.CancellationToken);

        Task? concurrentConnect = null;
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);

            // Captured before the second ConnectAsync: that call replaces _cts, and on any path where
            // its dial completed it would replace _eventLoop too. This is the reconnect loop's task.
            var reconnectLoop = sut.EventLoop!;
            dropFirst.SetResult();
            await reconnectDialed.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            // Replaces _webSocket synchronously, before its only await: the field the filter would
            // read is this socket from here on, while the iteration in flight still owns dial 2's.
            concurrentConnect = sut.ConnectAsync(concurrentCaller.Token).AsTask();

            // The loop ends on its own, at the 401 or at the backstop; nothing here cancels it first.
            await reconnectLoop.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                sut.State.Should().Be(
                    AriConnectionState.Faulted,
                    "the 401 belongs to the socket this iteration dialled, whatever the field now holds");
                logger.Entries
                    .Where(e => e.EventId.Name == "Reconnecting")
                    .Select(e => e.Properties.Single(p => p.Key == "Attempt").Value)
                    .Should().Equal([1], "the loop stops at the 401 and dials no second time");
                logger.Entries.Should().NotContain(
                    e => e.EventId.Name == "ReconnectGaveUp", "the loop stops at the 401, not at MaxReconnectAttempts");
            }

            var rejection = logger.Entries.Should().ContainSingle(e => e.EventId.Name == "ReconnectRejected").Subject;
            rejection.Level.Should().Be(LogLevel.Error);
            rejection.Properties.Should().ContainSingle(p => p.Key == "StatusCode").Which.Value.Should().Be(401);
            rejection.Exception.Should().BeOfType<WebSocketException>();
        }
        finally
        {
            // The concurrent attempt is withdrawn first and its outcome is never asserted: its socket
            // belongs to a client this test deliberately drives from two callers at once. Its state
            // write lands after every assertion above, which is why they are read inside the try.
            await concurrentCaller.CancelAsync();
            if (concurrentConnect is not null)
            {
                await concurrentConnect.ConfigureAwait(
                    ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            }

            await sut.DisposeAsync();
            await serverStop.CancelAsync();
            await serverSide.ConfigureAwait(
                ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Theory]
    [InlineData("401 Unauthorized")]
    [InlineData("503 Service Unavailable")]
    public async Task ConnectAsync_ShouldLeaveStateFaulted_WhenTheUpgradeIsRefused(string status)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();

        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        await using var sut = new AriClient(Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app"
        }), NullLogger<AriClient>.Instance);

        // The single dial the client makes is answered with a refusal instead of 101.
        var refusal = Task.Run(async () =>
        {
            using var accepted = await server.AcceptTcpClientAsync();
            await RefuseUpgradeAsync(accepted.GetStream(), status, CancellationToken.None);
        }, TestContext.Current.CancellationToken);

        var connect = async () => await sut.ConnectAsync();
        await connect.Should().ThrowAsync<WebSocketException>("a refused upgrade never becomes a connection");
        await refusal;

        var health = await new AriHealthCheck(sut).CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            sut.State.Should().Be(
                AriConnectionState.Faulted,
                "an attempt that ended without a connection is over, and nothing dials again");
            sut.IsConnected.Should().BeFalse();
            health.Status.Should().Be(HealthStatus.Unhealthy);
            health.Description.Should().Contain("Faulted", "the health message names the terminal state");
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldLeaveStateFaulted_WhenTheDialIsRefused()
    {
        // Bind on port 0 to take a port nothing else holds, then give it up: a dial there is
        // refused by the loopback stack at once, with no listener and no timing window.
        int port;
        using (var vacated = new TcpListener(IPAddress.Loopback, 0))
        {
            vacated.Start();
            port = ((IPEndPoint)vacated.LocalEndpoint).Port;
        }

        await using var sut = new AriClient(Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app"
        }), NullLogger<AriClient>.Instance);

        var connect = async () => await sut.ConnectAsync();
        await connect.Should().ThrowAsync<WebSocketException>("a refused dial never becomes a connection");

        using (new AssertionScope())
        {
            sut.State.Should().Be(
                AriConnectionState.Faulted, "a connection the stack refused is an ending, not an attempt in progress");
            sut.IsConnected.Should().BeFalse();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldLeaveStateDisconnected_WhenTheCallerCancelsTheAttempt()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();

        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var logger = new RecordingLogger();
        await using var sut = new AriClient(Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app"
        }), logger);

        // The dial is accepted and then left unanswered, so the only thing that can end the attempt
        // is the token the caller handed in. The accept is the signal the test waits on, not a clock.
        var accepted = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var silence = Task.Run(async () =>
        {
            using var held = await server.AcceptTcpClientAsync();
            accepted.SetResult();
            await release.Task;
        }, TestContext.Current.CancellationToken);

        try
        {
            using var caller = new CancellationTokenSource();
            var connect = sut.ConnectAsync(caller.Token).AsTask();
            await accepted.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await caller.CancelAsync();

            var withdrawn = async () => await connect;
            await withdrawn.Should().ThrowAsync<OperationCanceledException>("the caller withdrew the attempt");

            using (new AssertionScope())
            {
                sut.State.Should().Be(
                    AriConnectionState.Disconnected, "an ending the caller asked for is not a fault");
                sut.IsConnected.Should().BeFalse();
                logger.Entries.Should().NotContain(
                    e => e.Level == LogLevel.Error, "a withdrawal the caller asked for is not an error");
            }
        }
        finally
        {
            release.TrySetResult();
            await silence.WaitAsync(WaitLimit, TestContext.Current.CancellationToken).ConfigureAwait(
                ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldLeaveStateConnected_WhenTheUpgradeSucceeds()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();

        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var sut = new AriClient(Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app"
        }), NullLogger<AriClient>.Instance);

        // The upgrade is answered and the socket is then held open, so the events loop stays in its
        // receive for the whole of the assertions instead of racing them into the reconnect backoff.
        var release = new TaskCompletionSource();
        var upgrade = Task.Run(async () =>
        {
            using var accepted = await server.AcceptTcpClientAsync();
            var stream = accepted.GetStream();
            var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, CancellationToken.None);
            await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, CancellationToken.None);
            await release.Task;
        }, TestContext.Current.CancellationToken);

        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                sut.State.Should().Be(AriConnectionState.Connected, "the dial succeeded");
                sut.IsConnected.Should().BeTrue();
                sut.EventLoop.Should().NotBeNull("a successful connect starts the events loop");
                sut.EventLoop!.IsCompleted.Should().BeFalse("the events loop runs while the socket is open");
            }
        }
        finally
        {
            release.TrySetResult();
            await upgrade.WaitAsync(WaitLimit, TestContext.Current.CancellationToken).ConfigureAwait(
                ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotDialAgain_WhenTheFirstAttemptFailed()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();

        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        // AutoReconnect stays at its default true and the backoff is short, so a client that did
        // start a reconnect loop after a failed first dial would be back well inside the window below.
        await using var sut = new AriClient(Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app",
            ReconnectInitialDelay = TimeSpan.FromMilliseconds(20),
            ReconnectMaxDelay = TimeSpan.FromMilliseconds(20)
        }), NullLogger<AriClient>.Instance);

        // 503 is a refusal the reconnect loop retries, and the listener stays up: a second dial
        // would be accepted here, which is what makes its absence evidence rather than a dead port.
        var refusal = Task.Run(async () =>
        {
            using var accepted = await server.AcceptTcpClientAsync();
            await RefuseUpgradeAsync(accepted.GetStream(), "503 Service Unavailable", CancellationToken.None);
        }, TestContext.Current.CancellationToken);

        var connect = async () => await sut.ConnectAsync();
        await connect.Should().ThrowAsync<WebSocketException>("a refused upgrade never becomes a connection");
        await refusal;

        using var window = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var redial = async () =>
        {
            using var late = await server.AcceptTcpClientAsync(window.Token);
        };
        await redial.Should().ThrowAsync<OperationCanceledException>("a failed first connect starts no reconnect loop");
        sut.EventLoop.Should().BeNull("the events loop is started only after a dial that succeeded");
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnect_WhenRetriedAfterAFailedAttempt()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();

        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var sut = new AriClient(Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app"
        }), NullLogger<AriClient>.Instance);

        // One listener, two dials: the first refused, the second answered 101 and then held open.
        var release = new TaskCompletionSource();
        var dials = Task.Run(async () =>
        {
            using (var refused = await server.AcceptTcpClientAsync())
            {
                await RefuseUpgradeAsync(refused.GetStream(), "503 Service Unavailable", CancellationToken.None);
            }

            using var answered = await server.AcceptTcpClientAsync();
            var stream = answered.GetStream();
            var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, CancellationToken.None);
            await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, CancellationToken.None);
            await release.Task;
        }, TestContext.Current.CancellationToken);

        try
        {
            var first = async () => await sut.ConnectAsync();
            await first.Should().ThrowAsync<WebSocketException>("the first dial is refused");

            await sut.ConnectAsync(TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                sut.State.Should().Be(
                    AriConnectionState.Connected,
                    "the state a failed attempt leaves is a statement about that attempt, not a gate on the next one");
                sut.IsConnected.Should().BeTrue();
            }
        }
        finally
        {
            release.TrySetResult();
            await dials.WaitAsync(WaitLimit, TestContext.Current.CancellationToken).ConfigureAwait(
                ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReconnectLoop_ShouldDialAgain_WhenAReconnectUpgradeIsNeverAnswered()
    {
        // Connected, the events socket drops, the first reconnect dial is held unanswered and the
        // second is answered. Before the bound the loop sat on the first dial for good: one attempt,
        // Reconnecting, never Connected again even after the far end recovered.
        var clock = new FakeTimeProvider();
        await using var peer = new ReconnectPeer(answer: dial => dial >= 2);
        var sut = new AriClient(ReconnectOptions(peer.Port), NullLogger<AriClient>.Instance)
        {
            TimeProvider = clock,
        };

        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await peer.NextDialAsync();

            // The dial's bound is on the clock before its request goes out, so moving the clock now
            // runs it out: the far end has had its five seconds.
            clock.Advance(ReconnectDialBound);

            var reconnected = await WaitForAsync(
                () => peer.ReconnectDials == 2 && sut.State == AriConnectionState.Connected, WaitLimit);

            using (new AssertionScope())
            {
                reconnected.Should().BeTrue("a dial the far end never answers must end, so the loop dials again");
                peer.ReconnectDials.Should().Be(2);
                sut.State.Should().Be(AriConnectionState.Connected);
            }
        }
        finally
        {
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReconnectLoop_ShouldGiveUpAfterMaxAttempts_WhenEveryReconnectUpgradeIsNeverAnswered()
    {
        // Every reconnect dial is held unanswered. A dial that runs out is a failed attempt like a
        // refused one, so the loop reaches MaxReconnectAttempts and gives up. Before the bound it never
        // left its first dial.
        var clock = new FakeTimeProvider();
        var logger = new RecordingLogger();
        await using var peer = new ReconnectPeer(answer: _ => false);
        var sut = new AriClient(ReconnectOptions(peer.Port, maxReconnectAttempts: 2), logger)
        {
            TimeProvider = clock,
        };

        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var callerDial = DrainTheCallerDialBound(clock);

            // Each dial's bound is on the clock before its request goes out: read what it was armed
            // with, then run it out.
            List<TimeSpan?> bounds = [];
            for (var dial = 1; dial <= 2; dial++)
            {
                await peer.NextDialAsync();
                bounds.Add(clock.TimersCreated.TryRead(out var bound) ? bound.DueTime : null);
                clock.Advance(ReconnectDialBound);
            }

            // The loop ends on its own, at MaxReconnectAttempts; nothing here cancels it.
            await sut.EventLoop!.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                callerDial.Should().Be(CallerDialBound, "the caller's own dial armed its bound first, and only that one");
                clock.TimersCreated.TryRead(out _).Should().BeFalse("no timer was created beyond the dials' bounds");
                sut.State.Should().Be(AriConnectionState.Faulted, "the loop gave up after its last attempt");
                peer.ReconnectDials.Should().Be(2, "two expired dials use up both attempts, and no third is made");
                bounds.Should().Equal(
                    [ReconnectDialBound, ReconnectDialBound], "each reconnect dial is bounded at five seconds");
                logger.Entries
                    .Where(e => e.EventId.Name == "Reconnecting")
                    .Select(e => e.Properties.Single(p => p.Key == "Attempt").Value)
                    .Should().Equal([1, 2], "an expired dial counts as an attempt, like a refused one");
                logger.Entries
                    .Where(e => e.EventId.Name == "WebSocketError"
                        && e.Exception is WebSocketException { InnerException: TimeoutException })
                    .Should().HaveCount(2, "each expired dial is logged as a failed connection");
                logger.Entries.Should().ContainSingle(e => e.EventId.Name == "ReconnectGaveUp")
                    .Which.Properties.Should().ContainSingle(p => p.Key == "MaxAttempts")
                    .Which.Value.Should().Be(2);
            }
        }
        finally
        {
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReconnectLoop_ShouldEndFaultedWithOneBackoffError_WhenTheBackoffCannotBeComputed()
    {
        // The options were valid when the client was built and were changed afterwards, through the object the
        // client holds, to a maximum delay below the initial one. The loop must not die where nobody sees it: one
        // ReconnectBackoffFailed entry with the failure, no dial, and Faulted. The entry is matched by its event
        // name, never by counting Error entries: the drop writes its own WebSocketError.
        var logger = new RecordingLogger();
        await using var peer = new ReconnectPeer(answer: _ => false);
        var options = ReconnectOptions(peer.Port);
        var sut = new AriClient(options, logger);
        options.Value.ReconnectInitialDelay = TimeSpan.FromSeconds(1);
        options.Value.ReconnectMaxDelay = TimeSpan.FromMilliseconds(500);

        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var loop = sut.EventLoop!;
            // Bounded; neither a timeout nor the loop's own exception is thrown here: both are asserted below.
            await loop.WaitAsync(WaitLimit, TestContext.Current.CancellationToken).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            var ended = loop.IsCompleted;

            var backoffFailed = logger.Entries.Where(e => e.EventId.Name == "ReconnectBackoffFailed").ToList();
            using (new AssertionScope())
            {
                ended.Should().BeTrue("the loop ends instead of reconnecting");
                loop.IsFaulted.Should().BeFalse("the loop ends in its terminal state, not with an exception nobody observes");
                sut.State.Should().Be(AriConnectionState.Faulted, "a loop whose backoff cannot be computed ends Faulted, not Reconnecting");
                backoffFailed.Should().ContainSingle("the failure is logged exactly once, not once per iteration");
                if (backoffFailed.Count == 1)
                {
                    backoffFailed[0].Level.Should().Be(LogLevel.Error);
                    backoffFailed[0].Exception.Should().BeOfType<ArgumentOutOfRangeException>("the entry carries what the backoff threw");
                }

                peer.ReconnectDials.Should().Be(0, "the failure is not a failed dial: no reconnect dial is made");
            }
        }
        finally
        {
            await sut.DisposeAsync();
        }
    }

    /// <summary>
    /// A pin of the count the ruling keeps: <c>MaxReconnectAttempts = N</c> makes N reconnect dials, each refused with 503,
    /// then gives up Faulted with one <c>ReconnectGaveUp</c>. Upgrade requests are counted, not TCP accepts: a peer that
    /// closes without answering draws several connections per attempt.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task ReconnectLoop_ShouldMakeExactlyNDials_WhenEveryReconnectIsRefused(int maxReconnectAttempts)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var serverStop = new CancellationTokenSource();

        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var logger = new RecordingLogger();
        var sut = new AriClient(ReconnectOptions(port, maxReconnectAttempts), logger);

        // Accept the events socket, complete the upgrade, then drop it: the client starts reconnecting.
        var firstConnection = Task.Run(async () =>
        {
            using var accepted = await server.AcceptTcpClientAsync();
            var stream = accepted.GetStream();
            var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, CancellationToken.None);
            await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, CancellationToken.None);
        }, TestContext.Current.CancellationToken);
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        await firstConnection;

        // Every reconnect dial's upgrade request is read, counted, then refused with 503, a refusal worth retrying.
        var upgradeRequests = 0;
        var reconnects = Task.Run(async () =>
        {
            while (!serverStop.IsCancellationRequested)
            {
                using var accepted = await server.AcceptTcpClientAsync(serverStop.Token);
                var stream = accepted.GetStream();
                await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, serverStop.Token);
                Interlocked.Increment(ref upgradeRequests);
                await stream.WriteAsync(RefusalBytes("503 Service Unavailable"), serverStop.Token);
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            // The loop ends on its own, at MaxReconnectAttempts; nothing here cancels it.
            await sut.EventLoop!.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                Volatile.Read(ref upgradeRequests).Should().Be(maxReconnectAttempts,
                    $"MaxReconnectAttempts = {maxReconnectAttempts} makes exactly that many reconnect dials");
                sut.State.Should().Be(AriConnectionState.Faulted, "the loop gave up after its last attempt");
                logger.Entries.Should().ContainSingle(e => e.EventId.Name == "ReconnectGaveUp");
            }
        }
        finally
        {
            await sut.DisposeAsync();
            await serverStop.CancelAsync();
            await reconnects.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// The count's second failure mode: every reconnect's TCP connection is accepted and closed before any answer, as a
    /// restarting Asterisk behind a listener does. The HTTP stack may retry such a connection inside one dial, so TCP
    /// accepts are not attempts; the loop's own <c>Reconnecting</c> entries are. <c>MaxReconnectAttempts = N</c> makes N
    /// attempts, numbered 1 to N, then gives up Faulted with one <c>ReconnectGaveUp</c>.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ReconnectLoop_ShouldMakeExactlyNAttempts_WhenEveryReconnectIsAcceptedAndClosed(int maxReconnectAttempts)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var serverStop = new CancellationTokenSource();

        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var logger = new RecordingLogger();
        var sut = new AriClient(ReconnectOptions(port, maxReconnectAttempts), logger);

        var firstConnection = Task.Run(async () =>
        {
            using var accepted = await server.AcceptTcpClientAsync();
            var stream = accepted.GetStream();
            var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, CancellationToken.None);
            await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, CancellationToken.None);
        }, TestContext.Current.CancellationToken);
        await sut.ConnectAsync(TestContext.Current.CancellationToken);
        await firstConnection;

        // Every later connection is accepted and closed at once, before anything is read or answered.
        var accepts = 0;
        var closer = Task.Run(async () =>
        {
            while (!serverStop.IsCancellationRequested)
            {
                using var accepted = await server.AcceptTcpClientAsync(serverStop.Token);
                Interlocked.Increment(ref accepts);
                accepted.Client.LingerState = new LingerOption(true, 0);
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            // The loop ends on its own, at MaxReconnectAttempts; nothing here cancels it.
            await sut.EventLoop!.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                logger.Entries
                    .Where(e => e.EventId.Name == "Reconnecting")
                    .Select(e => e.Properties.Single(p => p.Key == "Attempt").Value)
                    .Should().Equal(Enumerable.Range(1, maxReconnectAttempts).Cast<object>(),
                        $"MaxReconnectAttempts = {maxReconnectAttempts} makes exactly that many attempts when each is accepted and closed");
                Volatile.Read(ref accepts).Should().BeGreaterThanOrEqualTo(maxReconnectAttempts, "each attempt reached the listener");
                sut.State.Should().Be(AriConnectionState.Faulted, "the loop gave up after its last attempt");
                logger.Entries.Should().ContainSingle(e => e.EventId.Name == "ReconnectGaveUp");
            }
        }
        finally
        {
            await sut.DisposeAsync();
            await serverStop.CancelAsync();
            await closer.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldStopReconnecting_WhenAReconnectUpgradeIsHeld()
    {
        // The reconnect loop is inside a dial the far end never answers. Disposal cancels that dial
        // itself and does not wait for the dial's bound, so the clock is never moved.
        var clock = new FakeTimeProvider();
        var logger = new RecordingLogger();
        await using var peer = new ReconnectPeer(answer: _ => false);
        var sut = new AriClient(ReconnectOptions(peer.Port), logger)
        {
            TimeProvider = clock,
        };

        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await peer.NextDialAsync();
        }
        finally
        {
            await sut.DisposeAsync().AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
        }

        using (new AssertionScope())
        {
            sut.EventLoop!.IsCompleted.Should().BeTrue("disposal returns once the reconnect loop has ended");
            sut.State.Should().Be(AriConnectionState.Disconnected, "disposal ended the reconnect dial");
            peer.ReconnectDials.Should().Be(1, "a disposed client dials no more");
            logger.Entries
                .Where(e => e.Exception is WebSocketException { InnerException: TimeoutException })
                .Should().BeEmpty("a dial the caller's own disposal ended is not one the far end left unanswered");
        }
    }

    [Fact]
    public async Task DisconnectAsync_ShouldReturnWithinTheCloseBound_WhenAsteriskNeverAnswersTheClose()
    {
        // Disconnected right after connecting, while the events loop is still handling Asterisk's first
        // event, the client finds the events socket open, sends its close frame and waits for Asterisk to
        // answer it. This Asterisk never does. Before the bound that wait had no end: DisconnectAsync
        // never returned and the state stayed Disconnecting.
        var clock = new FakeTimeProvider();
        using var logger = new EventLoopHoldingLogger();
        await using var peer = new ClosePeer(answerClose: false);
        var sut = new AriClient(CloseOptions(peer.Port), logger)
        {
            TimeProvider = clock,
        };

        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            var callerDial = DrainTheCallerDialBound(clock);
            await logger.HeldAsync();
            var disconnect = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            logger.Release();

            // The bound is on the clock before the close frame goes out: once Asterisk holds the frame,
            // read what the bound was armed with, then run it out.
            await peer.CloseSeen.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var armed = clock.TimersCreated.TryRead(out var bound) ? bound.DueTime : (TimeSpan?)null;
            clock.Advance(CloseBound);
            await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                callerDial.Should().Be(CallerDialBound, "the caller's own dial armed its bound first, and only that one");
                armed.Should().Be(CloseBound, "the wait for Asterisk's answer is bounded at five seconds, on the client's clock");
                sut.State.Should().Be(
                    AriConnectionState.Disconnected, "a close the far end never answers ends at the bound, as a disconnect");
            }
        }
        finally
        {
            logger.Free();
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldReturnWithinTheCloseBound_WhenAsteriskNeverAnswersTheClose()
    {
        // Disposal disconnects first, so it waited on the same unanswered close, for good.
        var clock = new FakeTimeProvider();
        using var logger = new EventLoopHoldingLogger();
        await using var peer = new ClosePeer(answerClose: false);
        var sut = new AriClient(CloseOptions(peer.Port), logger)
        {
            TimeProvider = clock,
        };

        Task dispose;
        TimeSpan? callerDial;
        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            callerDial = DrainTheCallerDialBound(clock);
            await logger.HeldAsync();
            dispose = sut.DisposeAsync().AsTask();
        }
        finally
        {
            logger.Free();
        }

        await peer.CloseSeen.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
        var armed = clock.TimersCreated.TryRead(out var bound) ? bound.DueTime : (TimeSpan?)null;
        clock.Advance(CloseBound);
        await dispose.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            callerDial.Should().Be(CallerDialBound, "the caller's own dial armed its bound first, and only that one");
            armed.Should().Be(CloseBound, "disposal disconnects first, and that close is bounded too");
            sut.State.Should().Be(AriConnectionState.Disconnected, "disposal returned through an ordinary disconnect");
        }
    }

    [Fact]
    public async Task DisconnectAsync_ShouldNotWaitForTheCloseBound_WhenAsteriskAnswersTheClose()
    {
        // An Asterisk that answers the close ends the wait by itself: the clock is never moved.
        var clock = new FakeTimeProvider();
        using var logger = new EventLoopHoldingLogger();
        await using var peer = new ClosePeer(answerClose: true);
        var sut = new AriClient(CloseOptions(peer.Port), logger)
        {
            TimeProvider = clock,
        };

        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await logger.HeldAsync();
            var disconnect = sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask();
            logger.Release();

            await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            using (new AssertionScope())
            {
                peer.CloseSeen.IsCompleted.Should().BeTrue("the client sent its close frame, and the far end answered it");
                sut.State.Should().Be(AriConnectionState.Disconnected, "the far end answered the close");
            }
        }
        finally
        {
            logger.Free();
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisconnectAsync_ShouldStopWaitingForTheClose_WhenTheCallerCancelsItsToken()
    {
        // The bound joins the caller's token, it does not replace it: a caller that cancels while
        // Asterisk has not answered still ends the wait at once, with the clock never moved.
        var clock = new FakeTimeProvider();
        using var logger = new EventLoopHoldingLogger();
        using var caller = new CancellationTokenSource();
        await using var peer = new ClosePeer(answerClose: false);
        var sut = new AriClient(CloseOptions(peer.Port), logger)
        {
            TimeProvider = clock,
        };

        try
        {
            await sut.ConnectAsync(TestContext.Current.CancellationToken);
            await logger.HeldAsync();
            var disconnect = sut.DisconnectAsync(caller.Token).AsTask();
            logger.Release();

            await peer.CloseSeen.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await caller.CancelAsync();
            await disconnect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            sut.State.Should().Be(
                AriConnectionState.Disconnected, "a caller that stops waiting for the close still gets an ordinary disconnect");
        }
        finally
        {
            logger.Free();
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task State_ShouldBeInitial_WhenNewClientCreated()
    {
        await using var sut = CreateClient();

        sut.State.Should().Be(AriConnectionState.Initial);
    }

    [Fact]
    public async Task IsConnected_ShouldBeFalse_WhenNotConnected()
    {
        await using var sut = CreateClient();

        sut.IsConnected.Should().BeFalse();
    }

    // ── The caller's dial is bounded like the reconnect dial ─────────────────────────────────────────

    [Fact]
    public async Task ConnectAsync_ShouldFaultWithinItsBound_WhenTheUpgradeIsNeverAnswered()
    {
        // The far end takes the caller's dial, reads its upgrade request and never answers it; the caller's
        // token is never cancelled. Before the bound the attempt stayed Connecting for as long as that token
        // allowed: for good, here.
        var clock = new FakeTimeProvider();
        await using var peer = new DialPeer(answer: _ => false);
        using var caller = new CancellationTokenSource();
        var sut = new AriClient(CloseOptions(peer.Port), NullLogger<AriClient>.Instance) { TimeProvider = clock };
        var connect = sut.ConnectAsync(caller.Token).AsTask();

        try
        {
            await peer.NextDialAsync();
            var armed = clock.TimersCreated.TryRead(out var bound) ? bound.DueTime : (TimeSpan?)null;
            clock.Advance(CallerDialBound);

            var fault = await Record.ExceptionAsync(() => connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            using (new AssertionScope())
            {
                armed.Should().Be(CallerDialBound, "the caller's dial is bounded at five seconds, on the client's clock");
                fault.Should().BeOfType<WebSocketException>(
                    "a dial that ran out is reported like every other failed connect, never as a cancellation nobody asked for")
                    .Which.InnerException.Should().BeOfType<TimeoutException>();
                sut.State.Should().Be(AriConnectionState.Faulted, "the caller did not withdraw, so the attempt faulted");
                sut.EventLoop.Should().BeNull("an attempt that did not connect starts no events loop");
            }
        }
        finally
        {
            await ObserveConnectAsync(connect, caller);
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldStillBeConnecting_WhenTheBoundHasNotElapsed()
    {
        // Control: one tick short of the bound the attempt is still in progress.
        var clock = new FakeTimeProvider();
        await using var peer = new DialPeer(answer: _ => false);
        using var caller = new CancellationTokenSource();
        var sut = new AriClient(CloseOptions(peer.Port), NullLogger<AriClient>.Instance) { TimeProvider = clock };
        var connect = sut.ConnectAsync(caller.Token).AsTask();

        try
        {
            await peer.NextDialAsync();
            clock.Advance(CallerDialBound - TimeSpan.FromTicks(1));

            using (new AssertionScope())
            {
                connect.IsCompleted.Should().BeFalse("the far end still has a tick left to answer");
                sut.State.Should().Be(AriConnectionState.Connecting);
            }
        }
        finally
        {
            await ObserveConnectAsync(connect, caller);
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldLeaveStateDisconnected_WhenTheCallerCancelsBeforeTheBound()
    {
        // Control: the caller's own cancellation of a held dial is a withdrawal, as before the bound.
        var clock = new FakeTimeProvider();
        var logger = new RecordingLogger();
        await using var peer = new DialPeer(answer: _ => false);
        using var caller = new CancellationTokenSource();
        var sut = new AriClient(CloseOptions(peer.Port), logger) { TimeProvider = clock };
        var connect = sut.ConnectAsync(caller.Token).AsTask();

        try
        {
            await peer.NextDialAsync();
            await caller.CancelAsync();

            var fault = await Record.ExceptionAsync(() => connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            using (new AssertionScope())
            {
                fault.Should().BeAssignableTo<OperationCanceledException>("the caller withdrew the attempt");
                sut.State.Should().Be(AriConnectionState.Disconnected, "an ending the caller asked for is not a fault");
                logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error, "a withdrawal is not an error");
            }
        }
        finally
        {
            await ObserveConnectAsync(connect, caller);
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnect_WhenRetriedAfterTheBoundElapsed()
    {
        // The first dial is held and runs out; the caller dials again and the far end answers.
        var clock = new FakeTimeProvider();
        await using var peer = new DialPeer(answer: dial => dial >= 2);
        using var caller = new CancellationTokenSource();
        var sut = new AriClient(CloseOptions(peer.Port), NullLogger<AriClient>.Instance) { TimeProvider = clock };
        var first = sut.ConnectAsync(caller.Token).AsTask();

        try
        {
            await peer.NextDialAsync();
            clock.Advance(CallerDialBound);
            var firstFault = await Record.ExceptionAsync(() => first.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            var afterFirst = sut.State;

            var secondFault = await Record.ExceptionAsync(() => sut.ConnectAsync(caller.Token).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            using (new AssertionScope())
            {
                firstFault.Should().BeOfType<WebSocketException>("the first dial ran out");
                afterFirst.Should().Be(AriConnectionState.Faulted);
                secondFault.Should().BeNull("the far end answered the second dial");
                sut.State.Should().Be(AriConnectionState.Connected, "a timed-out attempt is no gate on the next one");
            }
        }
        finally
        {
            await ObserveConnectAsync(first, caller);
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldEndDisconnectedAtOnce_WhenTheClientIsDisconnectedDuringAHeldDial()
    {
        // A disconnect during the held dial ends it without waiting for the bound, and the bound's later
        // expiry does not overwrite the Disconnected that the disconnect wrote.
        var clock = new FakeTimeProvider();
        await using var peer = new DialPeer(answer: _ => false);
        using var caller = new CancellationTokenSource();
        var sut = new AriClient(CloseOptions(peer.Port), NullLogger<AriClient>.Instance) { TimeProvider = clock };
        var connect = sut.ConnectAsync(caller.Token).AsTask();

        try
        {
            await peer.NextDialAsync();
            await sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            var fault = await Record.ExceptionAsync(() => connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            var beforeTheBound = sut.State;
            clock.Advance(CallerDialBound + TimeSpan.FromSeconds(1));

            using (new AssertionScope())
            {
                fault.Should().BeAssignableTo<OperationCanceledException>("the client's own disconnect ended the dial");
                beforeTheBound.Should().Be(AriConnectionState.Disconnected);
                sut.State.Should().Be(AriConnectionState.Disconnected, "the bound's expiry no longer has a dial to fault");
            }
        }
        finally
        {
            await ObserveConnectAsync(connect, caller);
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldEndDisconnectedAtOnce_WhenTheClientIsDisposedDuringAHeldDial()
    {
        // Disposal during the held dial ends it without waiting for the bound: the clock is never moved.
        var clock = new FakeTimeProvider();
        await using var peer = new DialPeer(answer: _ => false);
        using var caller = new CancellationTokenSource();
        var sut = new AriClient(CloseOptions(peer.Port), NullLogger<AriClient>.Instance) { TimeProvider = clock };
        var connect = sut.ConnectAsync(caller.Token).AsTask();

        try
        {
            await peer.NextDialAsync();
            var disposal = await Record.ExceptionAsync(() => sut.DisposeAsync().AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            var fault = await Record.ExceptionAsync(() => connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            using (new AssertionScope())
            {
                disposal.Should().BeNull("disposal returns without waiting for the bound");
                fault.Should().BeAssignableTo<OperationCanceledException>("the client's own disposal ended the dial");
                sut.State.Should().Be(AriConnectionState.Disconnected, "an ending the client asked for is not a fault");
                sut.EventLoop.Should().BeNull("no events loop and no reconnect loop runs");
            }
        }
        finally
        {
            await ObserveConnectAsync(connect, caller);
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldEndAsWithdrawn_WhenTheClientIsDisposedBeforeTheDialStarts()
    {
        // The disposal lands once the attempt has its socket and before the socket dials, so the dial finds it released.
        await using var peer = new DialPeer(answer: _ => true);
        var clock = new HookedClock();
        var sut = new AriClient(CloseOptions(peer.Port), NullLogger<AriClient>.Instance) { TimeProvider = clock };
        clock.OnNextTimer = () => sut.DisposeAsync().AsTask().Wait(WaitLimit);

        var fault = await Record.ExceptionAsync(() => sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

        using (new AssertionScope())
        {
            fault.Should().BeAssignableTo<OperationCanceledException>("a disposal withdraws the connect at any point before it is ready");
            sut.State.Should().Be(AriConnectionState.Disconnected, "an ending the client asked for is not a fault");
            sut.EventLoop.Should().BeNull("no events loop runs");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectAsync_ShouldEndAsWithdrawnAndLeaveNothing_WhenTheClientIsEndedAsItsDialEnds(bool dispose)
    {
        // The ending lands, and finishes, once the socket is open and before the connect goes on: too late to end the dial,
        // and too early to find a buffer or an events loop.
        await using var peer = new DialPeer(answer: _ => true);
        var clock = new HookedClock();
        var sut = new AriClient(CloseOptions(peer.Port), NullLogger<AriClient>.Instance) { TimeProvider = clock };
        bool? ended = null;
        clock.OnNextRelease = () => ended = (dispose ? sut.DisposeAsync().AsTask() : sut.DisconnectAsync().AsTask()).Wait(WaitLimit);

        var fault = await Record.ExceptionAsync(() => sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

        using (new AssertionScope())
        {
            ended.Should().BeTrue("premise: the ending returned before the connect went on");
            fault.Should().BeAssignableTo<OperationCanceledException>();
            sut.State.Should().Be(AriConnectionState.Disconnected);
            (sut.EventLoop?.IsCompleted ?? true).Should().BeTrue("no events loop outlives the ending");
            AttemptPumpField.GetValue(sut).Should().BeNull("nor a buffer");
            AttemptSocketField.GetValue(sut).Should().BeNull("nor does its socket");
            AttemptSourceField.GetValue(sut).Should().BeNull();
        }

        await sut.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectAsync_ShouldLeaveANewerConnectsStateAlone_WhenItEndsAfterThatOneStarted(bool newerIsReady)
    {
        // The first connect is withdrawn, and held as its dial ends, until the caller has connected again.
        await using var peer = new DialPeer(answer: dial => dial == 2 && newerIsReady);
        var clock = new HookedClock();
        var sut = new AriClient(CloseOptions(peer.Port), NullLogger<AriClient>.Instance) { TimeProvider = clock };
        var withdrawing = new ThreadHold();
        clock.OnNextRelease = () => withdrawing.Hold(WaitLimit * 3);
        try
        {
            var first = sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
            await peer.NextDialAsync();
            await sut.DisconnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            await withdrawing.Held.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var newer = sut.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
            await peer.NextDialAsync();
            if (newerIsReady)
                await newer.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var before = sut.State;

            withdrawing.Release();
            var fault = await Record.ExceptionAsync(() => first.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            var after = sut.State;
            await sut.DisposeAsync();
            await Record.ExceptionAsync(() => newer.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            using (new AssertionScope())
            {
                fault.Should().BeAssignableTo<OperationCanceledException>();
                before.Should().Be(newerIsReady ? AriConnectionState.Connected : AriConnectionState.Connecting);
                after.Should().Be(before, "the state is the newer connect's by then");
            }
        }
        finally
        {
            withdrawing.Free();
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldReleaseEachAttemptsSocketAndSource_WhenItsBoundElapses()
    {
        // Three attempts against a far end that never answers, each run out on the clock. Each attempt's
        // events socket and its connection source are released once the attempt has ended, so a caller that
        // retries accumulates nothing. (The dial's own source, the one linked to the caller's token, is scoped to
        // the dial and released as it returns.)
        const int attempts = 3;
        var clock = new FakeTimeProvider();
        await using var peer = new DialPeer(answer: _ => false);
        using var caller = new CancellationTokenSource();
        var sut = new AriClient(CloseOptions(peer.Port), NullLogger<AriClient>.Instance) { TimeProvider = clock };
        List<(CancellationTokenSource Source, ClientWebSocket Socket)> held = [];
        Task connect = Task.CompletedTask;

        try
        {
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                connect = sut.ConnectAsync(caller.Token).AsTask();
                await peer.NextDialAsync();
                held.Add((
                    (CancellationTokenSource)AttemptSourceField.GetValue(sut)!,
                    (ClientWebSocket)AttemptSocketField.GetValue(sut)!));
                clock.Advance(CallerDialBound);
                _ = await Record.ExceptionAsync(() => connect.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            }

            var undisposedSources = held.Count(h => !IsDisposed(h.Source));
            var undisposedSockets = 0;
            foreach (var (_, socket) in held)
            {
                if (!await IsDisposedAsync(socket, peer.Port))
                    undisposedSockets++;
            }

            using (new AssertionScope())
            {
                held.Should().HaveCount(attempts);
                undisposedSources.Should().Be(0,
                    "each attempt's source is released when its attempt ended");
                undisposedSockets.Should().Be(0, "each attempt's events socket is released when its attempt ended");
            }
        }
        finally
        {
            await ObserveConnectAsync(connect, caller);
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldReleaseEachAttemptsSocketAndSource_WhenTheDialIsRefused()
    {
        // The same release with no bound involved: three dials refused at once by a port with no listener.
        // Before the release each refused attempt left its source registered on the caller's token (it was linked
        // to it then; the connection's source is linked to nothing now, and the dial's is released as it returns).
        const int attempts = 3;
        int port;
        using (var vacated = new TcpListener(IPAddress.Loopback, 0))
        {
            vacated.Start();
            port = ((IPEndPoint)vacated.LocalEndpoint).Port;
        }

        using var caller = new CancellationTokenSource();
        var sut = new AriClient(CloseOptions(port), NullLogger<AriClient>.Instance);
        // The attempt's fields are read from inside the dial's bound, which every attempt creates on the caller's
        // thread before it dials. Read after ConnectAsync returned instead, they are gone whenever the refused dial
        // had already failed by then and the attempt ended inline: legal on every runtime, and common on .NET 11
        // under load, where a refused loopback connect completes synchronously far more often.
        var capture = new AttemptCapture(sut);
        sut.TimeProvider = capture;

        try
        {
            for (var attempt = 1; attempt <= attempts; attempt++)
                _ = await Record.ExceptionAsync(() => sut.ConnectAsync(caller.Token).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

            var held = capture.Attempts;
            var undisposedSources = held.Count(h => h.Source is not null && !IsDisposed(h.Source));
            var undisposedSockets = 0;
            foreach (var (_, socket) in held)
            {
                if (socket is not null && !await IsDisposedAsync(socket, port))
                    undisposedSockets++;
            }

            using (new AssertionScope())
            {
                held.Should().HaveCount(attempts, "each attempt reaches its dial's bound once");
                held.Should().OnlyContain(h => h.Source != null && h.Socket != null, "each attempt opened a source and a socket");
                held.Select(h => h.Socket).Should().OnlyHaveUniqueItems("each attempt opened a socket of its own");
                undisposedSources.Should().Be(0,
                    "each refused attempt's source is released when its attempt ended");
                undisposedSockets.Should().Be(0, "each refused attempt's events socket is released when its attempt ended");
            }
        }
        finally
        {
            await sut.DisposeAsync();
        }
    }

    [Fact]
    public async Task CreateAndConnectAsync_ShouldDisposeTheClientAndRethrow_WhenItsConnectFails()
    {
        // The factory never hands a client whose connect threw to its caller, so it releases it itself.
        // The dial is refused at once: a port taken and given up has no listener.
        int port;
        using (var vacated = new TcpListener(IPAddress.Loopback, 0))
        {
            vacated.Start();
            port = ((IPEndPoint)vacated.LocalEndpoint).Port;
        }

        var sut = new AriClientFactory(NullLoggerFactory.Instance);
        AriClient? created = null;
        sut.ClientCreated = client => created = client;

        var fault = await Record.ExceptionAsync(() => sut.CreateAndConnectAsync(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app",
        }, TestContext.Current.CancellationToken).AsTask().WaitAsync(WaitLimit, TestContext.Current.CancellationToken));

        // Read at once: whatever releases the client has run before the error reached this caller.
        var subscribe = Record.Exception(() => created?.Subscribe(new NullObserver()).Dispose());

        try
        {
            using (new AssertionScope())
            {
                fault.Should().BeOfType<WebSocketException>("the connect's own error reaches the caller unchanged");
                created.Should().NotBeNull("the factory created a client");
                subscribe.Should().BeOfType<ObjectDisposedException>(
                    "the client whose connect failed was disposed before the error reached the caller");
            }
        }
        finally
        {
            if (created is not null)
                await created.DisposeAsync();
        }
    }

    private static readonly FieldInfo AttemptSourceField =
        typeof(AriClient).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly FieldInfo AttemptPumpField =
        typeof(AriClient).GetField("_pump", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly FieldInfo AttemptSocketField =
        typeof(AriClient).GetField("_webSocket", BindingFlags.NonPublic | BindingFlags.Instance)!;

    /// <summary>A disposed source refuses its token.</summary>
    private static bool IsDisposed(CancellationTokenSource source)
    {
        try
        {
            _ = source.Token;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>
    /// A disposed <see cref="ClientWebSocket"/> refuses a connect with <see cref="ObjectDisposedException"/>; one
    /// that is only spent refuses it with <see cref="InvalidOperationException"/>. Nothing is dialled either way.
    /// </summary>
    private static async Task<bool> IsDisposedAsync(ClientWebSocket socket, int port)
    {
        try
        {
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None).WaitAsync(WaitLimit);
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Ends a caller's <c>ConnectAsync</c> that a test may have left running (on code without the bound it
    /// never ends by itself): cancels the caller's token and waits for the attempt, with its own limit, so
    /// it cannot fault into another test.
    /// </summary>
    private static async Task ObserveConnectAsync(Task connect, CancellationTokenSource caller)
    {
        await caller.CancelAsync();
        try
        {
            await connect.WaitAsync(WaitLimit);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException
            or TimeoutException)
        {
            // The attempt's own ending, already asserted (or not under test) where it mattered.
        }
    }

    private sealed class NullObserver : IObserver<AriEvent>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(AriEvent value) { }
    }

    /// <summary>
    /// Reads the one timer the caller's own dial created, right after <c>ConnectAsync</c> returned: its bound,
    /// created before the dial and so first on the clock. The reads that follow in a test are then the timers
    /// it is about (a reconnect dial's, a close's), never the caller dial's, which has the same five seconds.
    /// Returns <see langword="null"/> when the caller's dial created none.
    /// </summary>
    private static TimeSpan? DrainTheCallerDialBound(FakeTimeProvider clock) =>
        clock.TimersCreated.TryRead(out var bound) ? bound.DueTime : null;

    /// <summary>
    /// Reads the upgrade request of an accepted dial and answers it with <paramref name="status"/>
    /// instead of 101 Switching Protocols.
    /// </summary>
    private static async Task RefuseUpgradeAsync(NetworkStream stream, string status, CancellationToken ct)
    {
        await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, ct);
        await stream.WriteAsync(RefusalBytes(status), ct);
    }

    /// <summary>
    /// The bytes of an HTTP refusal, for a dial whose upgrade request has already been read.
    /// </summary>
    private static byte[] RefusalBytes(string status) =>
        Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

    /// <summary>
    /// Options for the reconnect tests: auto-reconnect on, and no backoff, so the loop's next dial
    /// follows a failed one at once and nothing in the loop waits on the wall clock.
    /// </summary>
    private static IOptions<AriClientOptions> ReconnectOptions(int port, int maxReconnectAttempts = 0) =>
        Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app",
            ReconnectInitialDelay = TimeSpan.Zero,
            ReconnectMaxDelay = TimeSpan.Zero,
            MaxReconnectAttempts = maxReconnectAttempts,
        });

    /// <summary>Options for the close tests: the defaults, pointed at <paramref name="port"/>.</summary>
    private static IOptions<AriClientOptions> CloseOptions(int port) =>
        Options.Create(new AriClientOptions
        {
            BaseUrl = $"http://127.0.0.1:{port}",
            Username = "asterisk",
            Password = "asterisk",
            Application = "test-app",
        });

    /// <summary>
    /// The Asterisk side of the reconnect tests. It answers the caller's dial and drops it at once,
    /// which starts the client's reconnect loop, then takes every reconnect dial in turn: it counts
    /// it, reads its upgrade request, answers it only when <c>answer</c> says so, and publishes its
    /// number on <see cref="NextDialAsync"/>. A dial it does not answer is held open, never refused,
    /// until the peer is disposed. An answered dial is dropped as soon as the client sends anything on
    /// it, its close frame included, so no disposal waits on a close answer this peer never gives.
    /// </summary>
    private sealed class ReconnectPeer : IAsyncDisposable
    {
        private readonly TcpListener _server = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Channel<int> _dialed = Channel.CreateUnbounded<int>();
        private readonly List<TcpClient> _connections = [];
        private readonly List<Task> _answered = [];
        private readonly Func<int, bool> _answer;
        private readonly Task _run;
        private int _reconnectDials;

        public ReconnectPeer(Func<int, bool> answer)
        {
            _answer = answer;
            _server.Start();
            Port = ((IPEndPoint)_server.LocalEndpoint).Port;
            _run = Task.Run(RunAsync);
        }

        public int Port { get; }

        /// <summary>How many reconnect dials reached this peer. The caller's own dial is not counted.</summary>
        public int ReconnectDials => Volatile.Read(ref _reconnectDials);

        /// <summary>
        /// The number of the next reconnect dial, once its upgrade request has been read (and, for an
        /// answered dial, answered). Faults with <see cref="TimeoutException"/> when none comes.
        /// </summary>
        public Task<int> NextDialAsync() => _dialed.Reader.ReadAsync().AsTask().WaitAsync(WaitLimit);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _run.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            lock (_connections)
            {
                foreach (var connection in _connections)
                    connection.Dispose();
            }

            foreach (var answered in _answered)
                await answered.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);

            _server.Stop();
            _stop.Dispose();
        }

        private async Task RunAsync()
        {
            var ct = _stop.Token;

            // The caller's dial: answered, then dropped, which is what starts the reconnect loop.
            using (var first = await _server.AcceptTcpClientAsync(ct))
            {
                var stream = first.GetStream();
                var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, ct);
                await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, ct);
            }

            while (!ct.IsCancellationRequested)
            {
                var dial = await _server.AcceptTcpClientAsync(ct);
                lock (_connections)
                    _connections.Add(dial);

                var number = Interlocked.Increment(ref _reconnectDials);
                var stream = dial.GetStream();
                var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, ct);
                if (_answer(number))
                {
                    await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, ct);
                    _answered.Add(DropOnFirstByteAsync(dial, ct));
                }

                _dialed.Writer.TryWrite(number);
            }
        }

        private static async Task DropOnFirstByteAsync(TcpClient connection, CancellationToken ct)
        {
            // What arrives, or whether anything does, does not matter: the first byte, an end of
            // stream or an abort all mean the client is done with this connection.
            var received = new byte[1];
            try
            {
                _ = await connection.GetStream().ReadAsync(received, ct);
            }
            catch (IOException)
            {
                // The client aborted the socket instead of closing it: the connection is already gone.
            }

            connection.Dispose();
        }
    }

    /// <summary>
    /// The Asterisk side of the caller-dial tests. It takes every dial in turn: it counts it, reads its upgrade
    /// request, answers it only when <c>answer</c> says so, and publishes its number on
    /// <see cref="NextDialAsync"/>. A dial it does not answer is held open, never refused, until the peer is
    /// disposed. An answered dial is dropped as soon as the client sends anything on it, its close frame
    /// included, so no disposal waits on a close answer this peer never gives.
    /// </summary>
    private sealed class DialPeer : IAsyncDisposable
    {
        private readonly TcpListener _server = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Channel<int> _dialed = Channel.CreateUnbounded<int>();
        private readonly List<TcpClient> _connections = [];
        private readonly List<Task> _answered = [];
        private readonly Func<int, bool> _answer;
        private readonly Task _run;
        private int _dials;

        public DialPeer(Func<int, bool> answer)
        {
            _answer = answer;
            _server.Start();
            Port = ((IPEndPoint)_server.LocalEndpoint).Port;
            _run = Task.Run(RunAsync);
        }

        public int Port { get; }

        /// <summary>
        /// The number of the next dial, once its upgrade request has been read (and, for an answered dial,
        /// answered). Faults with <see cref="TimeoutException"/> when none comes.
        /// </summary>
        public Task<int> NextDialAsync() => _dialed.Reader.ReadAsync().AsTask().WaitAsync(WaitLimit);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _run.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            lock (_connections)
            {
                foreach (var connection in _connections)
                    connection.Dispose();
            }

            foreach (var answered in _answered)
                await answered.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);

            _server.Stop();
            _stop.Dispose();
        }

        private async Task RunAsync()
        {
            var ct = _stop.Token;
            while (!ct.IsCancellationRequested)
            {
                var dial = await _server.AcceptTcpClientAsync(ct);
                lock (_connections)
                    _connections.Add(dial);

                var number = Interlocked.Increment(ref _dials);
                var stream = dial.GetStream();
                var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, ct);
                if (_answer(number))
                {
                    await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, ct);
                    _answered.Add(DropOnFirstByteAsync(dial, ct));
                }

                _dialed.Writer.TryWrite(number);
            }
        }

        private static async Task DropOnFirstByteAsync(TcpClient connection, CancellationToken ct)
        {
            var received = new byte[1];
            try
            {
                _ = await connection.GetStream().ReadAsync(received, ct);
            }
            catch (IOException)
            {
                // The client aborted the socket instead of closing it: the connection is already gone.
            }

            connection.Dispose();
        }
    }

    /// <summary>
    /// The Asterisk side of the close tests. It answers the caller's dial, sends one event, and then
    /// only watches the connection for the client's close frame: it publishes its arrival on
    /// <see cref="CloseSeen"/> and answers it only when told to. A close it does not answer is held,
    /// with the connection open, until the peer is disposed.
    /// </summary>
    private sealed class ClosePeer : IAsyncDisposable
    {
        private static readonly byte[] FirstEvent =
            Encoding.UTF8.GetBytes("""{"type":"StasisStart","application":"test-app"}""");

        private readonly TcpListener _server = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _closeSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _answerClose;
        private readonly Task _run;

        public ClosePeer(bool answerClose)
        {
            _answerClose = answerClose;
            _server.Start();
            Port = ((IPEndPoint)_server.LocalEndpoint).Port;
            _run = Task.Run(RunAsync);
        }

        public int Port { get; }

        /// <summary>Completes when the client's close frame has arrived.</summary>
        public Task CloseSeen => _closeSeen.Task;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _run.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            _server.Stop();
            _stop.Dispose();
        }

        private async Task RunAsync()
        {
            var ct = _stop.Token;

            using var connection = await _server.AcceptTcpClientAsync(ct);
            var stream = connection.GetStream();
            var (wsKey, _) = await WebSocketAudioServer.ReadUpgradeRequestAsync(stream, ct);
            await WebSocketAudioServer.SendUpgradeResponseAsync(stream, wsKey!, ct);

            using var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
            await ws.SendAsync(FirstEvent, WebSocketMessageType.Text, endOfMessage: true, ct);

            var buffer = new byte[1024];
            try
            {
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer.AsMemory(), ct);
                }
                while (result.MessageType != WebSocketMessageType.Close);
            }
            catch (WebSocketException)
            {
                // The client dropped the connection without a close frame: a disconnect that finds its
                // events loop inside a receive aborts the socket instead of closing it. There is no close
                // to see or to answer.
                return;
            }

            _closeSeen.TrySetResult();
            if (_answerClose)
            {
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct);
                return;
            }

            // Never answered: the connection stays open, with the close unanswered, until disposal.
            var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (ct.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), released))
            {
                await released.Task;
            }
        }
    }

    /// <summary>
    /// Holds the client's events loop, once, where it logs the first event it received: after that
    /// receive has completed and before the next one starts. A disconnect made while the loop is held
    /// finds the events socket open and sends its close frame, every time. Made while the loop sits
    /// inside a receive, the same disconnect aborts the socket and sends none, so without the hold the
    /// test would depend on which of the two threads got there first. Everything else is discarded.
    /// </summary>
    private sealed class EventLoopHoldingLogger : ILogger<AriClient>, IDisposable
    {
        private readonly ThreadHold _hold = new();
        private int _holds;

        /// <summary>Completes once the events loop is held. Faults with <see cref="TimeoutException"/> when it never is.</summary>
        public Task HeldAsync() => _hold.Held.WaitAsync(WaitLimit);

        /// <summary>Lets the events loop go on; fails when the hold had already run out. Idempotent.</summary>
        public void Release() => _hold.Release();

        /// <summary>Lets the events loop go on without judging the hold: for cleanup.</summary>
        public void Free() => _hold.Free();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name != "EventReceived" || Interlocked.Exchange(ref _holds, 1) != 0)
                return;

            // Bounded, so a test that fails before it releases the loop cannot hold it for good.
            _hold.Hold(WaitLimit);
        }

        public void Dispose()
        {
            _hold.Free();
        }
    }

    /// <summary>
    /// Keeps what the client logged. <see cref="Entries"/> hands out a copy taken under the write lock.
    /// </summary>
    // Only the runtime may throw it; a test has to raise it itself.
#pragma warning disable CA1859, CA2201, MA0012
    private static Exception OutOfMemory() => new OutOfMemoryException();
#pragma warning restore CA1859, CA2201, MA0012

    /// <summary>The system clock until <see cref="Arm"/>; from then on every timer it is asked for throws out-of-memory.</summary>
    private sealed class ArmableClock : TimeProvider
    {
        private int _armed;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public void Disarm() => Volatile.Write(ref _armed, 0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            Volatile.Read(ref _armed) != 0
                ? throw OutOfMemory()
                // thread-allow: RUNTIME-DISPATCH — hands the product's timer callback to the system provider, as the default clock does
                : System.CreateTimer(callback, state, dueTime, period);
    }

    /// <summary>Records like <see cref="RecordingLogger"/>, and throws out-of-memory the first time it logs the event named <paramref name="throwOn"/>.</summary>
    private sealed class ThrowOnceLogger(string throwOn) : ILogger<AriClient>
    {
        private readonly RecordingLogger _inner = new();
        private int _thrown;

        public IReadOnlyList<LogEntry> Entries => _inner.Entries;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _inner.Log(logLevel, eventId, state, exception, formatter);
            if (eventId.Name == throwOn && Interlocked.Exchange(ref _thrown, 1) == 0)
                throw OutOfMemory();
        }
    }

    /// <summary>Records like <see cref="RecordingLogger"/>, and arms <paramref name="clock"/> on the event named <paramref name="armOn"/>.</summary>
    private sealed class ArmingLogger(ArmableClock clock, string armOn) : ILogger<AriClient>
    {
        private readonly RecordingLogger _inner = new();

        public IReadOnlyList<LogEntry> Entries => _inner.Entries;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _inner.Log(logLevel, eventId, state, exception, formatter);
            if (eventId.Name == armOn) clock.Arm();
        }
    }

    private sealed class RecordingLogger : ILogger<AriClient>
    {
        private readonly List<LogEntry> _entries = [];
        private readonly Lock _gate = new();

        public IReadOnlyList<LogEntry> Entries
        {
            get { lock (_gate) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            IReadOnlyList<KeyValuePair<string, object?>> properties =
                state is IReadOnlyList<KeyValuePair<string, object?>> values ? [.. values] : [];
            lock (_gate) _entries.Add(new LogEntry(logLevel, eventId, properties, exception));
        }
    }

    /// <summary>
    /// The system clock, which also records the client's attempt fields each time a timer is asked for. The only timer a
    /// refused connect asks for is its dial's bound, created on the caller's thread while the attempt's source and
    /// socket are set and before the dial starts, so every attempt is read while it is still running.
    /// </summary>
    private sealed class AttemptCapture(AriClient client) : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<(CancellationTokenSource? Source, ClientWebSocket? Socket)> _attempts = [];

        public IReadOnlyList<(CancellationTokenSource? Source, ClientWebSocket? Socket)> Attempts
        {
            get
            {
                lock (_gate)
                    return [.. _attempts];
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var attempt = ((CancellationTokenSource?)AttemptSourceField.GetValue(client),
                (ClientWebSocket?)AttemptSocketField.GetValue(client));
            lock (_gate)
                _attempts.Add(attempt);
            // thread-allow: RUNTIME-DISPATCH — hands the product's timer callback to the system provider, as the default clock does
            return System.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed record LogEntry(
        LogLevel Level,
        EventId EventId,
        IReadOnlyList<KeyValuePair<string, object?>> Properties,
        Exception? Exception);
}
