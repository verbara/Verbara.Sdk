using System.Net;
using System.Text.Json;
using Verbara.Sdk.Audio;
using Verbara.Sdk.TestInfrastructure.Http;
using Verbara.Sdk.VoiceAi.Stt.Google;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Google;

/// <summary>
/// Google Speech-to-Text against the shared WireMock substrate (ADR-0041 D1), driven by a recorded
/// real response. This surface carries its credential in the <em>query string</em> rather than a
/// header, so strict matching is what asserts it: query matching is exhaustive, and a wrong,
/// dropped or added parameter fails to match instead of receiving the canned body — which the
/// previous <c>MockHttpMessageHandler</c> could not express.
/// </summary>
public class GoogleSpeechRecognizerTests
{
    private const string RecognizePath = "/v1/speech:recognize";

    /// <summary>Placeholder credential — never a value shaped like a real Google API key.</summary>
    private const string ApiKey = "google-stt-key";

    /// <summary>The recorded capture — see its provenance sidecar for origin, redaction and terms.</summary>
    private const string RecordedResponse = "google-stt/transcribe-short-es-co.json";

    /// <summary>
    /// Query matching is exhaustive by default, so this also asserts the client sends <c>key</c>
    /// and nothing else — the credential riding in the URL is pinned by the matcher itself.
    /// </summary>
    private static HttpProviderRequest RecognizeRequest(string apiKey = ApiKey) =>
        HttpProviderRequest.Post(RecognizePath).WithQuery("key", apiKey);

    private static GoogleSpeechRecognizer RecognizerFor(
        HttpProviderMockServer server,
        string apiKey = ApiKey,
        string? languageCode = null)
    {
        var options = new GoogleSpeechOptions { ApiKey = apiKey };
        if (languageCode is not null)
            options.LanguageCode = languageCode;

        // Only the origin is substituted (ADR-0041 D12): the route and the `key` parameter are
        // still built by the provider, so the strict matcher asserts the real request.
        return new GoogleSpeechRecognizer(
            Options.Create(options),
            server.CreateClient(),
            server.BaseAddress.ToString().TrimEnd('/'));
    }

    /// <summary>
    /// The best alternative the capture actually carries, read with <see cref="JsonDocument"/>
    /// rather than hard-coded — see the equivalent note in
    /// <see cref="Whisper.WhisperSpeechRecognizerTests"/>.
    /// </summary>
    private static (string Transcript, float Confidence) RecordedAlternative()
    {
        using var document = JsonDocument.Parse(ProviderRecordings.Locate().ReadText(RecordedResponse));
        var alternative = document.RootElement
            .GetProperty("results")[0]
            .GetProperty("alternatives")[0];

        return (alternative.GetProperty("transcript").GetString()!,
                alternative.GetProperty("confidence").GetSingle());
    }

    [Fact]
    public async Task StreamAsync_ShouldPostJsonWithBase64Audio()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(RecognizeRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        await recognizer.StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var request = server.ReceivedRequests.Should().ContainSingle().Subject;
        request.Method.Should().Be("POST");
        request.Header("Content-Type").Should().StartWith("application/json");
        request.BodyAsString.Should().Contain("content");
    }

    [Fact]
    public async Task StreamAsync_ShouldSerializeRequestWithSourceGen()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(RecognizeRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server, languageCode: "en-US");

