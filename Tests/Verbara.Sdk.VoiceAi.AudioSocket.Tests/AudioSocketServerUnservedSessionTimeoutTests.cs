using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// Which <see cref="AudioSocketOptions.UnservedSessionTimeout"/> the server accepts: more than zero and at most
/// 4 294 967 294 ms, or <see cref="Timeout.InfiniteTimeSpan"/>; any other value is refused at construction.
/// </summary>
public sealed class AudioSocketServerUnservedSessionTimeoutTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;

    /// <summary>The longest due time a timer on a <see cref="TimeProvider"/> accepts, in milliseconds.</summary>
    private const long LongestArmableMs = 4_294_967_294L;

    [Theory]
    [InlineData(0L)]
    [InlineData(-5_000L * Ms)]
    [InlineData((LongestArmableMs + 1) * Ms)]
    [InlineData(long.MaxValue)]
    public void Constructor_ShouldThrowNamingUnservedSessionTimeout_WhenTheValueCannotBoundTheWait(long ticks)
    {
        var options = new AudioSocketOptions
        {
            ListenAddress = "127.0.0.1",
            Port = 0,
            UnservedSessionTimeout = TimeSpan.FromTicks(ticks),
        };

        var construct = () => new AudioSocketServer(options, NullLogger<AudioSocketServer>.Instance);

        construct.Should().Throw<ArgumentOutOfRangeException>(
            $"an UnservedSessionTimeout of {TimeSpan.FromTicks(ticks)} cannot bound the wait")
            .Which.ParamName.Should().Be(nameof(AudioSocketOptions.UnservedSessionTimeout));
    }

    [Theory]
    [InlineData(200L * Ms)]
    [InlineData(60_000L * Ms)]
    [InlineData(LongestArmableMs * Ms)]
    [InlineData(-1L * Ms)]
    public async Task Constructor_ShouldAccept_WhenTheValueCanBoundTheWaitOrIsInfinite(long ticks)
    {
        // -1 ms is Timeout.InfiniteTimeSpan: no deadline
        var options = new AudioSocketOptions
        {
            ListenAddress = "127.0.0.1",
            Port = 0,
            UnservedSessionTimeout = TimeSpan.FromTicks(ticks),
        };

        var construct = () => new AudioSocketServer(options, NullLogger<AudioSocketServer>.Instance);

        await using var server = construct.Should().NotThrow().Which;
    }
}
