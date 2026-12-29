namespace Verbara.Sdk.TestInfrastructure.Ami;

/// <summary>Numbers every message as it arrives, on every session that shares it, so their order can be compared.</summary>
public sealed class RawAmiArrivalOrder
{
    private long _last;

    /// <summary>The next number.</summary>
    public long Next() => Interlocked.Increment(ref _last);
}
