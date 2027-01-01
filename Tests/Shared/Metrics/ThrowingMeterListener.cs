using System.Diagnostics.Metrics;
using Xunit;

namespace Verbara.Sdk.Tests.Shared.Metrics;

/// <summary>
/// A host's metric listener that throws: on a measurement of one instrument, on that instrument's publication, or when it
/// is told the instrument is gone. What it throws is an <see cref="ArithmeticException"/>, a type no catch in the servers
/// names, or what the test gives it.
/// </summary>
/// <remarks>
/// It acts only on what the test that created it caused, told by the test's execution context, which a server's loops and
/// handlers inherit from the start the test called. It matches the instrument by its meter's name and its own, the public
/// contract. The instruments are process-wide, so a test that uses it runs in its project's metrics collection.
/// </remarks>
internal sealed class ThrowingMeterListener : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly string? _owner = TestContext.Current.Test?.UniqueID;
    private readonly Func<Exception> _failure;
    private int _hits;
    private bool _disposing;

    private ThrowingMeterListener(Func<Exception>? failure) =>
        _failure = failure ?? (static () => new ArithmeticException("The host's metric listener fails."));

    /// <summary>The one failure the servers' guards let through, for a test of that.</summary>
#pragma warning disable CA2201, MA0012 // Raised here on purpose: only the runtime throws it otherwise.
    public static Exception OutOfMemory() => new OutOfMemoryException("The host's metric listener ran out of memory.");
#pragma warning restore CA2201, MA0012

    /// <summary>How many times the listener was told, and threw unless its limit was reached.</summary>
    public int Hits => Volatile.Read(ref _hits);

    /// <summary>Throws on the first <paramref name="times"/> measurements of the instrument; on every one by default.</summary>
    public static ThrowingMeterListener OnMeasurement(string meterName, string instrumentName, int times = int.MaxValue, Func<Exception>? failure = null)
    {
        var created = new ThrowingMeterListener(failure);
        created._listener.InstrumentPublished = (instrument, listener) =>
        {
            if (Matches(instrument, meterName, instrumentName))
                listener.EnableMeasurementEvents(instrument);
        };
        created._listener.SetMeasurementEventCallback<long>((_, _, _, _) => created.ThrowIfOwn(times));
        created._listener.SetMeasurementEventCallback<double>((_, _, _, _) => created.ThrowIfOwn(times));
        created._listener.Start();
        return created;
    }

    /// <summary>Throws when the instrument is published. One that existed before this listener does not count.</summary>
    public static ThrowingMeterListener OnPublication(string meterName, string instrumentName, Func<Exception>? failure = null)
    {
        var created = new ThrowingMeterListener(failure);
        var started = false;
        created._listener.InstrumentPublished = (instrument, _) =>
        {
            if (Volatile.Read(ref started) && Matches(instrument, meterName, instrumentName))
                created.ThrowIfOwn(int.MaxValue);
        };
        created._listener.Start();
        Volatile.Write(ref started, true);
        return created;
    }

    /// <summary>
    /// Throws when it is told the instrument's measurements are over, as it is when the instrument's meter is disposed.
    /// </summary>
    public static ThrowingMeterListener OnCompletion(string meterName, string instrumentName, Func<Exception>? failure = null)
    {
        var created = new ThrowingMeterListener(failure);
        created._listener.InstrumentPublished = (instrument, listener) =>
        {
            if (Matches(instrument, meterName, instrumentName))
                listener.EnableMeasurementEvents(instrument);
        };
        created._listener.MeasurementsCompleted = (_, _) =>
        {
            // The listener's own disposal ends its measurements too: that one is the test's.
            if (!Volatile.Read(ref created._disposing))
                created.ThrowIfOwn(int.MaxValue);
        };
        created._listener.Start();
        return created;
    }

    public void Dispose()
    {
        Volatile.Write(ref _disposing, true);
        _listener.Dispose();
    }

    private static bool Matches(Instrument instrument, string meterName, string instrumentName) =>
        string.Equals(instrument.Meter.Name, meterName, StringComparison.Ordinal)
        && string.Equals(instrument.Name, instrumentName, StringComparison.Ordinal);

    private void ThrowIfOwn(int times)
    {
        if (!string.Equals(TestContext.Current.Test?.UniqueID, _owner, StringComparison.Ordinal))
            return;

        if (Interlocked.Increment(ref _hits) <= times)
            throw _failure();
    }
}
