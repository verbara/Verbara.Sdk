using System.Diagnostics.Metrics;
using Xunit;

namespace Verbara.Sdk.Tests.Shared.Metrics;

/// <summary>
/// A host's metric listener that throws: on a measurement of one instrument, or on that instrument's publication. What it
/// throws is an <see cref="ArithmeticException"/>, a type no catch in the servers names.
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
    private int _hits;

    private ThrowingMeterListener()
    {
    }

    /// <summary>How many times the listener was told, and threw unless its limit was reached.</summary>
    public int Hits => Volatile.Read(ref _hits);

    /// <summary>Throws on the first <paramref name="times"/> measurements of the instrument; on every one by default.</summary>
    public static ThrowingMeterListener OnMeasurement(string meterName, string instrumentName, int times = int.MaxValue)
    {
        var created = new ThrowingMeterListener();
        created._listener.InstrumentPublished = (instrument, listener) =>
        {
            if (Matches(instrument, meterName, instrumentName))
                listener.EnableMeasurementEvents(instrument);
        };
        created._listener.SetMeasurementEventCallback<long>((_, _, _, _) => created.ThrowIfOwn(times));
        created._listener.Start();
        return created;
    }

    /// <summary>Throws when the instrument is published. One that existed before this listener does not count.</summary>
    public static ThrowingMeterListener OnPublication(string meterName, string instrumentName)
    {
        var created = new ThrowingMeterListener();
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

    public void Dispose() => _listener.Dispose();

    private static bool Matches(Instrument instrument, string meterName, string instrumentName) =>
        string.Equals(instrument.Meter.Name, meterName, StringComparison.Ordinal)
        && string.Equals(instrument.Name, instrumentName, StringComparison.Ordinal);

    private void ThrowIfOwn(int times)
    {
        if (!string.Equals(TestContext.Current.Test?.UniqueID, _owner, StringComparison.Ordinal))
            return;

        if (Interlocked.Increment(ref _hits) <= times)
            throw new ArithmeticException("The host's metric listener fails.");
    }
}
