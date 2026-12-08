using System.Net;
using System.Text;
using Verbara.Sdk.Audio;
using Verbara.Sdk.TestInfrastructure.Http;
using Verbara.Sdk.VoiceAi.Tts.Speechmatics;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Tts.Tests.Speechmatics;

/// <summary>
/// Speechmatics TTS against the shared WireMock substrate (ADR-0041 D1), driven by a recorded real
/// response. Matching is strict, so a request sent to the wrong route or without the vendor's bearer
/// token fails to match rather than receiving the canned body — which the retired
/// <c>SpeechmaticsFakeServer</c> could only approximate, and which the fake before it could not
/// express at all.
/// </summary>
/// <remarks>
/// <para>
/// The capture beside this file is what unblocked the migration. Until 2026-08-15 the client posted
/// to <c>/generate</c> with the voice as a body field and the live API answered <c>404</c>, so no
/// fixture could pin both the client's request and a working response at once: strict matching makes
/// that contradiction a failure instead of papering over it. The route fix landed first
/// (<c>Sdk/ADR-0048</c>), and the capture on 2026-08-17 settled the question that fix deliberately
/// left open — whether <c>/generate/{voice}</c> also accepts the <c>language</c> and
/// <c>sample_rate</c> body fields the client still sends. It does: the recorded response is the
/// answer to a request carrying all three.
/// </para>
/// </remarks>
public class SpeechmaticsSpeechSynthesizerTests
{
    private const string ApiKey = "test-key";
    private const string Voice = SpeechmaticsVoices.Jack;

    /// <summary>The route the vendor actually serves — the voice is a path segment, not a body field.</summary>
    private const string SynthesisPath = "/generate/" + Voice;

    /// <summary>The recorded capture — see its provenance sidecar for origin and terms.</summary>
    private const string RecordedResponse = "speechmatics-tts/synthesize-short-en-us.wav";

    /// <summary>The media type the vendor declared on that capture.</summary>
    private const string RecordedMediaType = "audio/wav";

    /// <summary>Length of the capture, as its sidecar records it.</summary>
    private const int RecordedLength = 73772;

    /// <summary>The synthesizer's own read buffer — <c>SpeechmaticsSpeechSynthesizer.ChunkSize</c>.</summary>
    private const int ChunkSize = 8192;

    private static SpeechmaticsOptions ValidOptions => new()
    {
        ApiKey = ApiKey,
        Voice = Voice,
        Language = "en",
        SampleRate = 16000,
    };

    private static HttpProviderRequest SynthesisRequest(string path = SynthesisPath) =>
        HttpProviderRequest.Post(path).WithBearerToken(ApiKey);

    private static SpeechmaticsSpeechSynthesizer SynthesizerFor(
        HttpProviderMockServer server,
        Action<SpeechmaticsOptions>? configure = null)
    {
        var opts = ValidOptions;
        configure?.Invoke(opts);
        return new SpeechmaticsSpeechSynthesizer(
            Options.Create(opts),
            server.CreateClient(),
            server.BaseAddress.ToString().TrimEnd('/'));
    }

    [Fact]
    public async Task SynthesizeAsync_ShouldPostJson_WithTextLanguageAndSampleRate()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedBytes(SynthesisRequest(), RecordedResponse, RecordedMediaType);
        var synth = SynthesizerFor(server, o => o.Language = "es");

        await synth.SynthesizeAsync("hola mundo", AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var request = server.ReceivedRequests.Should().ContainSingle().Subject;
        request.BodyAsString.Should().Contain("\"text\":\"hola mundo\"");
        request.BodyAsString.Should().Contain("\"language\":\"es\"");
        // AudioFormat.Slin16Mono8kHz → 8000 Hz; the option's 16000 is the fallback, not the winner.
        request.BodyAsString.Should().Contain("\"sample_rate\":8000");
        request.Header("Content-Type").Should().StartWith("application/json");
    }

