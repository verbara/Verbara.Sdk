using System.Net.Http.Headers;
using System.Text.Json;
using Verbara.Sdk.Audio;
using Verbara.Sdk.VoiceAi.Internal;
using Verbara.Sdk.VoiceAi.Stt.Internal;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.VoiceAi.Stt.Whisper;

/// <summary>
/// OpenAI Whisper REST STT provider. Drains all audio frames into a WAV buffer,
/// then sends a single multipart POST request to the Whisper API.
/// </summary>
public sealed class WhisperSpeechRecognizer : SpeechRecognizer
{
    private readonly WhisperOptions _options;
    private readonly HttpClient _http;

    /// <inheritdoc />
    public override string ProviderName => "Whisper";

    /// <summary>Initializes a new instance for production use with DI-managed HttpClient.</summary>
    public WhisperSpeechRecognizer(IOptions<WhisperOptions> options, HttpClient http)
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
        var wavBytes = AddWavHeaderStatic(pcmData, format);

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(wavBytes), "file", "audio.wav");
        form.Add(new StringContent(_options.Model), "model");
        form.Add(new StringContent(_options.Language), "language");

        using var req = new HttpRequestMessage(HttpMethod.Post, _options.Endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        req.Content = form;

        using var resp = await ProviderHttpStatus.SendAsync(
            ProviderName, _http, req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        await ProviderHttpStatus.EnsureSuccessAsync(ProviderName, resp, _options.ApiKey, ct).ConfigureAwait(false);

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var result = DecodeReply(ProviderName, json);

        // A null response root is outside the member fence and represents no recognition result.
        if (!string.IsNullOrEmpty(result?.Text))
            yield return new SpeechRecognitionResult(result.Text, 1.0f, true, TimeSpan.Zero);
    }

    /// <summary>
    /// Decodes the reply body both Whisper recognizers share. A body this client cannot read is the
    /// failed recognition, reported with the body verbatim; only the decode is guarded.
    /// </summary>
    internal static WhisperTranscriptionResponse? DecodeReply(string provider, string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, SttJsonReadOptions.For<WhisperTranscriptionResponse>.TypeInfo);
        }
        catch (JsonException ex)
        {
            throw SttHttpReply.Unreadable(provider, json, ex);
        }
    }

    private static async Task<byte[]> DrainFramesAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> frames, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await foreach (var frame in frames.WithCancellation(ct).ConfigureAwait(false))
            ms.Write(frame.Span);
        return ms.ToArray();
    }

    internal static byte[] AddWavHeaderStatic(byte[] pcmData, AudioFormat format)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        int sampleRate = format.SampleRate;
        short channels = (short)format.Channels;
        short bitsPerSample = (short)format.BitsPerSample;
        int byteRate = sampleRate * channels * bitsPerSample / 8;
        short blockAlign = (short)(channels * bitsPerSample / 8);

        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + pcmData.Length);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(pcmData.Length);
        bw.Write(pcmData);
        return ms.ToArray();
    }
}
