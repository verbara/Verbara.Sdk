using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Sdk.Ari.Audio;

namespace Verbara.Sdk.Ari.Tests.Audio;

/// <summary>
/// Which <see cref="AudioServerOptions.UnservedStreamTimeout"/> the ARI AudioSocket server starts with: more than
/// zero and no longer than a timer can be armed for, or <see cref="Timeout.InfiniteTimeSpan"/>; any other value is
/// refused by <see cref="AudioSocketServer.StartAsync"/>, which then binds nothing.
/// </summary>
public sealed class AudioSocketServerUnservedStreamTimeoutTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;

    [Theory]
    [InlineData(0L)]
    [InlineData(-5_000L * Ms)]
    [InlineData((4_294_967_294L + 1) * Ms)]
    [InlineData(long.MaxValue)]
    public async Task StartAsync_ShouldThrowNamingUnservedStreamTimeoutAndBindNothing_WhenTheValueCannotBoundTheWait(long ticks)
    {
        var options = new AudioServerOptions
        {
            ListenAddress = "127.0.0.1",
            AudioSocketPort = 0,
            UnservedStreamTimeout = TimeSpan.FromTicks(ticks),
        };
        await using var server = new AudioSocketServer(options, NullLogger<AudioSocketServer>.Instance);

        var start = async () => await server.StartAsync(TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            (await start.Should().ThrowAsync<ArgumentOutOfRangeException>(
                $"an UnservedStreamTimeout of {TimeSpan.FromTicks(ticks)} cannot bound the wait"))
                .Which.ParamName.Should().Be(nameof(AudioServerOptions.UnservedStreamTimeout));
            server.IsRunning.Should().BeFalse("a start refused for its options binds nothing");
        }
    }

    [Theory]
    [InlineData(200L * Ms)]
    [InlineData(30_000L * Ms)]
    [InlineData(4_294_967_294L * Ms)]
    [InlineData(-1L * Ms)]
    public async Task StartAsync_ShouldStart_WhenTheValueCanBoundTheWaitOrIsInfinite(long ticks)
    {
        // -1 ms is Timeout.InfiniteTimeSpan: no deadline
        var options = new AudioServerOptions
        {
            ListenAddress = "127.0.0.1",
            AudioSocketPort = 0,
            UnservedStreamTimeout = TimeSpan.FromTicks(ticks),
        };
        await using var server = new AudioSocketServer(options, NullLogger<AudioSocketServer>.Instance);

        await server.StartAsync(TestContext.Current.CancellationToken);

        server.IsRunning.Should().BeTrue();
    }
}
