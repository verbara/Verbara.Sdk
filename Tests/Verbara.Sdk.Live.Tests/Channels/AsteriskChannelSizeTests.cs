using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Live.Channels;

namespace Verbara.Sdk.Live.Tests.Channels;

/// <summary>
/// The size of the channel object, which the table allocates once for every channel it admits. Its fields fill the
/// object to the last byte, so one more field of any size moves it to the next 8-byte size and costs every channel of
/// every call 8 bytes; this reading fails at that field, before any benchmark run sees it.
/// </summary>
/// <remarks>
/// The size is read with the per-thread allocation counter: a new channel allocates itself, its lock and its empty
/// step history, and the lock and the history are read alone and taken off. Each instance is kept in a static field
/// of its type, so it escapes and no JIT tier allocates it on the stack.
/// </remarks>
public sealed class AsteriskChannelSizeTests
{
    // The channel object alone: the header and method table (16 bytes) and its fields, which end at byte 208 exactly.
    private const long ChannelBytes = 208;

    private static AsteriskChannel? s_channel;
    private static Lock? s_lock;
    private static object? s_history;

    [Fact]
    public void NewAsteriskChannel_ShouldAllocateExactlyTheFrozenSize_WhenTheTableAdmitsAChannel()
    {
        var withParts = AllocationReadings.Measure(static () => s_channel = new AsteriskChannel());
        var lockAlone = AllocationReadings.Measure(static () => s_lock = new Lock());
        var historyAlone = AllocationReadings.Measure(static () => s_history = new List<ExtensionHistoryEntry>());

        using var scope = new AssertionScope();
        lockAlone.Should().BePositive("premise: the channel's lock is an object of its own");
        historyAlone.Should().BePositive("premise: the channel's step history is a list of its own");
        s_history.Should().BeOfType<List<ExtensionHistoryEntry>>("premise: the history read alone is the list a channel holds");
        s_channel!.ExtensionHistory.Should().BeEmpty("premise: a new channel's step history is empty");
        (withParts - lockAlone - historyAlone).Should().Be(ChannelBytes,
            "a field more of any size moves the channel to the next 8-byte size, paid by every channel of every call");
    }
}
