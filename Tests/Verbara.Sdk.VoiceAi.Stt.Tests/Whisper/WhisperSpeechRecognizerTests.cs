using System.Net;
using System.Text;
using System.Text.Json;
using Verbara.Sdk.Audio;
using Verbara.Sdk.TestInfrastructure.Http;
using Verbara.Sdk.VoiceAi.Stt.Whisper;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Whisper;

/// <summary>
/// OpenAI Whisper against the shared WireMock substrate (ADR-0041 D1), driven by a recorded real
/// response. Matching is strict, so a request sent to the wrong route or without the bearer token
/// fails to match rather than receiving the canned body — which the previous
/// <c>MockHttpMessageHandler</c> could not express.
/// </summary>
public class WhisperSpeechRecognizerTests
{
    private const string TranscriptionsPath = "/v1/audio/transcriptions";
    private const string ApiKey = "openai-whisper-key";

    /// <summary>The recorded capture — see its provenance sidecar for origin and terms.</summary>
    private const string RecordedResponse = "openai-whisper/transcribe-short-es-co.json";

    private static HttpProviderRequest TranscriptionRequest() =>
        HttpProviderRequest.Post(TranscriptionsPath).WithBearerToken(ApiKey);

    private static WhisperOptions OptionsFor(HttpProviderMockServer server, string apiKey = ApiKey) =>
        new()
        {
            ApiKey = apiKey,
            Endpoint = new Uri(server.BaseAddress, TranscriptionsPath.TrimStart('/'))
        };

    private static WhisperSpeechRecognizer RecognizerFor(
        HttpProviderMockServer server, string apiKey = ApiKey) =>
        new(Options.Create(OptionsFor(server, apiKey)), server.CreateClient());

    /// <summary>
    /// The transcript the capture actually carries, read with <see cref="JsonDocument"/> rather
    /// than hard-coded. Two independent readers — this one and the SDK's source-generated parser —
    /// must agree on the vendor's bytes; hard-coding the sentence would instead assert what the
    /// capture was expected to say, and would have to be edited on every re-capture.
    /// </summary>
    private static string RecordedTranscript()
    {
        using var document = JsonDocument.Parse(ProviderRecordings.Locate().ReadText(RecordedResponse));
        return document.RootElement.GetProperty("text").GetString()!;
    }

    [Fact]
    public async Task StreamAsync_ShouldPostMultipartFormData()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(TranscriptionRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        await recognizer.StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var request = server.ReceivedRequests.Should().ContainSingle().Subject;
        request.Method.Should().Be("POST");
        request.Header("Content-Type").Should().StartWith("multipart/form-data");
    }