    [Fact]
    public async Task SynthesizeAsync_ShouldSendBearerToken_WhenCredentialIsConfigured()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedBytes(SynthesisRequest(), RecordedResponse, RecordedMediaType);
        var synth = SynthesizerFor(server);

        await synth.SynthesizeAsync("hola", AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        server.ReceivedRequests.Should().ContainSingle().Subject
            .Header("Authorization").Should().Be("Bearer " + ApiKey);
    }

    [Fact]
    public async Task SynthesizeAsync_ShouldThrowOperationCanceled_WhenCancelledMidStream()
    {
        // This surface had no cancellation test at all, which is why `ADR-0050 E6`'s `yield break`
        // survived here: the living spec's TTS scenario enumerates Deepgram, ElevenLabs and Lmnt,
        // and this synthesizer was never in that set even though the requirement's normative
        // sentence binds every TTS synthesizer.
        //
        // The cancellation that discriminates is the one landing *during* enumeration. A
        // pre-cancelled token throws at `SendAsync` and never reaches the read loop, so it cannot
        // tell a client that propagates from one that ends the sequence silently. The capture is
        // 73 772 B against an 8 192 B read buffer, so cancelling after the first chunk leaves nine
        // further reads to abort (ADR-0052 F1).
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedBytes(SynthesisRequest(), RecordedResponse, RecordedMediaType);
        var synth = SynthesizerFor(server);
        using var cts = new CancellationTokenSource();

        // ADR-0052 F3: the token reaches the subject only. A plain `await foreach` — no
        // `WithCancellation`, no `ToListAsync(token)` — means any OperationCanceledException seen
        // here was raised by the synthesizer rather than by the enumerator on our behalf.
        var act = async () =>
        {
            await foreach (var chunk in synth.SynthesizeAsync(
                "hola", AudioFormat.Slin16Mono8kHz, cts.Token))
            {
                chunk.Length.Should().BeGreaterThan(0);
                await cts.CancelAsync();
            }
        };

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task SynthesizeAsync_ShouldSelectVoiceByPathSegment_NotByBodyField()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedBytes(SynthesisRequest(), RecordedResponse, RecordedMediaType);
        var synth = SynthesizerFor(server);

        await synth.SynthesizeAsync("hola", AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Matching is the assertion: the stub declares POST /generate/jack and nothing else, so a
        // request that put the voice anywhere but the path would land in UnmatchedRequests.
        var request = server.ReceivedRequests.Should().ContainSingle().Subject;
        request.Method.Should().Be("POST");
        request.Path.Should().Be(SynthesisPath);
        server.UnmatchedRequests.Should().BeEmpty();

        // And it is NOT also sent in the body: which one wins when they disagree was never measured.
        request.BodyAsString.Should().NotContain("\"voice\"");
    }

    [Fact]
    public async Task SynthesizeAsync_ShouldNotMatch_WhenTheOnlyRouteOfferedIsBareGenerate()
    {
        // Regression guard for the shipped defect, inverted so it can actually fail. Every request
        // this client made until 2026-08-15 went to /generate with the voice in the body, which the
        // live API answers 404 — and the fake of the day inspected no path, so three green tests
        // certified a route that had never once worked. Here the substrate offers ONLY that broken
        // route: a client that reverts to it would match and this test would go red.
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedBytes(SynthesisRequest("/generate"), RecordedResponse, RecordedMediaType);
        var synth = SynthesizerFor(server);

        var act = async () => await synth
            .SynthesizeAsync("hola", AudioFormat.Slin16Mono8kHz)
            .ToListAsync();

        (await act.Should().ThrowAsync<SpeechProviderFailureException>())
            .Which.Code.Should().Be("404", "the substrate answers a request no stub matches with 404");
        server.UnmatchedRequests.Should().ContainSingle().Subject.Path.Should().Be(SynthesisPath);
    }

    /// <summary>
    /// A voice carrying URI-reserved characters must reach the vendor intact rather than being dropped
    /// or double-escaped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>State the fidelity this substrate does not have, and state it at full width.</strong>
    /// The retired <c>HttpListener</c> fake read <c>Uri.AbsolutePath</c>, which keeps <c>%2F</c>
    /// escaped, so it could prove the escaped slash stayed inside one path segment. This substrate
    /// cannot, and the loss is larger than one reserved character: measured 2026-08-17, the request
    /// target is decoded <em>twice</em> before the matcher sees it, so the escaped
    /// <c>/generate/a%20b%2Fc</c>, the unescaped <c>/generate/a%20b/c</c> and the double-escaped
    /// <c>/generate/a%2520b%252Fc</c> all arrive as <c>/generate/a b/c</c> — and all three match.
    /// Escaping is not observable here at any level: not the reserved slash, and not how many times it
    /// was encoded. That property is a client property (<c>Uri.EscapeDataString</c> in
    /// <c>SpeechmaticsSpeechSynthesizer</c>) and a route-level vendor question, and it belongs with the
    /// wire-conformance work rather than being faked green.
    /// </para>
    /// <para>
    /// What the assertion below still pins is therefore narrower than its first draft claimed: the
    /// voice's characters reach the route intact. A client that truncated the voice at the reserved
    /// character, dropped part of it or substituted something else would produce a different decoded
    /// path and fail to match. A client that stopped escaping would <em>not</em> — that arm was
    /// asserted here until the measurement above refuted it.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task SynthesizeAsync_ShouldCarryTheVoiceIntact_WhenItContainsUriReservedCharacters()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedBytes(
            SynthesisRequest("/generate/a b/c"), RecordedResponse, RecordedMediaType);
        var synth = SynthesizerFor(server, o => o.Voice = "a b/c");

