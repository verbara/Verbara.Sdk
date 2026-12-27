using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.Cluster.Postgres.Tests;

/// <summary>
/// Npgsql's own command log, used to count the statements a lock sent and to act between two of them: the driver logs a
/// read as completed on the caller's path, after its last use of the token and before the lock gets the row.
/// </summary>
internal sealed class StatementLog : ILoggerFactory, ILogger
{
    private int _deletesSent;
    private int _readsCompleted;

    /// <summary>Called on the lock's own path when a read has completed, with how many have so far.</summary>
    public Action<int>? ReadCompleted { get; set; }

    public int DeletesSent => Volatile.Read(ref _deletesSent);

    public int ReadsCompleted => Volatile.Read(ref _readsCompleted);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var message = formatter(state, exception);
        if (message.StartsWith("Executing command", StringComparison.Ordinal) && message.Contains("DELETE FROM", StringComparison.Ordinal))
            Interlocked.Increment(ref _deletesSent);
        else if (message.StartsWith("Command execution completed", StringComparison.Ordinal) && message.Contains("SELECT", StringComparison.Ordinal))
        {
            var count = Interlocked.Increment(ref _readsCompleted);
            ReadCompleted?.Invoke(count);
        }
    }

    public bool IsEnabled(LogLevel logLevel) => true;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }
}
