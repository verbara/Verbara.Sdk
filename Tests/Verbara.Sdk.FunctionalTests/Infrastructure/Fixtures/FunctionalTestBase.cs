namespace Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;

using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using Microsoft.Extensions.Logging;

public abstract class FunctionalTestBase : IAsyncLifetime
{
    protected LogCapture LogCapture { get; } = new();
    protected MetricsCapture MetricsCapture { get; }
    protected ILoggerFactory LoggerFactory { get; }

    protected FunctionalTestBase(params string[] meterNames)
    {
        MetricsCapture = new MetricsCapture(meterNames);
        LoggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(b =>
            b.AddProvider(LogCapture).SetMinimumLevel(LogLevel.Debug));
    }

    public virtual ValueTask InitializeAsync() => ValueTask.CompletedTask;

    // xunit v3 calls only DisposeAsync on a test class that is both IAsyncLifetime (an IAsyncDisposable there) and
    // IDisposable, so the captures are released here rather than in a Dispose that would never run.
    public virtual ValueTask DisposeAsync()
    {
        MetricsCapture.Dispose();
        LoggerFactory.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
