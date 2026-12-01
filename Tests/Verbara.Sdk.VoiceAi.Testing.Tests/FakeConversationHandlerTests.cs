using FluentAssertions;

namespace Verbara.Sdk.VoiceAi.Testing.Tests;

public class FakeConversationHandlerTests
{
    [Fact]
    public async Task HandleAsync_ShouldReturnConfiguredResponse()
    {
        var fake = new FakeConversationHandler().WithResponse("respuesta");
        var ctx = new ConversationContext { ChannelId = Guid.NewGuid() };
        var result = await fake.HandleAsync("hola", ctx, TestContext.Current.CancellationToken);
        result.Should().Be("respuesta");
    }

    [Fact]
    public async Task HandleAsync_ShouldCycleResponses()
    {
        var fake = new FakeConversationHandler().WithResponses(["uno", "dos"]);
        var ctx = new ConversationContext { ChannelId = Guid.NewGuid() };
        var r1 = await fake.HandleAsync("a", ctx, TestContext.Current.CancellationToken);
        var r2 = await fake.HandleAsync("b", ctx, TestContext.Current.CancellationToken);
        var r3 = await fake.HandleAsync("c", ctx, TestContext.Current.CancellationToken);
        r1.Should().Be("uno");
        r2.Should().Be("dos");
        r3.Should().Be("uno"); // cycles
    }

    [Fact]
    public async Task HandleAsync_ShouldTrackReceivedTranscripts()
    {
        var fake = new FakeConversationHandler().WithResponse("ok");
        var ctx = new ConversationContext { ChannelId = Guid.NewGuid() };
        await fake.HandleAsync("transcript1", ctx, TestContext.Current.CancellationToken);
        await fake.HandleAsync("transcript2", ctx, TestContext.Current.CancellationToken);
        fake.ReceivedTranscripts.Should().Equal("transcript1", "transcript2");
    }
}