        await recognizer.StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var body = server.ReceivedRequests.Should().ContainSingle().Subject.BodyAsString;
        body.Should().Contain("en-US");
        body.Should().Contain("LINEAR16");
    }

    [Fact]
    public async Task StreamAsync_ShouldDeserializeGoogleResponse()
    {
        // Replays the vendor's real body. Note what this capture does NOT prove: its transcript is
        // lowercase, unaccented and unpunctuated as Google returned it, so it is not a UTF-8
        // round-trip witness the way the Whisper captures are.
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(RecognizeRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        var results = await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var expected = RecordedAlternative();
        expected.Transcript.Should().NotBeNullOrWhiteSpace("a capture that transcribes to nothing asserts nothing");
        var result = results.Should().ContainSingle().Subject;
        result.Transcript.Should().Be(expected.Transcript);
        result.Confidence.Should().BeApproximately(expected.Confidence, 1e-6f);
        result.IsFinal.Should().BeTrue();
    }

    [Fact]
    public async Task StreamAsync_ShouldTolerateUnmodelledSiblingFields_WhenResponseCarriesFullVendorEnvelope()
    {
        // The half a hand-authored fixture could never prove. Google's real body carries four
        // fields no DTO in VoiceAiSttJsonContext models — results[].resultEndTime,
        // results[].languageCode, totalBilledTime and requestId — and the retired literal
        // {"results":[{"alternatives":[{"transcript":…,"confidence":…}]}]} carried none of them,
        // so a parser that threw on an unmodelled sibling passed.
        //
        // The field list is asserted against the capture, not merely against this comment: shrink
        // the fixture back to the old shape and this test goes red rather than quietly weakening.
        //
        // languageCode is worth naming: the request asks for es-CO and Google answered "es-us".
        // The SDK models no language on SpeechRecognitionResult, so that divergence is silently
        // dropped today — visible here, and invisible in every fixture written before this one.
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(RecognizeRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        using var capture = JsonDocument.Parse(ProviderRecordings.Locate().ReadText(RecordedResponse));
        var root = capture.RootElement;
        var firstResult = root.GetProperty("results")[0];
        firstResult.TryGetProperty("resultEndTime", out _).Should().BeTrue();
        firstResult.TryGetProperty("languageCode", out var language).Should().BeTrue();
        language.GetString().Should().Be("es-us");
        root.TryGetProperty("totalBilledTime", out _).Should().BeTrue();
        root.TryGetProperty("requestId", out _).Should().BeTrue();

        var results = await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var expected = RecordedAlternative().Transcript;
        results.Should().ContainSingle(r => r.Transcript == expected && r.IsFinal);
    }

    [Fact]
    public async Task StreamAsync_ShouldIncludeApiKeyInQueryString()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(RecognizeRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        await recognizer.StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var request = server.ReceivedRequests.Should().ContainSingle().Subject;
        request.Path.Should().Be(RecognizePath);
        request.RawQuery.Should().Contain("key=" + ApiKey);
    }

    [Fact]
    public async Task StreamAsync_ShouldReturnEmpty_WhenNoResults()
    {
        // Hand-authored on purpose: an empty-result response is a shape no capture in this tree
        // holds, and D4 governs the fixture of record rather than every stub in the suite.
        await using var server = HttpProviderMockServer.Start();
        server.Stub(RecognizeRequest(), HttpProviderResponse.Json("""{"results":[]}"""));
        var recognizer = RecognizerFor(server);

        var results = await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        results.Should().BeEmpty();
    }

    [Fact]
    public async Task StreamAsync_ShouldNotMatch_WhenApiKeyInQueryStringIsWrong()
    {
        // Strict matching (ADR-0041 D1) turns a silent pass into a failure: the previous
        // canned-handler substrate answered every request regardless of the URL it was sent to,
        // so an auth regression on the one surface that authenticates via the query string was
        // structurally invisible.
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(RecognizeRequest(), RecordedResponse);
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
        server.Stub(RecognizeRequest(), HttpProviderResponse.Status(HttpStatusCode.TooManyRequests));
        var recognizer = RecognizerFor(server);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        (await act.Should().ThrowAsync<SpeechProviderFailureException>())
            .Which.Code.Should().Be("429");
    }

    /// <summary>
    /// The vendor's own rejection of a credential reaches the caller as the typed provider failure,
    /// carrying the status and what the vendor said. This surface sends its key in the query string,
    /// so the key must not reach the message either.
    /// </summary>
    /// <remarks>
    /// No recorded error reply exists for this surface, so the body is a fixture. Its shape is
    /// Google's published error model (google.aip.dev/193: <c>error</c> with <c>code</c>,
    /// <c>message</c> and <c>status</c>); the message is illustrative of the text the API answers to an
    /// invalid key, and the test asserts that the vendor's text reaches the caller, not what it is.
    /// </remarks>
    [Fact]
    public async Task StreamAsync_ShouldThrowProviderFailureCarryingTheStatus_WhenTheVendorRejectsTheRequest()
    {
        const string vendorBody =
            """{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT"}}""";
        await using var server = HttpProviderMockServer.Start();
        server.Stub(RecognizeRequest(), HttpProviderResponse.Json(vendorBody, HttpStatusCode.BadRequest));
        var recognizer = RecognizerFor(server);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Provider.Should().Be("Google");
        failure.Signal.Should().Be(SpeechProviderFailureSignal.HttpStatus);
        failure.Code.Should().Be("400");
        failure.Message.Should().Contain("API key not valid. Please pass a valid API key.");
        failure.Message.Should().NotContain(ApiKey);
        failure.InnerException.Should().BeOfType<HttpRequestException>()
            .Which.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// The reply body goes into the exception message, and an exception message ends up in logs. A
    /// vendor (or a proxy in front of it) that echoes the credential back must not put it there: this
    /// pins that the key this recognizer sends in the query string is the one masked.
    /// </summary>
    [Fact]
    public async Task StreamAsync_ShouldMaskTheCredential_WhenTheRejectionEchoesIt()
    {
        const string echoedBody = "rejected credential " + ApiKey + " for this request";
        await using var server = HttpProviderMockServer.Start();
        server.Stub(RecognizeRequest(), HttpProviderResponse.Text(echoedBody, "text/plain", HttpStatusCode.Unauthorized));
        var recognizer = RecognizerFor(server);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Code.Should().Be("401");
        failure.Message.Should().NotContain(ApiKey);
        failure.Message.Should().Contain("rejected credential [redacted] for this request");
    }

    private static GoogleSpeechRecognizer RecognizerAt(Uri origin, HttpClient http) =>
        new(Options.Create(new GoogleSpeechOptions { ApiKey = ApiKey }), http, origin.ToString().TrimEnd('/'));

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
        failure.Provider.Should().Be("Google");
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
        failure.Provider.Should().Be("Google");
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
        // issued — independent of scheduling/mock latency. No wall-clock race. Carried over
        // verbatim from the pre-WireMock suite; the substrate swap does not get to redesign it.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(RecognizeRequest(), RecordedResponse);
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
    public async Task StreamAsync_ShouldYieldEmptyTranscript_WhenGoogleTranscriptIsNull()
    {
        var frame = System.Text.Json.Nodes.JsonNode.Parse(ProviderRecordings.Locate().ReadText(RecordedResponse))!;
        frame["results"]![0]!["alternatives"]![0]!["transcript"] = null;
        await using var server = HttpProviderMockServer.Start();
        server.Stub(RecognizeRequest(), HttpProviderResponse.Json(frame.ToJsonString()));

        var results = await RecognizerFor(server).StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        results.Should().ContainSingle().Which.Transcript.Should().BeEmpty(
            "Discovery does not establish nullability, and the public result represents absent text as empty");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"results\":[null]}")]
    [InlineData("{\"results\":[{\"alternatives\":[null]}]}")]
    public async Task StreamAsync_ShouldReturnNoResults_WhenGoogleRootOrCollectionElementIsNull(string frame)
    {
        await using var server = HttpProviderMockServer.Start();
        server.Stub(RecognizeRequest(), HttpProviderResponse.Json(frame));

        var results = await RecognizerFor(server).StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        results.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{\"results\":{\"alternatives\":\"not-an-array\"}}")]
    [InlineData("<html><body>502 Bad Gateway</body></html>")]
    public async Task StreamAsync_ShouldReportTheReplyBody_WhenGoogleAnswersStatus200WithAnUnreadableBody(string body)
    {
        await using var server = HttpProviderMockServer.Start();
        server.Stub(RecognizeRequest(), HttpProviderResponse.Text(body, "application/json"));

        var act = async () => await RecognizerFor(server)
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Provider.Should().Be("Google");
        failure.Signal.Should().Be(SpeechProviderFailureSignal.ErrorFrame);
        failure.Code.Should().BeNull();
        failure.InnerException.Should().BeAssignableTo<JsonException>();
        failure.Message.Should().Contain(body);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> SingleFrame()
    {
        yield return new byte[320];
        await Task.CompletedTask;
    }
}
