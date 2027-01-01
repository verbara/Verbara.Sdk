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
using Verbara.Sdk.Tests.Shared.Timing;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// A script can register a callback on the token it is given, and the server's stop runs it. One that throws costs the
/// stop a log line and nothing else: it waits for its loop, releases its port and says that the server stopped.
/// </summary>
public sealed class FastAgiServerThrowingCallbackTests
{
    private const string FailureLine = "CancellationCallbackFailed";

    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The ways a host ends a server.</summary>
    public enum Ending
    {
        Stop,
        Disposal,
        AwaitUsing,
    }

    [Theory]
    [InlineData(Ending.Stop)]
    [InlineData(Ending.Disposal)]
    [InlineData(Ending.AwaitUsing)]
    public async Task StopAsync_ShouldStopAndLogTheFailureOnce_WhenAScriptsCancellationCallbackThrows(Ending ending)
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
        using var script = new ThrowingCallbackScript(static () => new InvalidOperationException("the script's callback"));
        await using var server = new ServerUnderTest(script, logger);
        using var peer = await server.StartWithAScriptRunningAsync(script);

        // Act
        var failure = await Record.ExceptionAsync(() => server.EndAsync(ending));

        // Assert
        using (new AssertionScope())
        {
            failure.Should().BeNull("the callback is the script's, and the host asked only for the stop");
            server.Server.State.Should().Be(AgiServerState.Stopped, "the server stopped");
            server.PortReleased.Should().BeTrue();
            var line = logger.LinesOf(FailureLine).Should().ContainSingle("the failure is reported, once").Which;
            line.Level.Should().Be(LogLevel.Error);
            line.Exception.Should().BeOfType<AggregateException>()
                .Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>();
            logger.LinesOf("ServerStopped").Should().ContainSingle();
        }
    }

    /// <summary>The loop is held in an accept that ignores the stop until the test lets it go.</summary>
    [Theory]
    [InlineData(Ending.Stop)]
    [InlineData(Ending.Disposal)]
    [InlineData(Ending.AwaitUsing)]
    public async Task StopAsync_ShouldStillWaitForItsLoop_WhenAScriptsCancellationCallbackThrows(Ending ending)
    {
        // Arrange
        using var script = new ThrowingCallbackScript(static () => new InvalidOperationException("the script's callback"));
        await using var server = new ServerUnderTest(script, new FailingHostLog(HostLoggerFailure.None));
        server.HoldTheSecondAccept();
        using var peer = await server.StartWithAScriptRunningAsync(script);
        await server.LoopHeld.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act
        var stopping = Record.ExceptionAsync(() => server.EndAsync(ending)).AsTask();
        var returnedEarly = await BoundedWait.EndsWithinAsync(stopping, TimeSpan.FromMilliseconds(200));
        server.LetTheLoopGo();
        var returned = await BoundedWait.EndsWithinAsync(stopping, SignalTimeout);

        // Assert
        using (new AssertionScope())
        {
            returnedEarly.Should().BeFalse("the accept loop has not ended yet");
            returned.Should().BeTrue();
            server.Server.State.Should().Be(AgiServerState.Stopped);
        }
    }

    [Fact]
    public async Task StopAsync_ShouldLogEveryFailureInOneLine_WhenTheCallbacksOfTwoScriptsThrow()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
        var calls = 0;
        using var script = new ThrowingCallbackScript(() => new InvalidOperationException($"callback {Interlocked.Increment(ref calls)}"));
        await using var server = new ServerUnderTest(script, logger);
        using var first = await server.StartWithAScriptRunningAsync(script);
        using var second = await server.ConnectAsync(script);

        // Act
        var failure = await Record.ExceptionAsync(() => server.EndAsync(Ending.Stop));

        // Assert
        using (new AssertionScope())
        {
            failure.Should().BeNull();
            logger.LinesOf(FailureLine).Should().ContainSingle()
                .Which.Exception.Should().BeOfType<AggregateException>()
                .Which.InnerExceptions.Select(static ex => ex.Message).Should().BeEquivalentTo("callback 1", "callback 2");
        }
    }

    [Fact]
    public async Task StopAsync_ShouldStop_WhenTheLoggerThrowsOnTheCallbacksFailure()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.On(FailureLine));
        using var script = new ThrowingCallbackScript(static () => new InvalidOperationException("the script's callback"));
        await using var server = new ServerUnderTest(script, logger);
        using var peer = await server.StartWithAScriptRunningAsync(script);

        // Act
        var failure = await Record.ExceptionAsync(() => server.EndAsync(Ending.Stop));

        // Assert
        using (new AssertionScope())
        {
            failure.Should().BeNull();
            logger.ThrewOn(FailureLine).Should().BeTrue();
            logger.LinesOf("ServerStopped").Should().ContainSingle();
            server.Server.State.Should().Be(AgiServerState.Stopped);
        }
    }

    /// <summary>
    /// No guard hides that the process is out of memory, but the server is stopped by the time the host hears of it. The
    /// loop is held, so an exception that came before the end of the stop would find the server still stopping.
    /// </summary>
    [Theory]
    [InlineData(Ending.Stop)]
    [InlineData(Ending.Disposal)]
    [InlineData(Ending.AwaitUsing)]
    public async Task StopAsync_ShouldLetAnOutOfMemoryErrorThroughOnceItHasStopped_WhenACallbackThrowsIt(Ending ending)
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
#pragma warning disable CA2201, MA0012 // The one failure the stop does not take is raised here on purpose.
        using var script = new ThrowingCallbackScript(static () => new OutOfMemoryException());
