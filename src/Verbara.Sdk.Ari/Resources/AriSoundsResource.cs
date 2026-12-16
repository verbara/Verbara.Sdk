using System.Text.Json;
using Verbara.Sdk;
using Verbara.Sdk.Ari.Client;

namespace Verbara.Sdk.Ari.Resources;

/// <summary>ARI Sounds resource - REST operations on sounds.</summary>
public sealed class AriSoundsResource : IAriSoundsResource
{
    private readonly HttpClient _http;

    internal AriSoundsResource(HttpClient http)
    {
        _http = http;
    }

    public async ValueTask<AriSound[]> ListAsync(CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync("sounds", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriSoundArray) ?? [];
    }

    public async ValueTask<AriSound> GetAsync(string soundId, CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync($"sounds/{Uri.EscapeDataString(soundId)}", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("sound", soundId).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriSound)!;
    }
}
