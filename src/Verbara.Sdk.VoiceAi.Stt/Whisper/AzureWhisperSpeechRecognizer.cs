using Verbara.Sdk.Audio;
using Verbara.Sdk.VoiceAi.Internal;
using Verbara.Sdk.VoiceAi.Stt.Internal;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.VoiceAi.Stt.Whisper;

/// <summary>
/// Azure OpenAI Whisper REST STT provider. Uses api-key header authentication
/// and Azure-specific deployment URLs.
/// </summary>
public sealed class AzureWhisperSpeechRecognizer : SpeechRecognizer
{
    private readonly AzureWhisperOptions _options;
    private readonly HttpClient _http;

    /// <inheritdoc />
    public override string ProviderName => "AzureWhisper";

    /// <summary>Initializes a new instance for production use with DI-managed HttpClient.</summary>
    public AzureWhisperSpeechRecognizer(IOptions<AzureWhisperOptions> options, HttpClient http)
    {
        _options = options.Value;
        _http = http;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<SpeechRecognitionResult> StreamAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> audioFrames,
        AudioFormat format,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        // Deterministic cancellation contract (test-determinism fence): observe the token
        // at iterator entry so a pre-cancelled token throws before any provider request is
        // issued, independent of scheduling/mock latency.
        ct.ThrowIfCancellationRequested();

        var pcmData = await DrainFramesAsync(audioFrames, ct).ConfigureAwait(false);
        var wavBytes = WhisperSpeechRecognizer.AddWavHeaderStatic(pcmData, format);

        var uri = new Uri($"{_options.Endpoint.ToString().TrimEnd('/')}/{_options.Deployment}" +
            $"/audio/transcriptions?api-version={_options.ApiVersion}");

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(wavBytes), "file", "audio.wav");
        form.Add(new StringContent("whisper-1"), "model");

        using var req = new HttpRequestMessage(HttpMethod.Post, uri);
        req.Headers.Add("api-key", _options.ApiKey);
        req.Content = form;

        using var resp = await ProviderHttpStatus.SendAsync(
            ProviderName, _http, req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        await ProviderHttpStatus.EnsureSuccessAsync(ProviderName, resp, _options.ApiKey, ct).ConfigureAwait(false);

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var result = WhisperSpeechRecognizer.DecodeReply(ProviderName, json);

        // A null response root is outside the member fence and represents no recognition result.
        if (!string.IsNullOrEmpty(result?.Text))
            yield return new SpeechRecognitionResult(result.Text, 1.0f, true, TimeSpan.Zero);
    }

    private static async Task<byte[]> DrainFramesAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> frames, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await foreach (var frame in frames.WithCancellation(ct).ConfigureAwait(false))
            ms.Write(frame.Span);
        return ms.ToArray();
    }
}
