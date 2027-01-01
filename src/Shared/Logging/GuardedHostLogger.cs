using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.Shared.Logging;

/// <summary>
/// The host's logger as a server holds it: what the host's logger throws costs the line it was asked for, and never
/// reaches the server's own work.
/// </summary>
/// <remarks>
/// It stands in the logger's place, so no line a server writes, or that a session or channel it hands the logger to
/// writes, can be left unguarded. A lost line is not reported: there is nowhere left to report it.
/// An <see cref="OutOfMemoryException"/> thrown as such is not caught. One raised inside a log provider arrives wrapped by the
/// logging library in an <see cref="AggregateException"/>, and costs the line. The file is compiled into each package whose
/// servers use it.
/// </remarks>
internal sealed class GuardedHostLogger : ILogger
{
    private readonly ILogger _inner;

    /// <summary>Guards <paramref name="inner"/>, which must be there: a missing logger fails here, never as lost lines.</summary>
    public GuardedHostLogger(ILogger inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    /// <summary>The host logger's scope, or none when it fails to begin one.</summary>
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        try
        {
            return _inner.BeginScope(state);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>Whether the host's logger takes the level; not when it fails to say.</summary>
    public bool IsEnabled(LogLevel logLevel)
    {
        try
        {
            return _inner.IsEnabled(logLevel);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try
        {
            _inner.Log(logLevel, eventId, state, exception, formatter);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The host's logger failed: the line is lost, and the server goes on.
        }
    }
}
