using System.Text.Json;
using Verbara.Sdk;
using Verbara.Sdk.Ari.Client;

namespace Verbara.Sdk.Ari.Resources;

/// <summary>ARI Endpoints resource - REST operations on endpoints.</summary>
public sealed class AriEndpointsResource : IAriEndpointsResource
{
    private readonly HttpClient _http;

    internal AriEndpointsResource(HttpClient http)
    {
        _http = http;
    }

    public async ValueTask<AriEndpoint[]> ListAsync(CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync("endpoints", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriEndpointArray) ?? [];
    }

    public async ValueTask<AriEndpoint> GetAsync(string tech, string resource, CancellationToken cancellationToken = default)
    {
        var url = $"endpoints/{Uri.EscapeDataString(tech)}/{Uri.EscapeDataString(resource)}";
        var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("endpoint", $"{tech}/{resource}").ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriEndpoint)!;
    }

    public async ValueTask<AriEndpoint[]> ListByTechAsync(string tech, CancellationToken cancellationToken = default)
    {
        var url = $"endpoints/{Uri.EscapeDataString(tech)}";
        var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("endpoint", tech).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriEndpointArray) ?? [];
    }

    public async ValueTask SendMessageAsync(string destination, string from, string? body = null, CancellationToken cancellationToken = default)
    {
        var url = $"endpoints/sendMessage?to={Uri.EscapeDataString(destination)}&from={Uri.EscapeDataString(from)}";
        if (body is not null) url += $"&body={Uri.EscapeDataString(body)}";
        using var request = new HttpRequestMessage(HttpMethod.Put, url);
        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
    }

    public async ValueTask SendMessageToEndpointAsync(string tech, string resource, string from, string? body = null, CancellationToken cancellationToken = default)
    {
        var url = $"endpoints/{Uri.EscapeDataString(tech)}/{Uri.EscapeDataString(resource)}/sendMessage?from={Uri.EscapeDataString(from)}";
        if (body is not null) url += $"&body={Uri.EscapeDataString(body)}";
        using var request = new HttpRequestMessage(HttpMethod.Put, url);
        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
    }
}
