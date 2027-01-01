using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.Tests.Shared.Logging;

/// <summary>Which of its lines a <see cref="FailingHostLog"/> fails to write.</summary>
internal sealed class HostLoggerFailure
{
    private readonly Func<int, string?, bool> _fails;

    private HostLoggerFailure(Func<int, string?, bool> fails) => _fails = fails;

    /// <summary>No line fails: a control.</summary>
    public static HostLoggerFailure None { get; } = new(static (_, _) => false);

    /// <summary>Every line fails, from the first.</summary>
    public static HostLoggerFailure EveryLine { get; } = new(static (_, _) => true);

    /// <summary>
    /// Every line but the first fails. For a line written after the start has returned: the first line is then the start's, so
    /// the server starts whatever its start does with a logger that throws. A FastAGI server's loop can write before that line.
    /// </summary>
    public static HostLoggerFailure EveryLineAfterTheFirst { get; } = new(static (ordinal, _) => ordinal > 1);

    /// <summary>Only the lines of one event fail, by the event's name.</summary>
    public static HostLoggerFailure On(string eventName) =>
        new((_, name) => string.Equals(name, eventName, StringComparison.Ordinal));

    public bool Fails(int ordinal, string? eventName) => _fails(ordinal, eventName);
}

/// <summary>One line a <see cref="FailingHostLog"/> was asked to write, and whether it failed to.</summary>
internal sealed record HostLogLine(LogLevel Level, string? EventName, string Message, Exception? Exception, bool Failed);

/// <summary>
/// A host's logger whose sink fails: it records the line it is asked for, then throws what
/// <c>Microsoft.Extensions.Logging</c> throws when a provider does, an <see cref="AggregateException"/> around the
/// provider's own failure.
/// </summary>
/// <remarks>
/// Which lines fail is fixed when the logger is built, before the server that uses it starts: a server may run its accept
/// loop inside its start, so a failure armed once the start has returned could come after the line it is meant for.
/// </remarks>
internal sealed class FailingHostLog(HostLoggerFailure failure)
{
    private readonly ConcurrentQueue<HostLogLine> _lines = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _asked = new(StringComparer.Ordinal);
    private int _ordinal;

    /// <summary>The lines of one event the logger was asked for so far, the failed ones included.</summary>
    public IReadOnlyList<HostLogLine> LinesOf(string eventName) =>
        [.. _lines.Where(line => string.Equals(line.EventName, eventName, StringComparison.Ordinal))];

    /// <summary>Completes when the logger is first asked for a line of this event, also one it fails. The caller bounds the wait.</summary>
    public Task AskedForAsync(string eventName) => Asked(eventName).Task;

    /// <summary>Whether the logger threw on a line of this event.</summary>
    public bool ThrewOn(string eventName) => LinesOf(eventName).Any(static line => line.Failed);

    /// <summary>The logger a server is given.</summary>
    public ILogger<T> For<T>() => new Logger<T>(this);

    private TaskCompletionSource Asked(string eventName) =>
        _asked.GetOrAdd(eventName, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private void Write(LogLevel level, string? eventName, string message, Exception? exception)
    {
        var fails = failure.Fails(Interlocked.Increment(ref _ordinal), eventName);
        _lines.Enqueue(new HostLogLine(level, eventName, message, exception, fails));
        Asked(eventName ?? "").TrySetResult();
        if (fails)
            throw new AggregateException("An error occurred while writing to logger(s).", new IOException("No space left on device"));
    }

    private sealed class Logger<T>(FailingHostLog log) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            log.Write(logLevel, eventId.Name, formatter(state, exception), exception);
        }
    }
}
