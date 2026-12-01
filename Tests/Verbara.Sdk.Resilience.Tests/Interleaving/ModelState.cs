using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Verbara.Sdk.Resilience.Tests.Interleaving;

/// <summary>
/// One state of the interleaving search, one signed byte per value: the breaker's shared words, the two ghosts the
/// invariants read, the environment's remaining clock ticks and clock faults, and each thread's operation index,
/// step and locals. A value type compared byte for byte, so two states are deduplicated exactly when every value
/// that can influence a later step or check is equal.
/// </summary>
[InlineArray(Size)]
internal struct ModelState
{
    public const int Size = 64;

    private sbyte _element0;
}

/// <summary>The layout of <see cref="ModelState"/>. Slots a model does not use keep their initial value.</summary>
internal static class Slot
{
    // Shared, both models.
    public const int Clock = 0;
    public const int Failures = 1;

    // Shared, today's model: the phase, opening time and probe time words.
    public const int Phase = 2;
    public const int OpenedAt = 3;
    public const int ProbeAt = 4;

    // Shared, the snapshot model: the snapshot counter and the snapshot (phase, opening time, probe time, identity).
    public const int SnapshotCounter = 5;
    public const int Snapshot = 6; // 4 slots: 6..9

    // Ghosts read by the invariants.
    public const int LastProbeReading = 10; // the last probe admission's reading since the last close or counted re-open
    public const int OpeningWriter = 11; // the operation instance that wrote the opening time last (today's model)

    // The environment.
    public const int TicksLeft = 12;
    public const int ThrowsLeft = 13;

    // Threads: ThreadBase + thread * ThreadSize, then the offsets below.
    public const int ThreadBase = 16;
    public const int ThreadSize = 16;
    public const int MaxThreads = 3;

    public const int OperationIndex = 0;
    public const int Step = 1;
    public const int Now = 2; // the clock reading a transition publishes
    public const int Take = 3; // the clock when the slot was taken
    public const int AdmittedAt = 4; // the confirm's clock reading
    public const int FailureCount = 5; // the failure count this failure read
    public const int Wrote = 6; // the opening time this operation wrote
    public const int Now2 = 7; // today's closed-path trip reading
    public const int ModelLocals = 8; // 8 model-specific slots: 8..15

    public static int Thread(int thread) => ThreadBase + (thread * ThreadSize);
}

/// <summary>Values that are not clock readings.</summary>
internal static class Value
{
    /// <summary>The model's "none": no opening time, no probe time.</summary>
    public const sbyte None = -1;

    /// <summary>A local the operation has not set yet.</summary>
    public const sbyte Absent = -2;
}

/// <summary>The three phases, as both models store them.</summary>
internal static class Phase
{
    public const sbyte Closed = 0;
    public const sbyte Open = 1;
    public const sbyte HalfOpen = 2;
}

/// <summary>Compares two <see cref="ModelState"/> values as eight 64-bit words.</summary>
internal sealed class ModelStateComparer : IEqualityComparer<ModelState>
{
    public static readonly ModelStateComparer Instance = new();

    public bool Equals(ModelState x, ModelState y)
    {
        ReadOnlySpan<sbyte> a = x;
        ReadOnlySpan<sbyte> b = y;
        return MemoryMarshal.Cast<sbyte, ulong>(a).SequenceEqual(MemoryMarshal.Cast<sbyte, ulong>(b));
    }

    public int GetHashCode(ModelState obj)
    {
        ReadOnlySpan<sbyte> bytes = obj;
        var words = MemoryMarshal.Cast<sbyte, ulong>(bytes);
        var hash = default(HashCode);
        foreach (var word in words)
            hash.Add(word);
        return hash.ToHashCode();
    }
}
