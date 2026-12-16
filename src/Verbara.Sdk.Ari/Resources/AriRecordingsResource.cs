using System.Text.Json;
using Verbara.Sdk;
using Verbara.Sdk.Ari.Client;

namespace Verbara.Sdk.Ari.Resources;

/// <summary>ARI Recordings resource - REST operations on live and stored recordings.</summary>
public sealed class AriRecordingsResource : IAriRecordingsResource
{
    private readonly HttpClient _http;

    internal AriRecordingsResource(HttpClient http)
    {
        _http = http;
    }

    public async ValueTask<AriLiveRecording> GetLiveAsync(string recordingName, CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync($"recordings/live/{Uri.EscapeDataString(recordingName)}", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriLiveRecording)!;
    }

    public async ValueTask StopAsync(string recordingName, CancellationToken cancellationToken = default)
    {
        var response = await _http.PostAsync(
            $"recordings/live/{Uri.EscapeDataString(recordingName)}/stop", null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
    }

    public async ValueTask DeleteStoredAsync(string recordingName, CancellationToken cancellationToken = default)
    {
        var response = await _http.DeleteAsync(
            $"recordings/stored/{Uri.EscapeDataString(recordingName)}", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
    }

    public async ValueTask<AriStoredRecording[]> ListStoredAsync(CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync("recordings/stored", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriStoredRecordingArray) ?? [];
    }

    public async ValueTask<AriStoredRecording> GetStoredAsync(string recordingName, CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync($"recordings/stored/{Uri.EscapeDataString(recordingName)}", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriStoredRecording)!;
    }

    public async ValueTask<AriStoredRecording> CopyStoredAsync(string recordingName, string destinationRecordingName, CancellationToken cancellationToken = default)
    {
        var url = $"recordings/stored/{Uri.EscapeDataString(recordingName)}/copy?destinationRecordingName={Uri.EscapeDataString(destinationRecordingName)}";
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriStoredRecording)!;
    }

    public async ValueTask CancelAsync(string recordingName, CancellationToken cancellationToken = default)
    {
        var response = await _http.DeleteAsync(
            $"recordings/live/{Uri.EscapeDataString(recordingName)}", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
    }

    public async ValueTask PauseAsync(string recordingName, CancellationToken cancellationToken = default)
    {
        var response = await _http.PostAsync(
            $"recordings/live/{Uri.EscapeDataString(recordingName)}/pause", null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
    }

    public async ValueTask UnpauseAsync(string recordingName, CancellationToken cancellationToken = default)
    {
        var response = await _http.DeleteAsync(
            $"recordings/live/{Uri.EscapeDataString(recordingName)}/pause", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
    }

    public async ValueTask MuteAsync(string recordingName, CancellationToken cancellationToken = default)
    {
        var response = await _http.PostAsync(
            $"recordings/live/{Uri.EscapeDataString(recordingName)}/mute", null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
    }

    public async ValueTask UnmuteAsync(string recordingName, CancellationToken cancellationToken = default)
    {
        var response = await _http.DeleteAsync(
            $"recordings/live/{Uri.EscapeDataString(recordingName)}/mute", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
    }

    public async ValueTask<Stream> GetStoredFileAsync(string recordingName, CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync(
            $"recordings/stored/{Uri.EscapeDataString(recordingName)}/file",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("recording", recordingName).ConfigureAwait(false);
        return await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
    }
}