#pragma warning restore CA2201, MA0012
        await using var server = new ServerUnderTest(script, logger);
        server.HoldTheSecondAccept();
        using var peer = await server.StartWithAScriptRunningAsync(script);
        await server.LoopHeld.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act
        var stateWhenTold = (AgiServerState?)null;
        var stopping = Record.ExceptionAsync(async () =>
        {
            try
            {
                await server.EndAsync(ending);
            }
            finally
            {
                stateWhenTold = server.Server.State;
            }
        }).AsTask();
        var returnedEarly = await BoundedWait.EndsWithinAsync(stopping, TimeSpan.FromMilliseconds(200));
        server.LetTheLoopGo();
        var failure = await stopping.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Assert
        using (new AssertionScope())
        {
            returnedEarly.Should().BeFalse("the accept loop has not ended yet");
            failure.Should().BeOfType<AggregateException>()
                .Which.Flatten().InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<OutOfMemoryException>();
            stateWhenTold.Should().Be(AgiServerState.Stopped, "the server had stopped before the error left it");
            server.PortReleased.Should().BeTrue();
            logger.LinesOf("ServerStopped").Should().ContainSingle();
        }
    }

    [Fact]
    public async Task StopAsync_ShouldThrowEveryFailureAndLogNone_WhenOneOfTwoScriptsCallbacksRunsOutOfMemory()
    {
        // Arrange
        var logger = new FailingHostLog(HostLoggerFailure.None);
        var calls = 0;
#pragma warning disable CA2201, MA0012 // The one failure the stop does not take is raised here on purpose.
        using var script = new ThrowingCallbackScript(
            () => Interlocked.Increment(ref calls) == 1 ? new OutOfMemoryException() : new InvalidOperationException("the other script's callback"));
#pragma warning restore CA2201, MA0012
        await using var server = new ServerUnderTest(script, logger);
        using var first = await server.StartWithAScriptRunningAsync(script);
        using var second = await server.ConnectAsync(script);

        // Act
        var failure = await Record.ExceptionAsync(() => server.EndAsync(Ending.Stop));

        // Assert
        using (new AssertionScope())
        {
            failure.Should().BeOfType<AggregateException>("the host is told of the out-of-memory error")
                .Which.Flatten().InnerExceptions.Select(static ex => ex.GetType()).Should()
                .BeEquivalentTo([typeof(OutOfMemoryException), typeof(InvalidOperationException)]);
            logger.LinesOf(FailureLine).Should().BeEmpty("the host holds them all");
            server.Server.State.Should().Be(AgiServerState.Stopped);
        }
    }

    /// <summary>A server, the socket it listens on, and a hold on its accept loop. Its disposal ends the server whatever the test found.</summary>
    private sealed class ServerUnderTest : IAsyncDisposable
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _letGo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TcpListener? _listener;
        private Socket? _socket;
        private int _accepts;

        public ServerUnderTest(IMappingStrategy strategy, FailingHostLog logger) =>
            Server = new FastAgiServer(0, strategy, logger.For<FastAgiServer>())
            {
                CreateListener = port =>
                {
                    _listener = new TcpListener(IPAddress.Any, port);
                    _socket = _listener.Server;
                    return _listener;
                },
            };

        public FastAgiServer Server { get; }

        public bool PortReleased => _socket!.SafeHandle.IsClosed;

        /// <summary>Completes when the loop is in the accept that ignores the stop.</summary>
        public Task LoopHeld => _held.Task;

        public void LetTheLoopGo() => _letGo.TrySetResult();

        /// <summary>The first accept is the listener's own. The second ends only when the test says so.</summary>
        public void HoldTheSecondAccept() => Server.AcceptOverride = async ct =>
        {
            if (Interlocked.Increment(ref _accepts) == 1)
                return await _listener!.AcceptTcpClientAsync(ct);

            _held.TrySetResult();
            await _letGo.Task;
            throw new OperationCanceledException(ct);
        };

        public async Task<AgiScriptPeer> StartWithAScriptRunningAsync(ThrowingCallbackScript script)
        {
            await Server.StartAsync(TestContext.Current.CancellationToken);
            return await ConnectAsync(script);
        }

        /// <summary>Connects, and returns once this connection's script has registered its callback.</summary>
        public async Task<AgiScriptPeer> ConnectAsync(ThrowingCallbackScript script)
        {
            var peer = await AgiScriptPeer.ConnectAsync(Server.BoundPort, TestContext.Current.CancellationToken);
            (await script.EnteredAsync(SignalTimeout)).Should().BeTrue("control: the script runs");
            return peer;
        }

        public async Task EndAsync(Ending ending)
        {
            switch (ending)
            {
                case Ending.Stop:
                    await Server.StopAsync(TestContext.Current.CancellationToken);
                    break;
                case Ending.Disposal:
                    await Server.DisposeAsync();
                    break;
                default:
                    await using (Server)
                    {
                        // Leaving the block is the act.
                    }

                    break;
            }
        }

        public async ValueTask DisposeAsync()
        {
            LetTheLoopGo();
            await Record.ExceptionAsync(() => Server.StopAsync().AsTask().WaitAsync(SignalTimeout));
        }
    }

    /// <summary>A script whose callback on the server's token throws, and that ends once the callback has run.</summary>
    private sealed class ThrowingCallbackScript(Func<Exception> failure) : IMappingStrategy, IAgiScript, IDisposable
    {
        private readonly SemaphoreSlim _entered = new(0);

        public Task<bool> EnteredAsync(TimeSpan bound) => _entered.WaitAsync(bound);

        public IAgiScript Resolve(IAgiRequest request) => this;

        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Not disposed before the callback has run: that is what the script waits for.
            await using var registration = cancellationToken.Register(() =>
            {
                ran.TrySetResult();
                throw failure();
            });
            _entered.Release();
            await ran.Task;
        }

        public void Dispose() => _entered.Dispose();
    }
}
