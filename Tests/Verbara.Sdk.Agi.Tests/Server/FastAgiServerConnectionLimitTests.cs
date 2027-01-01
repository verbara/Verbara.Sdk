using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Agi.Tests.TestSupport;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Tests.Shared.Logging;
using Verbara.Sdk.Tests.Shared.Sockets;
using Verbara.Sdk.Tests.Shared.Timing;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// <see cref="FastAgiServer.ConnectionTimeout"/> cancels the token of the connection's script from a timer, where an exception
/// that nothing catches ends the process. What a script's callback on that token throws costs a log line and nothing else.
/// </summary>
/// <remarks>
/// The clock is fake, and it runs a timer's callback on the thread that moves it, so what would have ended the process is what
/// <see cref="ManualTimeProvider.Advance"/> throws. The first test uses a real timer, in a process of its own.
/// </remarks>
public sealed class FastAgiServerConnectionLimitTests
{
    private const string LimitLine = "TimeLimitCallbackFailed";
    private const string StopLine = "CancellationCallbackFailed";

    private const string WentOn = "the process went on";

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    /// <summary>What a scenario that runs in its own process does on the line about the callback's failure.</summary>
    public enum OnTheLine
    {
        Writes,
        RunsOutOfMemory,
    }

    [Theory]
    [InlineData(OnTheLine.Writes)]
    [InlineData(OnTheLine.RunsOutOfMemory)]
    public async Task HandleConnectionAsync_ShouldNotEndTheProcess_WhenACallbackThrowsAtTheTimeLimit(OnTheLine logger)
    {
        // Act
        var (exitCode, output) = await AloneProcess.RunAsync(logger.ToString(), TestContext.Current.CancellationToken);

        // Assert
        using (new AssertionScope())
        {
            exitCode.Should().Be(0, "a script's callback does not end the process; it wrote [{0}]", output);
            output.Should().Contain(WentOn, "control: the scenario ran to its end");
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldCancelTheScriptAndLogOnce_WhenItsCallbacksThrowAtTheTimeLimit()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
        using var script = new LimitedScript(
            static () => new InvalidOperationException("callback 1"), static () => new InvalidOperationException("callback 2"));
        await using var server = new ServerUnderTest(script, logger);
        using var peer = await server.StartWithAScriptRunningAsync();

        // Act
        var escaped = Record.Exception(() => server.Clock.Advance(Limit));
        var logged = await BoundedWait.EndsWithinAsync(logger.AskedForAsync(LimitLine), SignalTimeout);
        var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);
        using var next = await server.ConnectAsync();

        // Assert
        using (new AssertionScope())
        {
            escaped.Should().BeNull("what leaves a timer's callback ends the process");
            logged.Should().BeTrue("the failure is reported");
            script.Cancelled.Should().Be(1, "the limit cancels the script's token");
            closed.Should().BeTrue("the script ended, and its connection with it");
            var line = logger.LinesOf(LimitLine).Should().ContainSingle("one connection's failures are one line").Which;
            line.Level.Should().Be(LogLevel.Error);
            line.Exception.Should().BeOfType<AggregateException>()
                .Which.InnerExceptions.Select(static ex => ex.Message).Should().BeEquivalentTo("callback 1", "callback 2");
            logger.LinesOf("ConnectionError").Should().BeEmpty("the script itself did not fail");
            server.Server.State.Should().Be(AgiServerState.Listening);
        }
    }

    /// <summary>A timer has no caller to tell, so the line is where an out-of-memory error is told.</summary>
    [Fact]
    public async Task HandleConnectionAsync_ShouldLogTheOutOfMemoryErrorWithTheRest_WhenACallbackThrowsItAtTheTimeLimit()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
#pragma warning disable CA2201, MA0012 // The failure the other guards let through is raised here on purpose.
        using var script = new LimitedScript(
            static () => new OutOfMemoryException(), static () => new InvalidOperationException("the other callback"));
#pragma warning restore CA2201, MA0012
        await using var server = new ServerUnderTest(script, logger);
        using var peer = await server.StartWithAScriptRunningAsync();

