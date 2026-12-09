using System.Net;
using System.Text;
using FluentAssertions;
using Verbara.Sdk.VoiceAi.Internal;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Tests.Internal;

/// <summary>
/// A body longer than the excerpt limit that holds nothing but blanks (spaces or control characters, which the
/// excerpt flattens to spaces) leaves nothing after the trim: the message reports no body instead of a lone
/// ellipsis.
/// </summary>
public sealed class ProviderHttpStatusBlankExcerptTests
{
    [Theory]
    [InlineData(' ')]
    [InlineData('\n')]
    [InlineData('\t')]
    [InlineData('\0')]
    public void Excerpt_ShouldBeNull_WhenALongBodyIsOnlyBlanks(char blank)
    {
        var body = new string(blank, ProviderHttpStatus.BodyExcerptLimit + 10);

        ProviderHttpStatus.Excerpt(body, credential: null).Should().BeNull(
            "nothing is left after the trim, so there is no excerpt, not an ellipsis with nothing before it");
    }

    [Fact]
    public async Task EnsureSuccessAsync_ShouldReportNoBody_WhenALongBodyIsOnlyBlanks()
    {
        using var reply = new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent(new string(' ', ProviderHttpStatus.BodyExcerptLimit + 10), Encoding.UTF8),
        };

        var act = async () => await ProviderHttpStatus.EnsureSuccessAsync(
            "TestProvider", reply, credential: null, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which.Message
            .Should().Be("TestProvider answered the request with HTTP 502 and no body.");
    }
}
