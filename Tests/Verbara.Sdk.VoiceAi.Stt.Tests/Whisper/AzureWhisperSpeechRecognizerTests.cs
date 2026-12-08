using System.Net;
using System.Text.Json;
using Verbara.Sdk.Audio;
using Verbara.Sdk.TestInfrastructure.Http;
using Verbara.Sdk.VoiceAi.Stt.Whisper;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Whisper;

/// <summary>
/// Azure OpenAI Whisper against the shared WireMock substrate (ADR-0041 D1), driven by a recorded
/// real response. This surface differs from the OpenAI one in three ways the strict matcher now
/// asserts rather than ignores: a deployment-scoped path, an <c>api-key</c> header instead of
/// bearer auth, and a mandatory <c>api-version</c> query parameter.
/// </summary>
public class AzureWhisperSpeechRecognizerTests
{
    private const string Deployment = "whisper-deployment";
    private const string ApiVersion = "2024-02-01";
    private const string ApiKey = "azure-key";
    private const string TranscriptionsPath =
        "/openai/deployments/" + Deployment + "/audio/transcriptions";

    /// <summary>The recorded capture — see its provenance sidecar for origin and terms.</summary>
    private const string RecordedResponse = "azure-openai-whisper/transcribe-short-es-co.json";

    /// <summary>
    /// Query matching is exhaustive by default, so this also asserts the client sends
    /// <c>api-version</c> and nothing else — a parameter silently dropped or added breaks the
    /// match instead of being answered anyway.
    /// </summary>
    private static HttpProviderRequest TranscriptionRequest() =>
        HttpProviderRequest.Post(TranscriptionsPath)
            .WithQuery("api-version", ApiVersion)
            .WithHeader("api-key", ApiKey);

    private static AzureWhisperOptions OptionsFor(
        HttpProviderMockServer server, string apiKey = ApiKey) =>
        new()
        {
            ApiKey = apiKey,
            Endpoint = new Uri(server.BaseAddress, "openai/deployments"),
            Deployment = Deployment,
            ApiVersion = ApiVersion
        };

    private static AzureWhisperSpeechRecognizer RecognizerFor(
        HttpProviderMockServer server, string apiKey = ApiKey) =>
        new(Options.Create(OptionsFor(server, apiKey)), server.CreateClient());

    /// <summary>
    /// The transcript the capture actually carries, read with <see cref="JsonDocument"/> rather
    /// than hard-coded — see the equivalent note in <see cref="WhisperSpeechRecognizerTests"/>.
    /// </summary>
    private static string RecordedTranscript()
    {
        using var document = JsonDocument.Parse(ProviderRecordings.Locate().ReadText(RecordedResponse));
        return document.RootElement.GetProperty("text").GetString()!;
    }

    [Fact]
    public async Task StreamAsync_ShouldUseApiKeyHeader_NotBearerAuth()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(TranscriptionRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        await recognizer.StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var request = server.ReceivedRequests.Should().ContainSingle().Subject;
        request.Header("api-key").Should().Be(ApiKey);
        request.Header("Authorization").Should().BeNull();
    }

    [Fact]
    public async Task StreamAsync_ShouldIncludeDeploymentInUrl()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(TranscriptionRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        await recognizer.StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var request = server.ReceivedRequests.Should().ContainSingle().Subject;
        request.Path.Should().Be(TranscriptionsPath);
        request.RawQuery.Should().Contain("api-version=" + ApiVersion);
    }