        // Act
        var escaped = Record.Exception(() => server.Clock.Advance(Limit));
        var logged = await BoundedWait.EndsWithinAsync(logger.AskedForAsync(LimitLine), SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            escaped.Should().BeNull("what leaves a timer's callback ends the process");
            logged.Should().BeTrue("the error is not lost");
            logger.LinesOf(LimitLine).Should().ContainSingle()
                .Which.Exception.Should().BeOfType<AggregateException>()
                .Which.InnerExceptions.Select(static ex => ex.GetType()).Should()
                .BeEquivalentTo([typeof(OutOfMemoryException), typeof(InvalidOperationException)]);
        }
    }

    /// <summary>A source that the connection's end has disposed fails with the same type, and that one is not reported.</summary>
    [Fact]
    public async Task HandleConnectionAsync_ShouldLogTheFailure_WhenACallbackThrowsObjectDisposedAtTheTimeLimit()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
        using var script = new LimitedScript(static () => new ObjectDisposedException("the script's own"));
        await using var server = new ServerUnderTest(script, logger);
        using var peer = await server.StartWithAScriptRunningAsync();

        // Act
        var escaped = Record.Exception(() => server.Clock.Advance(Limit));
        var logged = await BoundedWait.EndsWithinAsync(logger.AskedForAsync(LimitLine), SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            escaped.Should().BeNull("what leaves a timer's callback ends the process");
            logged.Should().BeTrue("the failure is the script's");
            logger.LinesOf(LimitLine).Should().ContainSingle()
                .Which.Exception.Should().BeOfType<AggregateException>()
                .Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<ObjectDisposedException>()
                .Which.ObjectName.Should().Be("the script's own");
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldCloseTheConnection_WhenTheLoggerThrowsOnTheCallbacksFailureAtTheTimeLimit()
    {
        // Arrange
        using var unobserved = new UnobservedServerFaults("ConnectionLimit");
        var logger = new FailingHostLog(HostLoggerFailure.On(LimitLine));
        using var script = new LimitedScript(static () => new InvalidOperationException("the script's callback"));
        await using var server = new ServerUnderTest(script, logger);
        using var peer = await server.StartWithAScriptRunningAsync();

        // Act
        var escaped = Record.Exception(() => server.Clock.Advance(Limit));
        var asked = await BoundedWait.EndsWithinAsync(logger.AskedForAsync(LimitLine), SignalTimeout);
        var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);
        using var next = await server.ConnectAsync();
        UnobservedServerFaults.CollectDiscardedTasks();

        // Assert
        using (new AssertionScope())
        {
            escaped.Should().BeNull("what leaves a timer's callback ends the process");
            asked.Should().BeTrue();
            logger.ThrewOn(LimitLine).Should().BeTrue("control: the line failed");
            closed.Should().BeTrue();
            unobserved.Faults.Should().BeEmpty("the line is lost, and nothing else fails");
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldCancelTheScriptAtTheLimitAndNotBefore_WhenNoCallbackThrows()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
        using var script = new LimitedScript();
        await using var server = new ServerUnderTest(script, logger);
        using var peer = await server.StartWithAScriptRunningAsync();

        // Act
        server.Clock.Advance(Limit - TimeSpan.FromTicks(1));
        var cancelledEarly = script.Token.IsCancellationRequested;
        server.Clock.Advance(TimeSpan.FromTicks(1));
        var cancelledAtTheLimit = script.Token.IsCancellationRequested;
        var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            cancelledEarly.Should().BeFalse("the limit has not run out");
            cancelledAtTheLimit.Should().BeTrue("the token is cancelled as the limit runs out, before any callback runs");
            closed.Should().BeTrue();
            logger.LinesOf(LimitLine).Should().BeEmpty();
        }
    }

    /// <summary>The tick that was under way when the connection ended is the one its timer's release cannot take back.</summary>
    [Fact]
    public async Task HandleConnectionAsync_ShouldReleaseItsTimerAndIgnoreALateTick_WhenTheConnectionEndsBeforeItsLimit()
    {
        // Arrange
        using var unobserved = new UnobservedServerFaults("ConnectionLimit");
        var logger = new FailingHostLog(HostLoggerFailure.None);
        using var script = new LimitedScript(static () => new InvalidOperationException("the script's callback"));
        await using var server = new ServerUnderTest(script, logger);
        var handled = server.FirstConnectionHandledAsync();
        using var peer = await server.StartWithAScriptRunningAsync();
        server.Clock.TimersCreated.TryRead(out var timer).Should().BeTrue("control: the connection has a limit");

        // Act
        script.LetGo();
        var ended = await BoundedWait.EndsWithinAsync(handled, SignalTimeout);
        var released = timer!.DueAt is null;
        var escaped = Record.Exception(timer.Fire);
        UnobservedServerFaults.CollectDiscardedTasks();

        // Assert
        using (new AssertionScope())
        {
            ended.Should().BeTrue();
            timer.DueTime.Should().Be(Limit);
            released.Should().BeTrue("a connection that ended leaves no timer behind");
            escaped.Should().BeNull("what leaves a timer's callback ends the process");
            unobserved.Faults.Should().BeEmpty("the late tick finds the connection over, and that is no failure");
            logger.LinesOf(LimitLine).Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleConnectionAsync_ShouldReportTheFailureOnce_WhenTheLimitAndTheStopBothCome(bool limitFirst)
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
        using var script = new LimitedScript(static () => new InvalidOperationException("the script's callback")) { EndsWhenCancelled = false };
        await using var server = new ServerUnderTest(script, logger);
        using var peer = await server.StartWithAScriptRunningAsync();

        // Act
        Exception? escaped = null;
        if (limitFirst)
        {
            escaped = Record.Exception(() => server.Clock.Advance(Limit));
            await BoundedWait.EndsWithinAsync(logger.AskedForAsync(LimitLine), SignalTimeout);
        }

        var stopFailure = await Record.ExceptionAsync(() => server.StopAsync());
        if (!limitFirst)
            escaped = Record.Exception(() => server.Clock.Advance(Limit));

        script.LetGo();
        var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            escaped.Should().BeNull("what leaves a timer's callback ends the process");
            stopFailure.Should().BeNull();
            closed.Should().BeTrue();
            server.Server.State.Should().Be(AgiServerState.Stopped);
            logger.LinesOf(LimitLine).Should().HaveCount(limitFirst ? 1 : 0);
            logger.LinesOf(StopLine).Should().HaveCount(limitFirst ? 0 : 1);
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_ShouldReportTheFailureOnce_WhenTheLimitAndTheStopOverlap()
    {
        for (var round = 0; round < 50; round++)
        {
            // Arrange
            var logger = new FailingHostLog(HostLoggerFailure.None);
            using var script = new LimitedScript(static () => new InvalidOperationException("the script's callback"));
            await using var server = new ServerUnderTest(script, logger);
            using var peer = await server.StartWithAScriptRunningAsync();
            using var gate = new Barrier(2);

            // Act
            var limit = Task.Run(
                () =>
                {
                    gate.SignalAndWait(SignalTimeout);
                    return Record.Exception(() => server.Clock.Advance(Limit));
                },
                TestContext.Current.CancellationToken);
            gate.SignalAndWait(SignalTimeout, TestContext.Current.CancellationToken);
            var stopFailure = await Record.ExceptionAsync(() => server.StopAsync());
            var escaped = await limit;
            var reported = await BoundedWait.EndsWithinAsync(
                Task.WhenAny(logger.AskedForAsync(LimitLine), logger.AskedForAsync(StopLine)), SignalTimeout);
            var closed = await BoundedWait.EndsWithinAsync(peer.Closed, SignalTimeout);

            // Assert
            using (new AssertionScope($"round {round}"))
            {
                escaped.Should().BeNull("what leaves a timer's callback ends the process");
                stopFailure.Should().BeNull();
                closed.Should().BeTrue();
                reported.Should().BeTrue();
                (logger.LinesOf(LimitLine).Count + logger.LinesOf(StopLine).Count).Should().Be(1, "the callback failed once");
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-5000)]
    public async Task HandleConnectionAsync_ShouldArmNoTimer_WhenThereIsNoTimeLimit(int milliseconds)
    {
        // Arrange
        using var script = new LimitedScript();
        await using var server = new ServerUnderTest(script, new FailingHostLog(HostLoggerFailure.None));
        server.Server.ConnectionTimeout = TimeSpan.FromMilliseconds(milliseconds);

        // Act
        using var peer = await server.StartWithAScriptRunningAsync();

        // Assert
        server.Clock.TimersCreated.TryRead(out _).Should().BeFalse("the script runs, and nothing limits it");
    }

    /// <summary>
    /// What the process of its own runs: the limit of a first connection runs out, and a second connection is then served. A wait
    /// that reaches its bound throws.
    /// </summary>
    internal static async Task<string> RunAloneAsync(string scenario)
    {
        using var script = new LimitedScript(static () => new InvalidOperationException("the script's callback"));
        var logger = new AloneLog(Enum.Parse<OnTheLine>(scenario));
        var clock = new HeldTimeProvider();
        await using var server = new FastAgiServer(0, script, logger, clock) { ConnectionTimeout = Limit };
        await server.StartAsync();
        using var peer = await AgiScriptPeer.ConnectAsync(server.BoundPort, CancellationToken.None);

        // A limit that ran out before the script registered its callback would run it inside the script, not on the timer.
        var ran = await script.EnteredAsync(SignalTimeout);
        clock.LetTheTimerRunOut();
        await logger.Asked.WaitAsync(SignalTimeout);
        await peer.Closed.WaitAsync(SignalTimeout);

        server.ConnectionTimeout = TimeSpan.Zero;
        using var next = await AgiScriptPeer.ConnectAsync(server.BoundPort, CancellationToken.None);
        ran &= await script.EnteredAsync(SignalTimeout);
        script.LetGo();
        return ran ? WentOn : "a script did not run";
    }

    /// <summary>The system's timers, one of them held until it is told to run out, so its callback runs on a real timer's thread.</summary>
    private sealed class HeldTimeProvider : TimeProvider
    {
        private ITimer? _held;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _held = System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); // thread-allow: RUNTIME-DISPATCH — stands in for the system's clock, in a child process

        public void LetTheTimerRunOut() => _held!.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    /// <summary>A started server on a fake clock. Its disposal ends it whatever the test found.</summary>
    private sealed class ServerUnderTest : IAsyncDisposable
    {
        private readonly LimitedScript _script;

        public ServerUnderTest(LimitedScript script, FailingHostLog logger)
        {
            _script = script;
            Server = new FastAgiServer(0, script, logger.For<FastAgiServer>(), Clock) { ConnectionTimeout = Limit };
        }

        public FakeTimeProvider Clock { get; } = new();

        public FastAgiServer Server { get; }

        public async Task<AgiScriptPeer> StartWithAScriptRunningAsync()
        {
            await Server.StartAsync(TestContext.Current.CancellationToken);
            return await ConnectAsync();
        }

        /// <summary>
        /// Ends when the handler of the first connection releases its client, the last thing it does. The peer sees the
        /// connection closed before that, while the handler still holds its time limit. Called before the start.
        /// </summary>
        public Task FirstConnectionHandledAsync()
        {
            var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TcpListener? listener = null;
            Server.CreateListener = port => listener = new TcpListener(IPAddress.Loopback, port);
            Server.AcceptOverride = async ct =>
            {
                var client = new ReleaseSignallingClient(await listener!.AcceptSocketAsync(ct));
                _ = client.Released.ContinueWith(
                    _ => handled.TrySetResult(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                return client;
            };
            return handled.Task;
        }

        /// <summary>Connects, and returns once this connection's script has registered its callbacks.</summary>
        public async Task<AgiScriptPeer> ConnectAsync()
        {
            var peer = await AgiScriptPeer.ConnectAsync(Server.BoundPort, TestContext.Current.CancellationToken);
            (await _script.EnteredAsync(SignalTimeout)).Should().BeTrue("control: the script runs");
            return peer;
        }

        public Task StopAsync() => Server.StopAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout);

        public async ValueTask DisposeAsync()
        {
            _script.LetGo();
            await Record.ExceptionAsync(() => Server.StopAsync().AsTask().WaitAsync(SignalTimeout));
        }
    }

    /// <summary>
    /// A script whose callbacks on its token throw. It ends when its token is cancelled, unless told not to, or when it is let go.
    /// </summary>
    private sealed class LimitedScript(params Func<Exception>[] failures) : IMappingStrategy, IAgiScript, IDisposable
    {
        private readonly SemaphoreSlim _entered = new(0);
        private readonly TaskCompletionSource _letGo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _cancelled;

        public bool EndsWhenCancelled { get; init; } = true;

        /// <summary>The token of the last connection.</summary>
        public CancellationToken Token { get; private set; }

        /// <summary>How many connections had their token's callbacks run.</summary>
        public int Cancelled => Volatile.Read(ref _cancelled);

        public Task<bool> EnteredAsync(TimeSpan bound) => _entered.WaitAsync(bound);

        public void LetGo() => _letGo.TrySetResult();

        public IAgiScript Resolve(IAgiRequest request) => this;

        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Callbacks run last registered first, so this one runs after all that throw. None is taken back: the connection's
            // end releases them.
            cancellationToken.Register(() =>
            {
                Interlocked.Increment(ref _cancelled);
                if (EndsWhenCancelled)
                    cancelled.TrySetResult();
            });
            foreach (var failure in failures)
                cancellationToken.Register(() => throw failure());

            _entered.Release();
            await Task.WhenAny(cancelled.Task, _letGo.Task);
        }

        public void Dispose() => _entered.Dispose();
    }

    /// <summary>The child's logger. It says when it was asked for the line, and may throw an error no guard takes.</summary>
    private sealed class AloneLog(OnTheLine onTheLine) : ILogger<FastAgiServer>
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Asked => _asked.Task;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!string.Equals(eventId.Name, LimitLine, StringComparison.Ordinal))
                return;

            _asked.TrySetResult();
#pragma warning disable CA2201, MA0012 // The failure the logger's guard lets through is raised here on purpose.
            if (onTheLine == OnTheLine.RunsOutOfMemory)
                throw new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
        }
    }
}
