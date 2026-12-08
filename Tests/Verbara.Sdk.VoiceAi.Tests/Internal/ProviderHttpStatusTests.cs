using System.Net;
using System.Text;
using FluentAssertions;
using Verbara.Sdk.VoiceAi.Internal;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Tests.Internal;

/// <summary>
/// The status rule the six request/response speech providers share: a non-2xx reply is a
/// <see cref="SpeechProviderFailureException"/> with <see cref="SpeechProviderFailureSignal.HttpStatus"/>,
/// and what of the body reaches the message.
/// </summary>
/// <remarks>
/// Tested here as well as through each provider because the provider test projects do not
/// instrument this assembly, and because what goes into the message (bounded, one line, the
/// credential masked) is decided once for all six.
/// </remarks>
public sealed class ProviderHttpStatusTests
{
    private const string Provider = "TestProvider";
    private const string Credential = "sk-test-credential-0123456789";

    private static HttpResponseMessage Reply(HttpStatusCode status, string? body = null) =>
        new(status) { Content = body is null ? new ByteArrayContent([]) : new StringContent(body, Encoding.UTF8) };

    private static async Task<SpeechProviderFailureException> FailureFor(
        HttpResponseMessage reply, string? credential = Credential)
    {
        var act = async () => await ProviderHttpStatus.EnsureSuccessAsync(
            Provider, reply, credential, TestContext.Current.CancellationToken);
        return (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData((HttpStatusCode)299)]
    public async Task EnsureSuccessAsync_ShouldReturn_WhenTheStatusIsSuccess(HttpStatusCode status)
    {
        using var reply = Reply(status, "audio");

        var act = async () => await ProviderHttpStatus.EnsureSuccessAsync(
            Provider, reply, Credential, TestContext.Current.CancellationToken);

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "400")]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.TooManyRequests, "429")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "503")]
    [InlineData((HttpStatusCode)302, "302")]
    public async Task EnsureSuccessAsync_ShouldThrowTheStatusAsTheCode_WhenTheStatusIsNotSuccess(
        HttpStatusCode status, string code)
    {
        using var reply = Reply(status, """{"error":"why"}""");

        var failure = await FailureFor(reply);

        failure.Provider.Should().Be(Provider);
        failure.Signal.Should().Be(SpeechProviderFailureSignal.HttpStatus);
        failure.Code.Should().Be(code);
        failure.Message.Should().Be($$"""{{Provider}} answered the request with HTTP {{code}}: {"error":"why"}""");
        var inner = failure.InnerException.Should().BeOfType<HttpRequestException>().Which;
        inner.StatusCode.Should().Be(status);
        inner.Message.Should().Contain(code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t ")]
    public async Task EnsureSuccessAsync_ShouldSayThereWasNoBody_WhenTheBodyIsEmptyOrBlank(string? body)
    {
        using var reply = Reply(HttpStatusCode.Unauthorized, body);

        var failure = await FailureFor(reply);

        failure.Message.Should().Be($"{Provider} answered the request with HTTP 401 and no body.");
    }

    [Fact]
    public async Task EnsureSuccessAsync_ShouldMaskEveryOccurrenceOfTheCredential_WhenTheBodyEchoesIt()
    {
        using var reply = Reply(
            HttpStatusCode.Unauthorized,
            $"key {Credential} rejected; you sent {Credential}");

        var failure = await FailureFor(reply);

        failure.Message.Should().NotContain(Credential);
        failure.Message.Should().EndWith(
            $"key {ProviderHttpStatus.CredentialMask} rejected; you sent {ProviderHttpStatus.CredentialMask}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task EnsureSuccessAsync_ShouldKeepTheBody_WhenThereIsNoCredentialToMask(string? credential)
    {
        using var reply = Reply(HttpStatusCode.Forbidden, "forbidden");

        var failure = await FailureFor(reply, credential);

        failure.Message.Should().EndWith(": forbidden");
    }

    [Fact]
    public async Task EnsureSuccessAsync_ShouldCutTheBodyAtTheLimit_WhenTheBodyIsLong()
    {
        using var reply = Reply(HttpStatusCode.InternalServerError, new string('x', 20_000));

        var failure = await FailureFor(reply);

        var excerpt = failure.Message[(failure.Message.IndexOf(": ", StringComparison.Ordinal) + 2)..];
        excerpt.Should().Be(new string('x', ProviderHttpStatus.BodyExcerptLimit) + "…");
    }

    [Fact]
    public async Task EnsureSuccessAsync_ShouldMaskTheCredential_WhenItStraddlesTheCut()
    {
        var body = new string('x', ProviderHttpStatus.BodyExcerptLimit - 5) + Credential + new string('y', 100);
        using var reply = Reply(HttpStatusCode.Unauthorized, body);

        var failure = await FailureFor(reply);

        failure.Message.Should().NotContain(Credential[..5]);
        failure.Message.Should().EndWith("x[reda…");
    }

    [Fact]
    public async Task EnsureSuccessAsync_ShouldKeepTheMessageOnOneLine_WhenTheBodyHasControlCharacters()
    {
        using var reply = Reply(HttpStatusCode.BadGateway, "<html>\r\n<body>Bad\tGateway</body>\n</html>\n");

        var failure = await FailureFor(reply);

        failure.Message.Should().EndWith(": <html>  <body>Bad Gateway</body> </html>");
    }

    [Fact]
    public async Task EnsureSuccessAsync_ShouldStillReportTheStatus_WhenTheBodyFailsToArrive()
    {
        using var reply = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StreamContent(new FailingStream()),
        };

        var failure = await FailureFor(reply);

        failure.Code.Should().Be("503");
        failure.Message.Should().Be($"{Provider} answered the request with HTTP 503 and no body.");
    }

    [Fact]
    public async Task EnsureSuccessAsync_ShouldThrowCancellation_WhenTheTokenIsCancelledWhileTheBodyIsRead()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var reply = new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("nope"))),
        };

        var act = async () => await ProviderHttpStatus.EnsureSuccessAsync(Provider, reply, Credential, cts.Token);

        var thrown = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        thrown.Should().NotBeAssignableTo<SpeechProviderException>();
    }

    [Fact]
    public void Excerpt_ShouldReadAtLeastThreeBytesPerExcerptCharacter()
    {
        // The read limit is what lets the masking see a credential that straddles the cut in full,
        // whatever the encoding width: UTF-8 spends at most three bytes on a UTF-16 code unit (a
        // surrogate pair is four bytes for two units).
        ProviderHttpStatus.BodyReadLimit.Should().BeGreaterThanOrEqualTo(3 * ProviderHttpStatus.BodyExcerptLimit);
    }

    [Fact]
    public void Excerpt_ShouldNotEndOnHalfASurrogatePair_WhenTheCutFallsInsideOne()
    {
        // U+1F600 is two UTF-16 code units; placed so the limit falls between them.
        var body = new string('x', ProviderHttpStatus.BodyExcerptLimit - 1) + "\U0001F600" + new string('y', 10);

        var excerpt = ProviderHttpStatus.Excerpt(body, credential: null);

        // Checked as a boolean first: a failure message that quoted a lone surrogate would not survive
        // the test runner's report, and the failure would go unseen.
        excerpt!.Any(char.IsSurrogate).Should().BeFalse("half of a pair is not text");
        excerpt.Should().Be(new string('x', ProviderHttpStatus.BodyExcerptLimit - 1) + "…");
    }

    [Fact]
    public void Excerpt_ShouldKeepAWholeSurrogatePair_WhenItEndsExactlyAtTheCut()
    {
        var body = new string('x', ProviderHttpStatus.BodyExcerptLimit - 2) + "\U0001F600" + new string('y', 10);

        var excerpt = ProviderHttpStatus.Excerpt(body, credential: null);

        excerpt.Should().Be(new string('x', ProviderHttpStatus.BodyExcerptLimit - 2) + "\U0001F600…");
    }

    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("connection reset"));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
