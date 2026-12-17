using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Enums;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Verbara.Sdk.Agi.Tests.Server;

[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class FastAgiServerStateTests : IAsyncLifetime
{
    private FastAgiServer? _sut;

    /// <summary>Bound on the class cleanup, so a hang there fails the test instead of stalling the lane.</summary>
    private static readonly TimeSpan CleanupBound = TimeSpan.FromSeconds(30);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => new(ReleaseAsync().WaitAsync(CleanupBound));

    private async Task ReleaseAsync()
    {
        if (_sut is not null)
            await _sut.DisposeAsync();
    }

    [Fact]
    public void NewServer_ShouldHaveStoppedState()
    {
        var strategy = Substitute.For<IMappingStrategy>();
        _sut = new FastAgiServer(0, strategy, NullLogger<FastAgiServer>.Instance);

        _sut.State.Should().Be(AgiServerState.Stopped);
    }

    [Fact]
    public async Task StartAsync_ShouldTransitionToListening()
    {
        var strategy = Substitute.For<IMappingStrategy>();
        _sut = new FastAgiServer(0, strategy, NullLogger<FastAgiServer>.Instance);

        await _sut.StartAsync(TestContext.Current.CancellationToken);

        _sut.State.Should().Be(AgiServerState.Listening);

        await _sut.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StopAsync_ShouldTransitionToStopped()
    {
        var strategy = Substitute.For<IMappingStrategy>();
        _sut = new FastAgiServer(0, strategy, NullLogger<FastAgiServer>.Instance);

        await _sut.StartAsync(TestContext.Current.CancellationToken);
        await _sut.StopAsync(TestContext.Current.CancellationToken);

        _sut.State.Should().Be(AgiServerState.Stopped);
    }

    [Theory]
    [InlineData("StopAsync")]
    [InlineData("DisposeAsync")]
    public async Task Stop_ShouldNotThrow_WhenTheServerIsAlreadyDisposed(string stop)
    {
        _sut = new FastAgiServer(0, Substitute.For<IMappingStrategy>(), NullLogger<FastAgiServer>.Instance);
        await _sut.StartAsync(TestContext.Current.CancellationToken);
        await _sut.DisposeAsync();

        var again = async () =>
        {
            if (stop == "StopAsync")
                await _sut.StopAsync(TestContext.Current.CancellationToken);
            else
                await _sut.DisposeAsync();
        };

        await again.Should().NotThrowAsync("a server already disposed has nothing left to stop");
        _sut.State.Should().Be(AgiServerState.Stopped);
    }

    /// <summary>
    /// A disposal that has read the server as running goes on to stop it, while another one ends. Nothing public reaches
    /// between those two steps, so the row repeats the race: several disposals leave one gate together, many times.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_ShouldNotThrow_WhenDisposalsOverlap()
    {
        const int Rounds = 300;
        const int Disposals = 4;
        var failures = new List<Exception>();
        for (var round = 0; round < Rounds; round++)
        {
            var server = new FastAgiServer(0, Substitute.For<IMappingStrategy>(), NullLogger<FastAgiServer>.Instance);
            await server.StartAsync(TestContext.Current.CancellationToken);
            using var gate = new Barrier(Disposals);

            var disposals = Enumerable.Range(0, Disposals).Select(_ => Task.Run(async () =>
            {
                gate.SignalAndWait(CleanupBound, TestContext.Current.CancellationToken);
                await server.DisposeAsync();
            })).ToArray();
            await Record.ExceptionAsync(() => Task.WhenAll(disposals).WaitAsync(CleanupBound, TestContext.Current.CancellationToken));

            failures.AddRange(disposals.Where(d => d.Exception is not null).Select(d => d.Exception!.InnerException!));
            disposals.Should().OnlyContain(d => d.IsCompleted, "no disposal waits for another for good");
        }

        failures.Should().BeEmpty("each disposal finds the server's own token usable or already released");
    }

    /// <summary>
    /// The log line "Server started" is written when the server already listens and its start has not ended, so a disposal
    /// made from the logger falls in between by construction.
    /// </summary>
    [Fact]
    public async Task StartAsync_ShouldThrowObjectDisposed_WhenTheServerIsDisposedBeforeTheStartEnds()
    {
        var logger = new StartedLogger();
        _sut = new FastAgiServer(0, Substitute.For<IMappingStrategy>(), logger);
        logger.OnStarted = () => _sut.DisposeAsync().AsTask().WaitAsync(CleanupBound).GetAwaiter().GetResult();

        var starting = async () => await _sut.StartAsync();

        await starting.Should().ThrowExactlyAsync<ObjectDisposedException>("the server was disposed under its start");
        _sut.State.Should().Be(AgiServerState.Stopped);
    }

    [Fact]
    public async Task StartAsync_ShouldThrow_WhenFaulted()
    {
        // Use a port that is already in use to force a Faulted state
        using var blocker = new TcpListener(IPAddress.Any, 0);
        blocker.Start();
        var blockedPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        var strategy = Substitute.For<IMappingStrategy>();
        _sut = new FastAgiServer(blockedPort, strategy, NullLogger<FastAgiServer>.Instance);

        // First start attempt should fault because port is in use
        var firstStart = async () => await _sut.StartAsync();
        await firstStart.Should().ThrowAsync<SocketException>();

        _sut.State.Should().Be(AgiServerState.Faulted);

        // Second start attempt should throw InvalidOperationException
        var secondStart = async () => await _sut.StartAsync();
        await secondStart.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Faulted*");
    }

    /// <summary>Runs an action, once, from the server's first Information line, which is "Server started".</summary>
    private sealed class StartedLogger : ILogger<FastAgiServer>
    {
        public Action? OnStarted { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Information)
                return;

            var action = OnStarted;
            OnStarted = null;
            action?.Invoke();
        }
    }
}