        var act = async () => await synth
            .SynthesizeAsync("hola", AudioFormat.Slin16Mono8kHz)
            .ToListAsync();

        await act.Should().NotThrowAsync();
        server.UnmatchedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task SynthesizeAsync_ShouldYieldRecordedAudioIntact_WhenChunked()
    {
        // The point of the recording: real WAV bytes from the vendor traverse the read loop, which
        // 10 000 bytes of a counting pattern could not exercise. Frame boundaries are deliberately
        // not asserted — the client yields whatever Stream.ReadAsync returned, and over a chunked
        // response that does not align to the buffer. What IS asserted is that the capture's length
        // is not buffer-aligned, so at least one partial chunk must reach the consumer.
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedBytes(SynthesisRequest(), RecordedResponse, RecordedMediaType);
        var expected = ProviderRecordings.Locate().ReadBytes(RecordedResponse);
        var synth = SynthesizerFor(server);

        var chunks = await synth.SynthesizeAsync("hola", AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        (expected.Length % ChunkSize).Should().NotBe(0, "the capture must not be chunk-aligned");
        chunks.Should().HaveCountGreaterThan(1, "the response must actually be chunked");
        chunks.Should().OnlyContain(c => c.Length > 0 && c.Length <= ChunkSize);
        chunks.Should().Contain(c => c.Length != ChunkSize, "a partial chunk must reach the consumer");
        chunks.SelectMany(c => c.ToArray()).Should().Equal(expected,
            "chunking must not alter a single byte of the vendor's audio");
    }

    [Fact]
    public async Task SynthesizeAsync_ShouldNotMatch_WhenBearerTokenIsWrong()
    {
        // Strict matching (ADR-0041 D1) turns a silent pass into a failure: the retired fake read the
        // Authorization header but answered 200 whatever it said.
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedBytes(SynthesisRequest(), RecordedResponse, RecordedMediaType);
        var synth = SynthesizerFor(server, o => o.ApiKey = "wrong-key");

        var act = async () => await synth
            .SynthesizeAsync("hola", AudioFormat.Slin16Mono8kHz)
            .ToListAsync();

        (await act.Should().ThrowAsync<SpeechProviderFailureException>())
            .Which.Code.Should().Be("404", "the substrate answers a request no stub matches with 404");
        server.UnmatchedRequests.Should().ContainSingle();
    }

    [Fact]
    public async Task SynthesizeAsync_ShouldThrow_WhenProviderReturnsError()
    {
        await using var server = HttpProviderMockServer.Start();
        server.Stub(SynthesisRequest(), HttpProviderResponse.Status(HttpStatusCode.Unauthorized));
        var synth = SynthesizerFor(server);

        var act = async () => await synth
            .SynthesizeAsync("fail", AudioFormat.Slin16Mono8kHz)
            .ToListAsync();

        (await act.Should().ThrowAsync<SpeechProviderFailureException>())
            .Which.Code.Should().Be("401");
    }

    /// <summary>
    /// A rejected credential reaches the caller as the typed provider failure carrying the status.
    /// </summary>
    /// <remarks>
    /// No recorded error reply exists for this surface, and the vendor's text-to-speech documentation
    /// (docs.speechmatics.com, text-to-speech quickstart) documents no error status or body. The
    /// fixture is therefore a bare 401, the status an HTTP API answers to a rejected bearer
    /// credential; the test pins the mapping, not a vendor-specific body.
    /// </remarks>
    [Fact]
    public async Task SynthesizeAsync_ShouldThrowProviderFailureCarryingTheStatus_WhenTheVendorRejectsTheRequest()
    {
        await using var server = HttpProviderMockServer.Start();
        server.Stub(SynthesisRequest(), HttpProviderResponse.Status(HttpStatusCode.Unauthorized));
        var synth = SynthesizerFor(server);

        var act = async () => await synth
            .SynthesizeAsync("hola", AudioFormat.Slin16Mono8kHz)
            .ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Provider.Should().Be("Speechmatics");
        failure.Signal.Should().Be(SpeechProviderFailureSignal.HttpStatus);
        failure.Code.Should().Be("401");
        failure.InnerException.Should().BeOfType<HttpRequestException>()
            .Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// The reply body goes into the exception message, and an exception message ends up in logs. A
    /// vendor (or a proxy in front of it) that echoes the credential back must not put it there: this
    /// pins that the bearer key this synthesizer sends is the one masked.
    /// </summary>
    [Fact]
    public async Task SynthesizeAsync_ShouldMaskTheCredential_WhenTheRejectionEchoesIt()
    {
        const string echoedBody = "rejected credential " + ApiKey + " for this request";
        await using var server = HttpProviderMockServer.Start();
        server.Stub(SynthesisRequest(), HttpProviderResponse.Text(echoedBody, "text/plain", HttpStatusCode.Unauthorized));
        var synth = SynthesizerFor(server);

        var act = async () => await synth
            .SynthesizeAsync("hola", AudioFormat.Slin16Mono8kHz).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Code.Should().Be("401");
        failure.Message.Should().NotContain(ApiKey);
        failure.Message.Should().Contain("rejected credential [redacted] for this request");
    }

    /// <summary>
    /// A reply whose connection dies mid-body is a provider failure, never a raw I/O exception the
    /// contract does not list: the status line and the first bytes arrived, the rest of the clip never
    /// did, so the failure is the transport, with no code.
    /// </summary>
    [Fact]
    public async Task SynthesizeAsync_ShouldThrowTransportFailure_WhenTheReplyIsCutOffMidBody()
    {
        await using var cutOff = CutOffReplyEndpoint.Start();
        using var http = new HttpClient();
        var synth = SynthesizerAt(cutOff.BaseAddress, http);

        var act = async () => await synth
            .SynthesizeAsync("hello", AudioFormat.Slin16Mono16kHz, TestContext.Current.CancellationToken).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Provider.Should().Be("Speechmatics");
        failure.Signal.Should().Be(SpeechProviderFailureSignal.Transport);
        failure.Code.Should().BeNull("the status was a success; what failed is the body that never ended");
        failure.InnerException.Should().BeAssignableTo<IOException>("the HTTP client's own read failure is the evidence");
    }

    private static SpeechmaticsSpeechSynthesizer SynthesizerAt(Uri origin, HttpClient http) =>
        new(Options.Create(ValidOptions), http, origin.ToString().TrimEnd('/'));

    /// <summary>
    /// A request whose connection is refused got no HTTP answer, and it is still a provider failure:
    /// the caller catches the one documented type, with the transport signal, no code (no status
    /// arrived), and the HTTP client's own exception inside.
    /// </summary>
    [Fact]
    public async Task SynthesizeAsync_ShouldThrowTransportFailure_WhenTheConnectionIsRefused()
    {
        using var http = new HttpClient();
        var synth = SynthesizerAt(NoHttpAnswerEndpoint.RefusedOrigin(), http);

        var act = async () => await synth
            .SynthesizeAsync("hello", AudioFormat.Slin16Mono16kHz, TestContext.Current.CancellationToken).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Provider.Should().Be("Speechmatics");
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
    public async Task SynthesizeAsync_ShouldThrowTransportFailure_WhenNoAnswerArrivesWithinTheClientTimeout()
    {
        await using var silent = NoHttpAnswerEndpoint.StartSilent();
        using var http = NoHttpAnswerEndpoint.ClientWithShortTimeout();
        var synth = SynthesizerAt(silent.BaseAddress, http);

        var act = async () => await synth
            .SynthesizeAsync("hello", AudioFormat.Slin16Mono16kHz, TestContext.Current.CancellationToken).ToListAsync();

        var failure = (await act.Should().ThrowAsync<SpeechProviderFailureException>()).Which;
        failure.Provider.Should().Be("Speechmatics");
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
    public async Task SynthesizeAsync_ShouldThrowOperationCanceled_WhenTheCallerCancelsARequestWithNoAnswer()
    {
        await using var silent = NoHttpAnswerEndpoint.StartSilent();
        using var http = NoHttpAnswerEndpoint.ClientWithoutTimeout();
        var synth = SynthesizerAt(silent.BaseAddress, http);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var run = synth.SynthesizeAsync("hello", AudioFormat.Slin16Mono16kHz, cts.Token).ToListAsync(CancellationToken.None).AsTask();
        await silent.Accepted.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await cts.CancelAsync();

        var act = async () => await run;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// <c>ADR-0050</c> E5 on the HTTP transport: a request that succeeds but carries no audio must
    /// reach the caller as <see cref="SpeechProviderEmptyResultException"/>, not as a stream that
    /// simply ends.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>What this arm is and is not.</strong> It closes a gap in a contract this package
    /// publishes — the promise is declared in <c>SpeechSynthesizer.SynthesizeAsync</c>'s XML docs and
    /// was honoured by the other five synthesizers and not this one. It is <em>not</em> a
    /// reproduction of a failure the vendor is currently observed to produce: probed on 2026-08-18,
    /// the live route never answered with an empty body — the smallest response seen was a 44-byte
    /// RIFF header plus 7 680 bytes of data. The stub below is therefore a contract fixture, and
    /// saying so is the point; a test that implied "the vendor does this" would be claiming a
    /// measurement nobody took.
    /// </para>
    /// <para>
    /// The other HTTP outcome is a different exception: a non-2xx status raises
    /// <see cref="SpeechProviderFailureException"/> carrying that status (the tests above), because
    /// the provider said why. Here it said nothing.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task SynthesizeAsync_ShouldThrowEmptyResult_WhenTheResponseSucceedsWithNoAudio()
    {
        await using var server = HttpProviderMockServer.Start();
        server.Stub(SynthesisRequest(), HttpProviderResponse.Bytes([], RecordedMediaType));
        var synth = SynthesizerFor(server);

        var act = async () => await synth
            .SynthesizeAsync("silence", AudioFormat.Slin16Mono8kHz)
            .ToListAsync();

        var empty = (await act.Should().ThrowAsync<SpeechProviderEmptyResultException>()).Which;
        empty.Should().NotBeOfType<SpeechProviderFailureException>(
            "the request succeeded — the response merely carried no audio");
        empty.Provider.Should().Be("Speechmatics");
        server.UnmatchedRequests.Should().BeEmpty("the request itself was well-formed");
    }

    /// <summary>
    /// The other half of E5: <c>text</c> that carries no speech yields nothing <em>without asking the
    /// provider for anything</em>. Asserted through the substrate seeing no request at all — matched
    /// or otherwise — which is also the negative control: delete the guard and this goes red, because
    /// a request would appear.
    /// </summary>
    /// <remarks>
    /// This half does reproduce a live defect. Probed on 2026-08-18, <c>POST /generate/{voice}</c>
    /// answers whitespace text <c>200 audio/wav</c> with 7 724 bytes carrying 0.24 s of audible
    /// audio — so before the guard, a caller the contract promised silence was billed for a request
    /// and handed speech. The stub is armed with the normal recorded response precisely so the test
    /// cannot pass by accident: if a request were issued it would match and yield audio.
    /// </remarks>
    [Fact]
    public async Task SynthesizeAsync_ShouldYieldNothingWithoutRequesting_WhenTextIsWhitespace()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedBytes(SynthesisRequest(), RecordedResponse, RecordedMediaType);
        var synth = SynthesizerFor(server);

        var chunks = await synth.SynthesizeAsync("   ", AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        chunks.Should().BeEmpty();
        server.ReceivedRequests.Should().BeEmpty("no request should have been issued at all");
        server.UnmatchedRequests.Should().BeEmpty("not an unmatched one either");
    }

    /// <summary>
    /// The precedence <c>streaming-session-lifecycle</c> states: a requested cancellation outranks
    /// the empty-input shortcut. This synthesizer takes the shortcut first, so a caller who has
    /// already cancelled receives an empty sequence — the same answer it would get for "nothing to
    /// say", and the SDK offers no other signal that would let it tell the two apart.
    /// </summary>
    /// <remarks>
    /// The stub above stays armed for the same reason the whitespace test arms it: if the guard
    /// were moved too far and a request were issued, it would match and yield audio rather than
    /// fail as an unmatched request. The token goes to the subject and
    /// <see cref="CancellationToken.None"/> to the enumerator, so the exception asserted here came
    /// out of <c>SynthesizeAsync</c> and not out of the consumer standing in for it (ADR-0052 F3).
    /// </remarks>
    [Fact]
    public async Task SynthesizeAsync_ShouldThrowOperationCanceled_WhenTextIsWhitespaceAndTokenAlreadyCancelled()
    {
        await using var server = HttpProviderMockServer.Start();
        server.StubRecordedBytes(SynthesisRequest(), RecordedResponse, RecordedMediaType);
        var synth = SynthesizerFor(server);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await synth
            .SynthesizeAsync("   ", AudioFormat.Slin16Mono8kHz, cts.Token)
            .ToListAsync(CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        server.ReceivedRequests.Should().BeEmpty("the cancellation is observed before any request is issued");
        server.UnmatchedRequests.Should().BeEmpty("not an unmatched one either");
    }

    [Fact]
    public void RecordedCapture_ShouldBeTheWavItsSidecarDescribes_WhenReadFromRecordingsTree()
    {
        // Fixture-integrity fence. The stub is only as good as what is on disk: re-save the capture
        // or swap it for something smaller and the suite would keep passing while quietly testing
        // less. Both numbers below are the sidecar's.
        var audio = ProviderRecordings.Locate().ReadBytes(RecordedResponse);

        audio.Should().HaveCount(RecordedLength, "the sidecar records this exact length");
        (audio.Length % ChunkSize).Should().NotBe(0);
        Encoding.ASCII.GetString(audio, 0, 4).Should().Be("RIFF");
        Encoding.ASCII.GetString(audio, 8, 4).Should().Be("WAVE",
            "the vendor declared audio/wav and the bytes must actually be one");
    }
}
