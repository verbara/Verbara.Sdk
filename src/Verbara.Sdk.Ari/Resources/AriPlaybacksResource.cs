using System.Text.Json;
using Verbara.Sdk;
using Verbara.Sdk.Ari.Client;

namespace Verbara.Sdk.Ari.Resources;

/// <summary>ARI Playbacks resource - REST operations on playbacks.</summary>
public sealed class AriPlaybacksResource : IAriPlaybacksResource
{
    private readonly HttpClient _http;

    internal AriPlaybacksResource(HttpClient http)
    {
        _http = http;
    }

    public async ValueTask<AriPlayback> GetAsync(string playbackId, CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync($"playbacks/{Uri.EscapeDataString(playbackId)}", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("playback", playbackId).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriPlayback)!;
    }

    public async ValueTask StopAsync(string playbackId, CancellationToken cancellationToken = default)
    {
        var response = await _http.DeleteAsync($"playbacks/{Uri.EscapeDataString(playbackId)}", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("playback", playbackId).ConfigureAwait(false);
    }

    public async ValueTask ControlAsync(string playbackId, string operation, CancellationToken cancellationToken = default)
    {
        var url = $"playbacks/{Uri.EscapeDataString(playbackId)}/control?operation={Uri.EscapeDataString(operation)}";
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("playback", playbackId).ConfigureAwait(false);
    }
}
