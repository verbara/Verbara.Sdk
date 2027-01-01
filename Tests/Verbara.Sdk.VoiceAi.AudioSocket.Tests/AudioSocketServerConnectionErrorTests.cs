using System.Collections.Concurrent;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// A connection that fails unexpectedly after its session's read loop has started is reported once, as the connection
/// error it is, and its session ends through the session's own ending: the read loop does not report the close as a
/// second, transport failure.
/// </summary>
/// <remarks>
/// The failing step is the server's clock throwing when the server arms the session's unserved deadline, which it does
/// once the read loop runs and every subscriber has returned: one subscriber keeps the session, so the server gets there.
/// "The session has ended" is its registry entry being released, which the session does
/// after its read loop has logged whatever it logs, so the assertions read a settled log. Closing a socket under a
/// pending read on Linux completes that read either as an aborted read or as an end of stream, about half each, so the
/// test serves <see cref="Connections"/> connections in turn: a server that closes the client under its session fails
/// at least one of them unless every close lands as an end of stream.
/// </remarks>
public sealed class AudioSocketServerConnectionErrorTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    private const int Connections = 20;

    [Fact]
    public async Task HandleConnectionAsync_ShouldReportOnlyTheConnectionError_WhenAStepAfterTheReadLoopStartsThrows()
    {
        // Arrange
        var logger = new ConnectionErrorLogger();
        var unservedTimeout = TimeSpan.FromHours(1);
        await using var server = new AudioSocketServer(
            new AudioSocketOptions { ListenAddress = "127.0.0.1", Port = 0, UnservedSessionTimeout = unservedTimeout },
            logger,
            new ThrowingOnTimerClock(unservedTimeout));
        server.OnSessionStarted += static _ => ValueTask.CompletedTask;
        await server.StartAsync(CancellationToken.None);
        var peers = new List<AudioSocketClient>();

        try
        {
            // Act — one connection at a time, each fully ended before the next
            for (var i = 1; i <= Connections; i++)
            {
                peers.Add(await AudioSocketPeer.ConnectAsync(server, Guid.NewGuid(), TestContext.Current.CancellationToken));
                var served = i;
                await WaitUntilAsync(() => logger.ConnectionErrors == served && server.ActiveSessionCount == 0);
            }
        }
        finally
        {
            foreach (var peer in peers)
                await peer.DisposeAsync();
        }

        // Assert
        using var scope = new AssertionScope();
        logger.Entries.Where(e => e.Level >= LogLevel.Warning).Should().HaveCount(Connections,
                "each connection's failure is reported once, as a connection error")
            .And.OnlyContain(e => e.EventName == "HandleConnectionError");
        logger.Entries.Should().NotContain(e => e.EventName == "ReadLoopEnded",
            "the server ended each session itself, so its read loop met that ending, not a broken transport");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + SignalTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The connection was not ended in time.");
            // fence-allow: LOOP-DRIVER — polls for the session's release, which the server exposes only as ActiveSessionCount; the deadline above bounds it and the condition, not the pace, decides
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private sealed record Entry(LogLevel Level, string? EventName, Exception? Exception);

    /// <summary>The system clock, except that it throws when a timer due after <paramref name="failing"/> is created.</summary>
    private sealed class ThrowingOnTimerClock(TimeSpan failing) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == failing)
                throw new InvalidOperationException("the clock failed on the unserved deadline");

            // thread-allow: RUNTIME-DISPATCH — every other timer is the default provider's, by contract
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>Records every entry and counts the connection errors.</summary>
    private sealed class ConnectionErrorLogger : ILogger<AudioSocketServer>
    {
        private readonly ConcurrentQueue<Entry> _entries = new();
        private int _connectionErrors;

        public IReadOnlyCollection<Entry> Entries => _entries.ToArray();

        public int ConnectionErrors => Volatile.Read(ref _connectionErrors);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue(new Entry(logLevel, eventId.Name, exception));
            if (eventId.Name == "HandleConnectionError")
                Interlocked.Increment(ref _connectionErrors);
        }
    }
}
