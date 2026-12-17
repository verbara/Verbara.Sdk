using System.Text.Json;
using Verbara.Sdk;
using Verbara.Sdk.Ari.Client;

namespace Verbara.Sdk.Ari.Resources;

/// <summary>ARI Channels resource - REST operations on channels.</summary>
public sealed class AriChannelsResource : IAriChannelsResource
{
    private readonly HttpClient _http;
    private readonly AriClientOptions _options;

    internal AriChannelsResource(HttpClient http, AriClientOptions options)
    {
        _http = http;
        _options = options;
    }

    public async ValueTask<AriChannel[]> ListAsync(CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync("channels", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriChannelArray) ?? [];
    }

    public async ValueTask<AriChannel> CreateAsync(string endpoint, string? app = null, CancellationToken cancellationToken = default)
    {
        var appName = app ?? _options.Application;
        var url = $"channels?endpoint={Uri.EscapeDataString(endpoint)}&app={Uri.EscapeDataString(appName)}";
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriChannel)!;
    }

    public async ValueTask<AriChannel> GetAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync($"channels/{Uri.EscapeDataString(channelId)}", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriChannel)!;
    }

    public async ValueTask HangupAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.DeleteAsync($"channels/{Uri.EscapeDataString(channelId)}", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask<AriChannel> OriginateAsync(string endpoint, string? extension = null, string? context = null, CancellationToken cancellationToken = default)
    {
        // Asterisk reads app and extension as exclusive, and app wins: with both, the channel enters Stasis and never runs
        // the dialplan (measured on six images, 18/18 each). So a caller who names an extension gets the dialplan.
        var url = $"channels?endpoint={Uri.EscapeDataString(endpoint)}";
        if (extension is null) url += $"&app={Uri.EscapeDataString(_options.Application)}";
        else url += $"&extension={Uri.EscapeDataString(extension)}";
        if (context is not null) url += $"&context={Uri.EscapeDataString(context)}";

        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriChannel)!;
    }

    public async ValueTask RingAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.PostAsync($"channels/{Uri.EscapeDataString(channelId)}/ring", null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask ProgressAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.PostAsync($"channels/{Uri.EscapeDataString(channelId)}/progress", null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask AnswerAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.PostAsync($"channels/{Uri.EscapeDataString(channelId)}/answer", null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask<AriChannel> CreateExternalMediaAsync(string app, string externalHost, string format,
        string? encapsulation = null, string? transport = null, string? connectionType = null,
        string? direction = null, string? data = null, string? channelId = null,
        CancellationToken cancellationToken = default)
    {
        var url = ExternalMediaUrl(app, externalHost, format, encapsulation, transport, connectionType, direction, data, channelId);

        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriChannel)!;
    }

    /// <summary>Create an external media channel from a request whose parameters are named. POST /channels/externalMedia</summary>
    /// <remarks>
    /// <see cref="AriExternalMediaRequest.TransportData"/> is sent as the <c>transport_data</c> query parameter, escaped and
    /// otherwise as given. <see cref="AriExternalMediaRequest.Variables"/>, when it holds an entry, is sent as the body
    /// <c>{"variables":{…}}</c> with <c>Content-Type: application/json</c>. With neither, the request is the one
    /// <see cref="CreateExternalMediaAsync(string, string, string, string?, string?, string?, string?, string?, string?, CancellationToken)"/>
    /// sends for the same values: no <c>transport_data</c> and no body.
    /// </remarks>
    /// <param name="request">The parameters of the create.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public async ValueTask<AriChannel> CreateExternalMediaAsync(AriExternalMediaRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = ExternalMediaUrl(request.App, request.ExternalHost, request.Format, request.Encapsulation, request.Transport,
            request.ConnectionType, request.Direction, request.Data, request.ChannelId);
        // Escaped like every other value: f(json) leaves as f%28json%29, which Asterisk decodes back to f(json).
        if (request.TransportData is not null) url += $"&transport_data={Uri.EscapeDataString(request.TransportData)}";

        // No body without an entry, so the request stays the shipped overload's. The values are never logged.
        using var body = request.Variables is { Count: > 0 } variables ? VariablesBody(variables) : null;
        var response = await _http.PostAsync(url, body, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriChannel)!;
    }

    private static string ExternalMediaUrl(string app, string externalHost, string format, string? encapsulation,
        string? transport, string? connectionType, string? direction, string? data, string? channelId)
    {
        var url = $"channels/externalMedia?app={Uri.EscapeDataString(app)}&external_host={Uri.EscapeDataString(externalHost)}&format={Uri.EscapeDataString(format)}";
        if (encapsulation is not null) url += $"&encapsulation={Uri.EscapeDataString(encapsulation)}";
        if (transport is not null) url += $"&transport={Uri.EscapeDataString(transport)}";
        if (connectionType is not null) url += $"&connection_type={Uri.EscapeDataString(connectionType)}";
        if (direction is not null) url += $"&direction={Uri.EscapeDataString(direction)}";
        if (data is not null) url += $"&data={Uri.EscapeDataString(data)}";
        // camelCase, alone among the snake_case siblings above — that is how Asterisk spells this one,
        // and it is not a typo. Asterisk ignores a query parameter it does not recognise rather than
        // rejecting it, so a misspelling here would drop the channel id with an HTTP 200 and no
        // symptom until a lookup missed. Verbara.Sdk.Ari.Tests asserts the literal "channelId=".
        if (channelId is not null) url += $"&channelId={Uri.EscapeDataString(channelId)}";
        return url;
    }

    // {"variables":{"K":"V",…}} as UTF-8 bytes, with Content-Type application/json and no charset parameter: the shape a
    // measured create carried. ByteArrayContent, so Content-Length is set from the bytes.
    private static ByteArrayContent VariablesBody(IReadOnlyDictionary<string, string> variables)
    {
        var content = new ByteArrayContent(
            JsonSerializer.SerializeToUtf8Bytes(new AriExternalMediaBody(variables), AriRequestJsonContext.Default.AriExternalMediaBody));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return content;
    }

    public async ValueTask<AriVariable> GetVariableAsync(string channelId, string variable, CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync($"channels/{Uri.EscapeDataString(channelId)}/variable?variable={Uri.EscapeDataString(variable)}", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriVariable)!;
    }

    public async ValueTask SetVariableAsync(string channelId, string variable, string value, CancellationToken cancellationToken = default)
    {
        var response = await _http.PostAsync($"channels/{Uri.EscapeDataString(channelId)}/variable?variable={Uri.EscapeDataString(variable)}&value={Uri.EscapeDataString(value)}", null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask HoldAsync(string channelId, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"channels/{Uri.EscapeDataString(channelId)}/hold");
        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask UnholdAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.DeleteAsync($"channels/{Uri.EscapeDataString(channelId)}/hold", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask MuteAsync(string channelId, string? direction = null, CancellationToken cancellationToken = default)
    {
        // Asterisk declares direction optional (default both) but answers 400 without it, so null sends both.
        var url = $"channels/{Uri.EscapeDataString(channelId)}/mute?direction={Uri.EscapeDataString(direction ?? "both")}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask UnmuteAsync(string channelId, string? direction = null, CancellationToken cancellationToken = default)
    {
        // As MuteAsync: Asterisk answers 400 to an unmute without direction, so null sends both.
        var url = $"channels/{Uri.EscapeDataString(channelId)}/mute?direction={Uri.EscapeDataString(direction ?? "both")}";
        var response = await _http.DeleteAsync(url, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask SendDtmfAsync(string channelId, string dtmf, int? before = null, int? between = null, int? duration = null, int? after = null, CancellationToken cancellationToken = default)
    {
        var url = $"channels/{Uri.EscapeDataString(channelId)}/dtmf?dtmf={Uri.EscapeDataString(dtmf)}";
        if (before is not null) url += $"&before={before}";
        if (between is not null) url += $"&between={between}";
        if (duration is not null) url += $"&duration={duration}";
        if (after is not null) url += $"&after={after}";
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask<AriPlayback> PlayAsync(string channelId, string media, string? lang = null, int? offsetms = null, int? skipms = null, string? playbackId = null, CancellationToken cancellationToken = default)
    {
        var url = $"channels/{Uri.EscapeDataString(channelId)}/play?media={Uri.EscapeDataString(media)}";
        if (lang is not null) url += $"&lang={Uri.EscapeDataString(lang)}";
        if (offsetms is not null) url += $"&offsetms={offsetms}";
        if (skipms is not null) url += $"&skipms={skipms}";
        if (playbackId is not null) url += $"&playbackId={Uri.EscapeDataString(playbackId)}";
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriPlayback)!;
    }

    public async ValueTask<AriLiveRecording> RecordAsync(string channelId, string name, string format, int? maxDurationSeconds = null, int? maxSilenceSeconds = null, string? ifExists = null, bool? beep = null, string? terminateOn = null, CancellationToken cancellationToken = default)
    {
        var url = $"channels/{Uri.EscapeDataString(channelId)}/record?name={Uri.EscapeDataString(name)}&format={Uri.EscapeDataString(format)}";
        if (maxDurationSeconds is not null) url += $"&maxDurationSeconds={maxDurationSeconds}";
        if (maxSilenceSeconds is not null) url += $"&maxSilenceSeconds={maxSilenceSeconds}";
        if (ifExists is not null) url += $"&ifExists={Uri.EscapeDataString(ifExists)}";
        if (beep is not null) url += $"&beep={beep.Value.ToString().ToLowerInvariant()}";
        if (terminateOn is not null) url += $"&terminateOn={Uri.EscapeDataString(terminateOn)}";
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriLiveRecording)!;
    }

    public async ValueTask<AriChannel> SnoopAsync(string channelId, string app, string? spy = null, string? whisper = null, string? snoopId = null, CancellationToken cancellationToken = default)
    {
        var url = $"channels/{Uri.EscapeDataString(channelId)}/snoop?app={Uri.EscapeDataString(app)}";
        if (spy is not null) url += $"&spy={Uri.EscapeDataString(spy)}";
        if (whisper is not null) url += $"&whisper={Uri.EscapeDataString(whisper)}";
        if (snoopId is not null) url += $"&snoopId={Uri.EscapeDataString(snoopId)}";
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriChannel)!;
    }

    public async ValueTask RedirectAsync(string channelId, string endpoint, CancellationToken cancellationToken = default)
    {
        var response = await _http.PostAsync($"channels/{Uri.EscapeDataString(channelId)}/redirect?endpoint={Uri.EscapeDataString(endpoint)}", null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask ContinueAsync(string channelId, string? context = null, string? extension = null, int? priority = null, string? label = null, CancellationToken cancellationToken = default)
    {
        var url = $"channels/{Uri.EscapeDataString(channelId)}/continue";
        var sep = '?';
        if (context is not null) { url += $"{sep}context={Uri.EscapeDataString(context)}"; sep = '&'; }
        if (extension is not null) { url += $"{sep}extension={Uri.EscapeDataString(extension)}"; sep = '&'; }
        if (priority is not null) { url += $"{sep}priority={priority}"; sep = '&'; }
        if (label is not null) { url += $"{sep}label={Uri.EscapeDataString(label)}"; }
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask<AriChannel> CreateWithoutDialAsync(string endpoint, string app, string? channelId = null, string? otherChannelId = null, string? originator = null, IReadOnlyDictionary<string, string>? variables = null, CancellationToken cancellationToken = default)
    {
        var sb = new System.Text.StringBuilder("channels/create?endpoint=")
            .Append(Uri.EscapeDataString(endpoint))
            .Append("&app=")
            .Append(Uri.EscapeDataString(app));
        if (channelId is not null) sb.Append("&channelId=").Append(Uri.EscapeDataString(channelId));
        if (otherChannelId is not null) sb.Append("&otherChannelId=").Append(Uri.EscapeDataString(otherChannelId));
        if (originator is not null) sb.Append("&originator=").Append(Uri.EscapeDataString(originator));

        // Asterisk ignores variables in the query of this route (the create returns 200 and the variable stays unset);
        // it reads them from a JSON body. No body without an entry, so that request stays the one sent before. The
        // values are never logged.
        using var body = variables is { Count: > 0 } ? VariablesBody(variables) : null;
        var response = await _http.PostAsync(sb.ToString(), body, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriChannel)!;
    }

    public async ValueTask MoveAsync(string channelId, string app, string? appArgs = null, CancellationToken cancellationToken = default)
    {
        var url = $"channels/{Uri.EscapeDataString(channelId)}/move?app={Uri.EscapeDataString(app)}";
        if (appArgs is not null) url += $"&appArgs={Uri.EscapeDataString(appArgs)}";
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask DialAsync(string channelId, string? caller = null, int? timeout = null, CancellationToken cancellationToken = default)
    {
        var url = $"channels/{Uri.EscapeDataString(channelId)}/dial";
        var sep = '?';
        if (caller is not null) { url += $"{sep}caller={Uri.EscapeDataString(caller)}"; sep = '&'; }
        if (timeout is not null) { url += $"{sep}timeout={timeout}"; }
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask<AriRtpStats> GetRtpStatisticsAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync($"channels/{Uri.EscapeDataString(channelId)}/rtp_statistics", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, AriJsonContext.Default.AriRtpStats)!;
    }

    public async ValueTask SilenceAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.PostAsync($"channels/{Uri.EscapeDataString(channelId)}/silence", null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask StopSilenceAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.DeleteAsync($"channels/{Uri.EscapeDataString(channelId)}/silence", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask StartMohAsync(string channelId, string? mohClass = null, CancellationToken cancellationToken = default)
    {
        var url = $"channels/{Uri.EscapeDataString(channelId)}/moh";
        if (mohClass is not null) url += $"?mohClass={Uri.EscapeDataString(mohClass)}";
        var response = await _http.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask StopMohAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.DeleteAsync($"channels/{Uri.EscapeDataString(channelId)}/moh", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }

    public async ValueTask StopRingAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var response = await _http.DeleteAsync($"channels/{Uri.EscapeDataString(channelId)}/ring", cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync("channel", channelId).ConfigureAwait(false);
    }
}
