using Verbara.Sdk.VoiceAi.AudioSocket.DependencyInjection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests.DependencyInjection;

public sealed class AudioSocketServiceCollectionExtensionsTests
{
    [Fact]
    public void AddAudioSocketServer_ShouldRegister_AudioSocketOptionsAndHostedService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAudioSocketServer(opts => opts.Port = 9093);

        var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<AudioSocketOptions>();
        options.Port.Should().Be(9093);

        var hostedServices = provider.GetServices<IHostedService>();
        hostedServices.Should().ContainSingle(s => s is AudioSocketServer);
    }

    [Theory]
    [InlineData(5_000L)]
    [InlineData(-1L)]
    public async Task AddAudioSocketServer_ShouldDeliverUnservedSessionTimeout_WhenSetInTheCallback(long milliseconds)
    {
        // The package binds no configuration section: its options reach the server through this callback only.
        // -1 ms is Timeout.InfiniteTimeSpan.
        var expected = TimeSpan.FromMilliseconds(milliseconds);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAudioSocketServer(opts => opts.UnservedSessionTimeout = expected);

        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<AudioSocketOptions>().UnservedSessionTimeout.Should().Be(expected);
        provider.GetRequiredService<AudioSocketServer>().Should().NotBeNull("the server accepts the delivered value");
    }
}
