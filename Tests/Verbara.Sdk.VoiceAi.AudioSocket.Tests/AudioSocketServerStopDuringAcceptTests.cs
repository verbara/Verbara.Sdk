using System.Collections.Concurrent;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// A stop that lands between the accept loop's check that the server is not stopping and its next accept
/// is the server's own stop, not an accept failure: the accept that then fails on the released listener
/// is not logged as <c>AcceptError</c>, and the loop ends.
/// </summary>
/// <remarks>
/// The window is laid down, not raced. <see cref="AudioSocketServer.BeforeAccept"/> runs on the loop after
/// its check and before its accept, and the test runs the server's real stop inside it, so the real
/// listener is released before the real accept is attempted. Every wait is bounded by
/// <see cref="SignalTimeout"/>, whose expiry is a failure, never a pace.
/// </remarks>
public sealed class AudioSocketServerStopDuringAcceptTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AcceptLoop_ShouldEndWithoutLoggingAnAcceptError_WhenTheStopRunsBetweenItsCheckAndItsAccept()
    {
        // Arrange
        var logger = new LevelCapture();
        await using var server = new AudioSocketServer(
            new AudioSocketOptions { ListenAddress = "127.0.0.1", Port = 0 },
            logger);
        var windows = 0;
        server.BeforeAccept = () =>
        {
            if (Interlocked.Increment(ref windows) == 1)
                server.StopAsync(CancellationToken.None).WaitAsync(SignalTimeout).GetAwaiter().GetResult();
        };

        // Act
        await server.StartAsync(CancellationToken.None);
        var loop = server.AcceptLoop;
        loop.Should().NotBeNull("the start bound the listener and handed off its accept loop");
        await loop!.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Assert
        using (new AssertionScope())
        {
            Volatile.Read(ref windows).Should().Be(1, "the loop ends after the stop and reaches its accept no more");
            loop.Status.Should().Be(TaskStatus.RanToCompletion);
            logger.Entries.Select(e => e.EventName).Should().Contain(
                "ServerStopped", "the stop ran inside the window, before the accept");
            logger.Entries.Should().NotContain(
                e => e.EventName == "AcceptError",
                "an accept that fails because the server's own stop released the listener is the stop");
            logger.Entries.Should().NotContain(
                e => e.Level >= LogLevel.Warning,
                "a stop is not a failure, so nothing is reported at Warning or above");
        }
    }

    private sealed record LogEntry(string? EventName, LogLevel Level, string? Exception);

    /// <summary>Records the event name, level and exception type of every entry the server writes.</summary>
    private sealed class LevelCapture : ILogger<AudioSocketServer>
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries => [.. _entries];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue(new LogEntry(eventId.Name, logLevel, exception?.GetType().Name));
    }
}