    [Fact]
    public async Task StreamAsync_ShouldSendAudioAsWavInsideTheMultipartBody()
    {
        // The drained frames must reach the provider as a RIFF/WAVE payload. Over a canned
        // handler the body was never transported, so a malformed header could not surface.
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(TranscriptionRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        await recognizer.StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var body = server.ReceivedRequests.Should().ContainSingle().Subject.BodyAsBytes;
        body.Should().NotBeNull();
        Encoding.ASCII.GetString(body!).Should().Contain("RIFF").And.Contain("WAVE");
    }

    [Fact]
    public async Task StreamAsync_ShouldDeserializeResponse()
    {
        // Replays the vendor's real body, including any field the SDK does not model: a parser
        // that threw on an unmodelled sibling passed against the hand-authored {"text":"…"}.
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
    public async Task StreamAsync_ShouldSendBearerAuthorizationHeader()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedJson(TranscriptionRequest(), RecordedResponse);
        var recognizer = RecognizerFor(server);

        await recognizer.StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        server.ReceivedRequests.Should().ContainSingle().Subject
            .Header("Authorization").Should().Be("Bearer " + ApiKey);
    }

    [Fact]
    public async Task StreamAsync_ShouldNotMatch_WhenBearerTokenIsWrong()
    {
        // Strict matching (ADR-0041 D1) turns a silent pass into a failure: the previous
        // canned-handler substrate answered every request regardless of headers.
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
    /// <c>Error</c> object of OpenAI's published OpenAPI description (<c>message</c>, <c>type</c>,
    /// <c>param</c>, <c>code</c>; github.com/openai/openai-openapi), and the status and message are the
    /// "401 - Incorrect API key provided" row of the vendor's error-code guide
    /// (developers.openai.com/api/docs/guides/error-codes).
    /// </remarks>
    [Fact]
    public async Task StreamAsync_ShouldThrowProviderFailureCarryingTheStatus_WhenTheVendorRejectsTheRequest()
    {
        const string vendorBody =
            """{"error":{"message":"Incorrect API key provided.","type":"invalid_request_error","param":null,"code":"invalid_api_key"}}""";
        await using var server = HttpProviderMockServer.Start();
        server.Stub(TranscriptionRequest(), HttpProviderResponse.Json(vendorBody, HttpStatusCode.Unauthorized));
        var recognizer = RecognizerFor(server);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Provider.Should().Be("Whisper");
        failure.Signal.Should().Be(SpeechProviderFailureSignal.HttpStatus);
        failure.Code.Should().Be("401");
        failure.Message.Should().Contain("Incorrect API key provided.");
        failure.InnerException.Should().BeOfType<HttpRequestException>()
            .Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// The reply body goes into the exception message, and an exception message ends up in logs. A
    /// vendor (or a proxy in front of it) that echoes the credential back must not put it there.
    /// </summary>
    [Fact]
    public async Task StreamAsync_ShouldMaskTheCredential_WhenTheRejectionEchoesIt()
    {
        const string vendorBody =
            """{"error":{"message":"Incorrect API key provided: """ + ApiKey +
            """.","type":"invalid_request_error","param":null,"code":"invalid_api_key"}}""";
        await using var server = HttpProviderMockServer.Start();
        server.Stub(TranscriptionRequest(), HttpProviderResponse.Json(vendorBody, HttpStatusCode.Unauthorized));
        var recognizer = RecognizerFor(server);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Message.Should().NotContain(ApiKey);
        failure.Message.Should().Contain("Incorrect API key provided: ");
    }

    /// <summary>
    /// This recognizer reads the whole reply inside the send, so a reply whose connection dies
    /// mid-body never yields a complete answer, even when its status line arrived: it is a transport
    /// failure with no code, and the message does not claim that no status was received.
    /// </summary>
    [Fact]
    public async Task StreamAsync_ShouldThrowTransportFailure_WhenAnErrorReplyIsCutOffMidBody()
    {
        await using var cutOff = CutOffReplyEndpoint.Start(HttpStatusCode.InternalServerError);
        using var http = new HttpClient();
        var recognizer = RecognizerAt(cutOff.BaseAddress, http);

        var act = async () => await recognizer
            .StreamAsync(SingleFrame(), AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Signal.Should().Be(SpeechProviderFailureSignal.Transport);
        failure.Code.Should().BeNull("the reply never completed, so its status is not reported");
        failure.Message.Should().Be(
            "Whisper: the request got no complete HTTP answer (refused, unreachable, or cut off before the reply ended).");
    }

    private static WhisperSpeechRecognizer RecognizerAt(Uri origin, HttpClient http) =>
        new(Options.Create(new WhisperOptions
            {
                ApiKey = ApiKey,
                Endpoint = new Uri(origin, TranscriptionsPath.TrimStart('/')),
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
        failure.Provider.Should().Be("Whisper");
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
        failure.Provider.Should().Be("Whisper");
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
        // OperationCanceledException at iterator entry, before any provider request is issued —
        // independent of scheduling or transport latency. Carried over verbatim from the
        // pre-WireMock suite; the substrate swap does not get to redesign it.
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
    public async Task StreamAsync_ShouldRejectNullText_WhenWhisperViolatesItsTextContract()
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
    public async Task StreamAsync_ShouldReturnNoResults_WhenWhisperRootIsNull()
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
    public async Task StreamAsync_ShouldRejectMissingText_WhenWhisperChangesTheRequiredKey(string mutation)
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
    public async Task StreamAsync_ShouldAcceptUnknownSibling_WhenWhisperPreservesRequiredText()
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
    public async Task StreamAsync_ShouldReportTheReplyBody_WhenWhisperAnswersStatus200WithAnUnreadableBody(string body)
    {
        // A Whisper-compatible server that answers its own failure with HTTP 200: the caller must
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
        failure.Provider.Should().Be("Whisper");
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