    [Fact]
    public async Task StreamAsync_ShouldDeserializeAzureResponse()
    {
        // Replays the vendor's real body, including any field the SDK does not model.
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(TranscriptionRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        var results = await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var expected = RecordedTranscript();
        expected.Should().NotBeNullOrWhiteSpace("a capture that transcribes to nothing asserts nothing");
        results.Should().ContainSingle(r => r.Transcript == expected && r.IsFinal);
    }

    [Fact]
    public async Task StreamAsync_ShouldNotMatch_WhenApiKeyHeaderIsWrong()
    {
        // Strict matching (ADR-0041 D1): the previous canned handler answered every request
        // regardless of headers, so an auth regression on this surface was invisible.
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(TranscriptionRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server, apiKey: "wrong-key");

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        (await act.Should().ThrowAsync<SpeechProviderFailureException>())
            .Which.Code.Should().Be("404", "the substrate answers a request no stub matches with 404");
        server.UnmatchedRequests.Should().ContainSingle();
    }

    [Fact]
    public async Task StreamAsync_ShouldThrow_WhenProviderReturnsError()
    {
        // A shape the canned handler could not express at all.
        await using var server = HttpProviderMockServer.Start();
        server.Stub(TranscriptionRequest(), HttpProviderResponse.Status(HttpStatusCode.TooManyRequests));
        var recognizer = RecognizerFor(server);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        (await act.Should().ThrowAsync<SpeechProviderFailureException>())
            .Which.Code.Should().Be("429");
    }

    /// <summary>
    /// The vendor's own rejection of a credential reaches the caller as the typed provider failure,
    /// carrying the status and what the vendor said.
    /// </summary>
    /// <remarks>
    /// No recorded error reply exists for this surface, so the body is a fixture. Its shape is the
    /// <c>error</c> object (<c>code</c>, <c>message</c>) of the Microsoft REST API Guidelines
    /// (github.com/microsoft/api-guidelines, "Error condition responses"), which Azure AI services
    /// follow. The message is illustrative of the text Azure AI services answer to an invalid key; the
    /// test asserts that the vendor's text reaches the caller, not what that text is.
    /// </remarks>
    [Fact]
    public async Task StreamAsync_ShouldThrowProviderFailureCarryingTheStatus_WhenTheVendorRejectsTheRequest()
    {
        const string vendorBody =
            """{"error":{"code":"401","message":"Access denied due to invalid subscription key or wrong API endpoint. Make sure to provide a valid key for an active subscription and use a correct regional API endpoint for your resource."}}""";
        await using var server = HttpProviderMockServer.Start();
        server.Stub(TranscriptionRequest(), HttpProviderResponse.Json(vendorBody, HttpStatusCode.Unauthorized));
        var recognizer = RecognizerFor(server);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Provider.Should().Be(recognizer.ProviderName);
        failure.Signal.Should().Be(SpeechProviderFailureSignal.HttpStatus);
        failure.Code.Should().Be("401");
        failure.Message.Should().Contain("Access denied due to invalid subscription key");
        failure.InnerException.Should().BeOfType<HttpRequestException>()
            .Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// The reply body goes into the exception message, and an exception message ends up in logs. A
    /// vendor (or a proxy in front of it) that echoes the credential back must not put it there: this
    /// pins that the key this recognizer sends in its <c>api-key</c> header is the one masked.
    /// </summary>
    [Fact]
    public async Task StreamAsync_ShouldMaskTheCredential_WhenTheRejectionEchoesIt()
    {
        const string echoedBody = "rejected credential " + ApiKey + " for this request";
        await using var server = HttpProviderMockServer.Start();
        server.Stub(TranscriptionRequest(), HttpProviderResponse.Text(echoedBody, "text/plain", HttpStatusCode.Unauthorized));
        var recognizer = RecognizerFor(server);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Code.Should().Be("401");
        failure.Message.Should().NotContain(ApiKey);
        failure.Message.Should().Contain("rejected credential [redacted] for this request");
    }

    private static AzureWhisperSpeechRecognizer RecognizerAt(Uri origin, HttpClient http) =>
        new(Options.Create(new AzureWhisperOptions
            {
                ApiKey = ApiKey,
                Endpoint = new Uri(origin, "openai/deployments"),
                Deployment = Deployment,
                ApiVersion = ApiVersion,
            }),
            http);

    /// <summary>
    /// A request whose connection is refused got no HTTP answer, and it is still a provider failure:
    /// the caller catches the one documented type, with the transport signal, no code (no status
    /// arrived), and the HTTP client's own exception inside.
    /// </summary>
    [Fact]
    public async Task StreamAsync_ShouldThrowTransportFailure_WhenTheConnectionIsRefused()
    {
        using var http = new HttpClient();
        var recognizer = RecognizerAt(NoHttpAnswerEndpoint.RefusedOrigin(), http);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Provider.Should().Be("AzureWhisper");
        failure.Signal.Should().Be(SpeechProviderFailureSignal.Transport);
        failure.Code.Should().BeNull("no HTTP answer arrived, so there is no status to carry");
        failure.InnerException.Should().BeOfType<HttpRequestException>()
            .Which.StatusCode.Should().BeNull();
    }

    /// <summary>
    /// A vendor that accepts the connection and never answers is a provider failure once the HTTP
    /// client's own timeout ends the request, not a cancellation: the caller's token was never
    /// cancelled, and the contract keeps <see cref="OperationCanceledException"/> for the caller.
    /// </summary>
    [Fact]
    public async Task StreamAsync_ShouldThrowTransportFailure_WhenNoAnswerArrivesWithinTheClientTimeout()
    {
        await using var silent = NoHttpAnswerEndpoint.StartSilent();
        using var http = NoHttpAnswerEndpoint.ClientWithShortTimeout();
        var recognizer = RecognizerAt(silent.BaseAddress, http);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Provider.Should().Be("AzureWhisper");
        failure.Signal.Should().Be(SpeechProviderFailureSignal.Transport);
        failure.Code.Should().BeNull("no HTTP answer arrived, so there is no status to carry");
        failure.InnerException.Should().BeAssignableTo<OperationCanceledException>(
                "the HTTP client reports its own timeout as a cancellation")
            .Which.InnerException.Should().BeOfType<TimeoutException>();
    }

    /// <summary>
    /// The caller cancelling a request that is waiting for an answer is a cancellation, never a
    /// provider failure. The token is cancelled only once the silent server has accepted the
    /// connection, so the request is in flight, and the client has no timeout of its own.
    /// </summary>
    [Fact]
    public async Task StreamAsync_ShouldThrowOperationCanceled_WhenTheCallerCancelsARequestWithNoAnswer()
    {
        await using var silent = NoHttpAnswerEndpoint.StartSilent();
        using var http = NoHttpAnswerEndpoint.ClientWithoutTimeout();
        var recognizer = RecognizerAt(silent.BaseAddress, http);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var run = recognizer.StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, cts.Token).ToListAsync(CancellationToken.None).AsTask();
        await silent.Accepted.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await cts.CancelAsync();

        var act = async () => await run;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task StreamAsync_ShouldAbort_WhenCancelled()
    {
        // Deterministic contract (test-determinism fence): a pre-cancelled token throws
        // OperationCanceledException at iterator entry, before any provider request is
        // issued — independent of scheduling/transport latency. No wall-clock race. Carried
        // over verbatim from the pre-WireMock suite.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(TranscriptionRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, cts.Token)
            // ADR-0052 F3: the consumer holds no token. Passing the cancelled one to ToListAsync
            // makes the enumerator throw on our behalf, and the assertion then cannot tell a
            // propagated throw from a silent `yield break` in the subject.
            .ToListAsync(CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();

        server.ReceivedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task StreamAsync_ShouldRejectNullText_WhenAzureWhisperViolatesItsTextContract()
    {
        // Mutate the vendor capture; the fence must reject explicit null rather than silently
        // turn a contract violation into an empty recognition result.
        var frame = System.Text.Json.Nodes.JsonNode.Parse(ProviderRecordings.Locate().ReadText(RecordedResponse))!;
        frame["text"] = null;
        await using var server = HttpProviderMockServer.Start();
        server.Stub(TranscriptionRequest(), HttpProviderResponse.Json(frame.ToJsonString()));

        var act = async () => await RecognizerFor(server).StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        ShouldBeUnreadableReply((await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which);
    }

    [Fact]
    public async Task StreamAsync_ShouldReturnNoResults_WhenAzureWhisperRootIsNull()
    {
        await using var server = HttpProviderMockServer.Start();
        server.Stub(TranscriptionRequest(), HttpProviderResponse.Json("null"));

        var results = await RecognizerFor(server).StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        results.Should().BeEmpty();
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("renamed-key")]
    [InlineData("recased-key")]
    public async Task StreamAsync_ShouldRejectMissingText_WhenAzureWhisperChangesTheRequiredKey(string mutation)
    {
        var frame = Verbara.Sdk.VoiceAi.Tests.Shared.ProviderWireMutationMatrix.Apply(
            ProviderRecordings.Locate().ReadText(RecordedResponse), mutation, "/text");
        await using var server = HttpProviderMockServer.Start();
        server.Stub(TranscriptionRequest(), HttpProviderResponse.Json(frame));

        var act = async () => await RecognizerFor(server)
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        ShouldBeUnreadableReply((await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which);
    }

    [Fact]
    public async Task StreamAsync_ShouldAcceptUnknownSibling_WhenAzureWhisperPreservesRequiredText()
    {
        var frame = Verbara.Sdk.VoiceAi.Tests.Shared.ProviderWireMutationMatrix.Apply(
            ProviderRecordings.Locate().ReadText(RecordedResponse), "unknown-sibling", "/text");
        await using var server = HttpProviderMockServer.Start();
        server.Stub(TranscriptionRequest(), HttpProviderResponse.Json(frame));

        var results = await RecognizerFor(server)
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        results.Should().ContainSingle().Which.Transcript.Should().Be(RecordedTranscript());
    }

    [Theory]
    [InlineData("{\"error\":\"failed to read WAV file\"}")]
    [InlineData("<html><body>502 Bad Gateway</body></html>")]
    public async Task StreamAsync_ShouldReportTheReplyBody_WhenAzureWhisperAnswersStatus200WithAnUnreadableBody(string body)
    {
        // A AzureWhisper-compatible server that answers its own failure with HTTP 200: the caller must
        // receive the provider failure with the body the server sent, not a decoder message naming
        // an internal type.
        await using var server = HttpProviderMockServer.Start();
        server.Stub(TranscriptionRequest(), HttpProviderResponse.Text(body, "application/json"));

        var act = async () => await RecognizerFor(server)
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        ShouldBeUnreadableReply(failure);
        failure.Message.Should().Contain(body);
    }

    private static void ShouldBeUnreadableReply(SpeechProviderFailureException failure)
    {
        failure.Provider.Should().Be("AzureWhisper");
        failure.Signal.Should().Be(SpeechProviderFailureSignal.ErrorFrame);
        failure.Code.Should().BeNull();
        failure.InnerException.Should().BeAssignableTo<JsonException>();
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> SingleFrame()
    {
        yield return new byte[320];
        await Task.CompletedTask;
    }
}
