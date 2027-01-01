using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Tests.Shared.Logging;
using Verbara.Sdk.Tests.Shared.Sockets;
using Verbara.Sdk.Tests.Shared.Timing;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// A server has one listener at a time, whatever order its starts and stops come in: a start of a running server changes
/// nothing, and a stop ends the listener it found and no later one.
/// </summary>
public sealed class FastAgiServerSecondStartTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartAsync_ShouldChangeNothing_WhenTheServerIsRunning(bool fixedPort)
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
        using var requests = new CountingStrategy();
        var sockets = new CreatedSockets();
        var (server, _) = await LoopbackServerBind.StartAsync(
            port => new FastAgiServer(fixedPort ? port : 0, requests, logger.For<FastAgiServer>()) { CreateListener = sockets.Create },
            s => s.StartAsync(TestContext.Current.CancellationToken));
        var port = server.BoundPort;
        await RequestAsync(port);
        (await requests.NextAsync(SignalTimeout)).Should().BeTrue("control: the first start serves");

        // Act
        var second = await Record.ExceptionAsync(async () => await server.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            second.Should().BeNull("the server already runs");
            server.State.Should().Be(AgiServerState.Listening);
            server.BoundPort.Should().Be(port);
            logger.LinesOf("ServerStarted").Should().ContainSingle("nothing was started again");
            for (var i = 0; i < 2; i++)
            {
                await RequestAsync(port);
                (await requests.NextAsync(SignalTimeout)).Should().BeTrue("the server goes on serving where it did");
            }

            (await BoundedWait.EndsWithinAsync(server.StopAsync(TestContext.Current.CancellationToken).AsTask(), SignalTimeout))
                .Should().BeTrue("the stop ends the loop that runs");
            server.State.Should().Be(AgiServerState.Stopped);
            sockets.Open.Should().Be(0, "the stop released every listener the server created");
        }
    }

    [Fact]
    public async Task StartAsync_ShouldBindOnce_WhenStartsOverlap()
    {
        const int Rounds = 100;
        const int Starts = 4;
        using var requests = new CountingStrategy();
        for (var round = 0; round < Rounds; round++)
        {
            // Arrange
            var logger = new FailingHostLog(HostLoggerFailure.None);
            var sockets = new CreatedSockets();
            var server = new FastAgiServer(0, requests, logger.For<FastAgiServer>()) { CreateListener = sockets.Create };
            using var gate = new Barrier(Starts);

            // Act
            var starts = Enumerable.Range(0, Starts).Select(_ => Task.Run(async () =>
            {
                gate.SignalAndWait(SignalTimeout, TestContext.Current.CancellationToken);
                await server.StartAsync(TestContext.Current.CancellationToken);
            })).ToArray();
            await Task.WhenAll(starts).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Assert
            logger.LinesOf("ServerStarted").Should().ContainSingle("one start binds, and the others find it running");
            server.State.Should().Be(AgiServerState.Listening);
            (await BoundedWait.EndsWithinAsync(server.StopAsync(TestContext.Current.CancellationToken).AsTask(), SignalTimeout)).Should().BeTrue();
            sockets.Open.Should().Be(0, "the stop released every listener the starts created");
        }
    }

    /// <summary>One start is held just before it binds. The starts that come meanwhile have nothing to return to their callers yet.</summary>
    [Fact]
    public async Task StartAsync_ShouldNotReturn_WhenAnotherStartIsStillBinding()
    {
        // Arrange
        using var requests = new CountingStrategy();
        var binding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var letGo = new ManualResetEventSlim();
        var created = 0;
        var server = new FastAgiServer(0, requests, new FailingHostLog(HostLoggerFailure.None).For<FastAgiServer>())
        {
            CreateListener = port =>
            {
                if (Interlocked.Increment(ref created) == 1)
                {
                    binding.TrySetResult();
                    letGo.Wait(SignalTimeout, TestContext.Current.CancellationToken);
                }

                return new TcpListener(IPAddress.Any, port);
            },
        };
        var first = Task.Run(async () => await server.StartAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        await binding.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act
        var second = Task.Run(async () =>
        {
            await server.StartAsync(TestContext.Current.CancellationToken);
            return server.State;
        }, TestContext.Current.CancellationToken);
        var returnedEarly = await BoundedWait.EndsWithinAsync(second, TimeSpan.FromMilliseconds(200));
        letGo.Set();

        // Assert
        using (new AssertionScope())
        {
            returnedEarly.Should().BeFalse("the server does not listen yet");
            (await second.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken)).Should().Be(AgiServerState.Listening);
            await first.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
            await server.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task StartAsync_ShouldFailEveryStart_WhenStartsOverlapOnAHeldPort()
    {
        const int Rounds = 50;
        const int Starts = 4;
        using var requests = new CountingStrategy();
        using var holder = new TcpListener(IPAddress.Any, 0);
        holder.Start();
        var port = ((IPEndPoint)holder.LocalEndpoint).Port;
        for (var round = 0; round < Rounds; round++)
        {
            // Arrange
            var server = new FastAgiServer(port, requests, new FailingHostLog(HostLoggerFailure.None).For<FastAgiServer>());
            using var gate = new Barrier(Starts);

            // Act
            var starts = Enumerable.Range(0, Starts).Select(_ => Task.Run(async () =>
            {
                gate.SignalAndWait(SignalTimeout, TestContext.Current.CancellationToken);
                return await Record.ExceptionAsync(async () => await server.StartAsync(TestContext.Current.CancellationToken));
            })).ToArray();
            var failures = await Task.WhenAll(starts).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

            // Assert
            failures.OfType<SocketException>().Should().ContainSingle("one start tries the port");
            failures.OfType<InvalidOperationException>().Should().HaveCount(Starts - 1, "the others find the server faulted");
            server.State.Should().Be(AgiServerState.Faulted);
        }
    }

    [Fact]
    public async Task StartAsync_ShouldServe_WhenAFailedStartWasStoppedAndThePortIsFree()
    {
        // Arrange
        using var requests = new CountingStrategy();
        using var holder = new TcpListener(IPAddress.Any, 0);
        holder.Start();
        var server = new FastAgiServer(((IPEndPoint)holder.LocalEndpoint).Port, requests, new FailingHostLog(HostLoggerFailure.None).For<FastAgiServer>());
        (await Record.ExceptionAsync(async () => await server.StartAsync(TestContext.Current.CancellationToken))).Should().BeOfType<SocketException>();
        holder.Stop();
        await server.StopAsync(TestContext.Current.CancellationToken);

        // Act
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        server.State.Should().Be(AgiServerState.Listening);
        await RequestAsync(server.BoundPort);
        (await requests.NextAsync(SignalTimeout)).Should().BeTrue();
        await server.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The stop is held at its wait for the accept loop, by an accept that ignores the stop until the test lets it go. The
    /// start comes then, and the old accept ends after it, in each of the shapes a stopped accept has. On a fixed port the
    /// start also needs the stop to have released it by then.
    /// </summary>
    [Theory]
    [InlineData(nameof(OperationCanceledException), false)]
    [InlineData(nameof(SocketException), false)]
    [InlineData(nameof(OperationCanceledException), true)]
    public async Task StopAsync_ShouldLeaveALaterStartServing_WhenItIsStillEnding(string ending, bool fixedPort)
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
        using var requests = new CountingStrategy();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (server, _) = await LoopbackServerBind.StartAsync(
            port => new FastAgiServer(fixedPort ? port : 0, requests, logger.For<FastAgiServer>()) { AcceptOverride = HeldAcceptAsync },
            s => s.StartAsync(TestContext.Current.CancellationToken));
        var firstPort = server.BoundPort;
        await asked.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        var stopping = server.StopAsync(TestContext.Current.CancellationToken).AsTask();
        server.AcceptOverride = null;

        // Act
        var later = await Record.ExceptionAsync(async () => await server.StartAsync(TestContext.Current.CancellationToken));
        letGo.SetResult();
        var stopped = await BoundedWait.EndsWithinAsync(stopping, SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            later.Should().BeNull("the stop has released its port already");
            if (fixedPort)
                server.BoundPort.Should().Be(firstPort);
            stopped.Should().BeTrue("the stop waits for the loop it ended, not for a later one");
            server.State.Should().Be(AgiServerState.Listening, "the later start's server runs");
            logger.LinesOf("AcceptLoopFailed").Should().BeEmpty("the old accept was ended by the stop");
            await RequestAsync(server.BoundPort);
            (await requests.NextAsync(SignalTimeout)).Should().BeTrue("the later start serves");
            (await BoundedWait.EndsWithinAsync(server.StopAsync(TestContext.Current.CancellationToken).AsTask(), SignalTimeout))
                .Should().BeTrue("a later stop ends it");
            server.State.Should().Be(AgiServerState.Stopped);
        }

        async ValueTask<TcpClient> HeldAcceptAsync(CancellationToken ct)
        {
            asked.TrySetResult();
            await letGo.Task;
            throw ending == nameof(SocketException)
                ? new SocketException((int)SocketError.OperationAborted)
                : new OperationCanceledException(ct);
        }
    }

    /// <summary>
    /// A script's cancellation callback runs inside the stop, before the stop waits for its loop. One that starts the server
    /// and waits for the start puts a later start exactly there.
    /// </summary>
    [Fact]
    public async Task StopAsync_ShouldReturn_WhenAScriptsCancellationCallbackStartsTheServer()
    {
        // Arrange
        FastAgiServer? server = null;
        var startReturned = false;
        var script = new CancellationScript(() => startReturned = Task.Run(async () => await server!.StartAsync()).Wait(SignalTimeout));
        server = new FastAgiServer(0, script, new FailingHostLog(HostLoggerFailure.None).For<FastAgiServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);
        await RequestAsync(server.BoundPort);
        await script.Entered.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act
        var stopped = await BoundedWait.EndsWithinAsync(server.StopAsync(TestContext.Current.CancellationToken).AsTask(), SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            startReturned.Should().BeTrue("a start does not wait for the stop under way");
            stopped.Should().BeTrue("the stop waits for the loop it ended, not for a later one");
            server.State.Should().Be(AgiServerState.Listening);
            (await BoundedWait.EndsWithinAsync(server.StopAsync(TestContext.Current.CancellationToken).AsTask(), SignalTimeout)).Should().BeTrue();
        }
    }

    /// <summary>A control: a stop made from inside the stop, by a script's cancellation callback, does not wait for that callback.</summary>
    [Fact]
    public async Task StopAsync_ShouldReturn_WhenAScriptsCancellationCallbackStopsTheServer()
    {
        // Arrange
        FastAgiServer? server = null;
        var innerReturned = false;
        var script = new CancellationScript(() => innerReturned = Task.Run(async () => await server!.StopAsync()).Wait(SignalTimeout));
        server = new FastAgiServer(0, script, new FailingHostLog(HostLoggerFailure.None).For<FastAgiServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);
        await RequestAsync(server.BoundPort);
        await script.Entered.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act
        var stopped = await BoundedWait.EndsWithinAsync(server.StopAsync(TestContext.Current.CancellationToken).AsTask(), SignalTimeout * 2);

        // Assert
        using (new AssertionScope())
        {
            innerReturned.Should().BeTrue("a stop does not wait for the callbacks another stop is running");
            stopped.Should().BeTrue();
            server.State.Should().Be(AgiServerState.Stopped);
        }
    }

    [Fact]
    public async Task StartAsync_ShouldLeaveOneOutcome_WhenItOverlapsAStop()
    {
        const int Rounds = 300;
        using var requests = new CountingStrategy();
        for (var round = 0; round < Rounds; round++)
        {
            // Arrange
            var sockets = new CreatedSockets();
            var server = new FastAgiServer(0, requests, new FailingHostLog(HostLoggerFailure.None).For<FastAgiServer>())
            {
                CreateListener = sockets.Create,
            };
            await server.StartAsync(TestContext.Current.CancellationToken);
            using var gate = new Barrier(2);

            // Act
            var stop = Task.Run(async () =>
            {
                gate.SignalAndWait(SignalTimeout, TestContext.Current.CancellationToken);
                await server.StopAsync(TestContext.Current.CancellationToken);
            }, TestContext.Current.CancellationToken);
            var start = Task.Run(async () =>
            {
                gate.SignalAndWait(SignalTimeout, TestContext.Current.CancellationToken);
                await server.StartAsync(TestContext.Current.CancellationToken);
            }, TestContext.Current.CancellationToken);
            var failure = await Record.ExceptionAsync(() => start.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));
            var stopped = await BoundedWait.EndsWithinAsync(stop, SignalTimeout);

            // Assert
            failure.Should().BeNull("a stop does not take the listener of a start under way");
            stopped.Should().BeTrue("the stop waits for the loop it ended, not for a later one");
            server.State.Should().BeOneOf(AgiServerState.Listening, AgiServerState.Stopped);
            if (server.State == AgiServerState.Listening)
            {
                await RequestAsync(server.BoundPort);
                (await requests.NextAsync(SignalTimeout)).Should().BeTrue("a server that says it listens serves");
            }
            else
            {
                sockets.Open.Should().Be(0, "a server that says it stopped has no listener");
            }

            (await BoundedWait.EndsWithinAsync(server.StopAsync(TestContext.Current.CancellationToken).AsTask(), SignalTimeout)).Should().BeTrue();
        }
    }

    /// <summary>
    /// The stop is held at its wait for the accept loop, and something takes the port the stop has released. The start that
    /// comes then fails, and what it published is not the stop's to change.
    /// </summary>
    [Fact]
    public async Task StopAsync_ShouldLeaveTheServerFaulted_WhenAStartFailsWhileItIsStillEnding()
    {
        // Arrange
        using var requests = new CountingStrategy();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var holder = new TcpListener(IPAddress.Any, 0);
        holder.Start();
        var held = ((IPEndPoint)holder.LocalEndpoint).Port;
        var listeners = new Queue<int>([0, held]);
        var server = new FastAgiServer(0, requests, new FailingHostLog(HostLoggerFailure.None).For<FastAgiServer>())
        {
            CreateListener = _ => new TcpListener(IPAddress.Any, listeners.Count > 0 ? listeners.Dequeue() : 0),
            AcceptOverride = async ct =>
            {
                asked.TrySetResult();
                await letGo.Task;
                throw new OperationCanceledException(ct);
            },
        };
        await server.StartAsync(TestContext.Current.CancellationToken);
        await asked.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        var stopping = server.StopAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        var failure = await Record.ExceptionAsync(async () => await server.StartAsync(TestContext.Current.CancellationToken));
        letGo.SetResult();
        var stopped = await BoundedWait.EndsWithinAsync(stopping, SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            failure.Should().BeOfType<SocketException>();
            stopped.Should().BeTrue();
            server.State.Should().Be(AgiServerState.Faulted, "the start failed after the stop began");
            (await Record.ExceptionAsync(async () => await server.StartAsync(TestContext.Current.CancellationToken)))
                .Should().BeOfType<InvalidOperationException>("no stop came after the failure");
            await server.StopAsync(TestContext.Current.CancellationToken);
            server.State.Should().Be(AgiServerState.Stopped);
        }
    }

    [Fact]
    public async Task StartAsync_ShouldReleaseItsSocketAndFailItsTask_WhenThePortIsHeld()
    {
        // Arrange
        using var requests = new CountingStrategy();
        using var holder = new TcpListener(IPAddress.Any, 0);
        holder.Start();
        var sockets = new CreatedSockets();
        var server = new FastAgiServer(
            ((IPEndPoint)holder.LocalEndpoint).Port, requests, new FailingHostLog(HostLoggerFailure.None).For<FastAgiServer>())
        {
            CreateListener = sockets.Create,
        };

        // Act
        var start = ValueTask.CompletedTask;
        var call = () => { start = server.StartAsync(TestContext.Current.CancellationToken); };

        // Assert
        call.Should().NotThrow("a start fails through what it returns, so a caller that starts several servers starts them all");
        (await Record.ExceptionAsync(async () => await start)).Should().BeOfType<SocketException>()
            .Which.SocketErrorCode.Should().Be(SocketError.AddressAlreadyInUse);
        sockets.Created.Should().Be(1);
        sockets.Open.Should().Be(0, "nobody owns the socket of a start that failed");
        server.State.Should().Be(AgiServerState.Faulted);
    }

    [Fact]
    public async Task StartAsync_ShouldLeaveTheServerStopped_WhenThePortIsNotAPortNumber()
    {
        using var requests = new CountingStrategy();
        var server = new FastAgiServer(65_536, requests, new FailingHostLog(HostLoggerFailure.None).For<FastAgiServer>());

        var failure = await Record.ExceptionAsync(async () => await server.StartAsync(TestContext.Current.CancellationToken));

        failure.Should().BeOfType<ArgumentOutOfRangeException>();
        server.State.Should().Be(AgiServerState.Stopped, "nothing was started");
    }

    /// <summary>The start's line is the host's code: a logger that waits there for a stop made on another thread gets it.</summary>
    [Fact]
    public async Task StartAsync_ShouldHoldNothing_WhenItWritesItsLine()
    {
        // Arrange
        using var requests = new CountingStrategy();
        var stopped = false;
        FastAgiServer? server = null;
        var logger = new StartedLogger(() => stopped = Task.Run(async () => await server!.StopAsync()).Wait(SignalTimeout));
        server = new FastAgiServer(0, requests, logger);

        // Act
        await server.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        stopped.Should().BeTrue("the start holds no lock while the host's logger runs");
        server.State.Should().Be(AgiServerState.Stopped);
    }

    /// <summary>Sends one whole request on a connection of its own, or nothing when the port refuses it.</summary>
    private static async Task RequestAsync(int port)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
            await client.GetStream().WriteAsync(
                "agi_network: yes\nagi_network_script: probe\nagi_request: agi://host/probe\n\n"u8.ToArray(), TestContext.Current.CancellationToken);
        }
        catch (SocketException)
        {
            // Nothing listens there.
        }
    }

    /// <summary>The sockets of the listeners a server created, kept to read afterwards which of them are still open.</summary>
    private sealed class CreatedSockets
    {
        private readonly ConcurrentQueue<Socket> _sockets = new();

        public int Created => _sockets.Count;

        public int Open => _sockets.Count(static socket => !socket.SafeHandle.IsClosed);

        public TcpListener Create(int port)
        {
            var listener = new TcpListener(IPAddress.Any, port);
            _sockets.Enqueue(listener.Server);
            return listener;
        }
    }

    /// <summary>Runs an action from the server's first Information line, which is "Server started".</summary>
    private sealed class StartedLogger(Action onStarted) : ILogger<FastAgiServer>
    {
        private Action? _onStarted = onStarted;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information)
                Interlocked.Exchange(ref _onStarted, null)?.Invoke();
        }
    }

    /// <summary>A script that runs an action when its token is cancelled, and ends once the action has.</summary>
    private sealed class CancellationScript(Action onCancelled) : IMappingStrategy, IAgiScript
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public IAgiScript? Resolve(IAgiRequest request) => this;

        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            // Not disposed before the action has run: that is what the script waits for.
            await using var registration = cancellationToken.Register(() =>
            {
                onCancelled();
                _ended.TrySetResult();
            });
            _entered.TrySetResult();
            await _ended.Task;
        }
    }

    /// <summary>Counts the requests that reach the server's strategy, and runs nothing for them.</summary>
    private sealed class CountingStrategy : IMappingStrategy, IDisposable
    {
        private readonly SemaphoreSlim _requests = new(0);

        public Task<bool> NextAsync(TimeSpan bound) => _requests.WaitAsync(bound);

        public IAgiScript? Resolve(IAgiRequest request)
        {
            _requests.Release();
            return null;
        }

        public void Dispose() => _requests.Dispose();
    }
}
