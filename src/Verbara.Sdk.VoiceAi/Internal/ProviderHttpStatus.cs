using System.Globalization;
using System.Net;
using System.Text;

namespace Verbara.Sdk.VoiceAi.Internal;

/// <summary>
/// The one rule every request/response speech provider applies to its request: a request that got no
/// complete HTTP answer is a provider failure with <see cref="SpeechProviderFailureSignal.Transport"/>
/// (<see cref="SendAsync"/>, and <see cref="ReadBodyAsync"/> for a body read after the send), and a
/// status outside <c>2xx</c> is one with
/// <see cref="SpeechProviderFailureSignal.HttpStatus"/> (<see cref="EnsureSuccessAsync"/>), both raised as
/// <see cref="SpeechProviderFailureException"/>.
/// </summary>
/// <remarks>
/// <para>
/// Shared rather than restated per client for the same reason as the close-code rule: six copies of
/// "what goes into the message" is how one of them ends up logging a credential.
/// </para>
/// <para>
/// The message carries the start of the reply body, because that is where a vendor says why
/// (<c>invalid_api_key</c>, <c>API key not valid</c>). It is bounded, kept on one line, and every
/// occurrence of the client's own credential is masked: an exception message ends up in logs, and a
/// vendor or a proxy in front of it may echo the request back.
/// </para>
/// </remarks>
internal static class ProviderHttpStatus
{
    /// <summary>The most characters of the reply body the exception message carries.</summary>
    internal const int BodyExcerptLimit = 512;

    /// <summary>
    /// The most bytes of the reply body read. UTF-8 spends at most three bytes on a UTF-16 code unit,
    /// so at least three times the excerpt is read, and the excerpt and a credential that straddles its
    /// end are both decoded in full before masking, whatever the encoding width.
    /// </summary>
    internal const int BodyReadLimit = 4096;

    internal const string CredentialMask = "[redacted]";

    /// <summary>
    /// Sends the request, and raises a request that got no complete HTTP answer as a provider failure
    /// with <see cref="SpeechProviderFailureSignal.Transport"/>: no code, and the HTTP client's own
    /// exception inside.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No complete answer means the client raised <see cref="HttpRequestException"/> (a refused or
    /// reset connection, a name that does not resolve, a TLS failure), or its own timeout ended the
    /// request. The client reports that timeout as a <see cref="TaskCanceledException"/>, the type the
    /// contract keeps for the caller's cancellation, so it is told apart by the caller's token: when
    /// that token is not cancelled, the caller did not end the request, and the vendor's silence is a
    /// failure. The token is read after the exception, so when the client's timeout and the caller's
    /// cancellation race, the cancellation wins, which is the side the contract keeps.
    /// </para>
    /// <para>
    /// With <see cref="HttpCompletionOption.ResponseContentRead"/> the send also buffers the whole body,
    /// so a reply whose status line arrived and whose body was then cut off, or not finished within the
    /// client's timeout, is reported the same way, with no code: the status of an answer that never
    /// completed is not reported. The messages say so rather than claim that no status arrived.
    /// </para>
    /// <para>
    /// The reply is returned whatever its status: <see cref="EnsureSuccessAsync"/> judges it.
    /// </para>
    /// </remarks>
    /// <param name="provider">The provider name.</param>
    /// <param name="http">The client that sends the request.</param>
    /// <param name="request">The request.</param>
    /// <param name="completion">When the send completes: headers read, or the whole body buffered.</param>
    /// <param name="ct">
    /// The caller's token. Its cancellation surfaces as <see cref="OperationCanceledException"/>, never
    /// as a provider failure.
    /// </param>
    internal static async ValueTask<HttpResponseMessage> SendAsync(
        string provider,
        HttpClient http,
        HttpRequestMessage request,
        HttpCompletionOption completion,
        CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, completion, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw TransportFailure(
                provider,
                $"{provider}: the request got no complete HTTP answer (refused, unreachable, or cut off before the reply ended).",
                ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw TransportFailure(
                provider,
                $"{provider}: no complete HTTP answer arrived within the HTTP client's timeout.",
                ex);
        }
    }

    /// <summary>
    /// Reads the next bytes of a reply body the caller streams after the send, and raises a body that
    /// dies before it ends as a provider failure with <see cref="SpeechProviderFailureSignal.Transport"/>:
    /// no code, and the client's own <see cref="IOException"/> inside.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A separate method because a streaming client yields between reads, and a <c>yield return</c>
    /// cannot sit inside a <c>try</c> that has a <c>catch</c>.
    /// </para>
    /// <para>
    /// The <see cref="HttpClient.Timeout"/> does not cover these reads: with
    /// <see cref="HttpCompletionOption.ResponseHeadersRead"/> it ends once the headers arrive, so a body
    /// that stalls after them ends only when the caller's token is cancelled.
    /// </para>
    /// </remarks>
    /// <param name="provider">The provider name.</param>
    /// <param name="body">The reply body.</param>
    /// <param name="buffer">Where the bytes go.</param>
    /// <param name="ct">
    /// The caller's token. When it is cancelled, whatever the read throws surfaces unchanged, never as a
    /// provider failure.
    /// </param>
    /// <returns>The bytes read; <c>0</c> at the end of the body.</returns>
    internal static async ValueTask<int> ReadBodyAsync(
        string provider,
        Stream body,
        Memory<byte> buffer,
        CancellationToken ct)
    {
        try
        {
            return await body.ReadAsync(buffer, ct).ConfigureAwait(false);
        }
        catch (IOException ex) when (!ct.IsCancellationRequested)
        {
            throw TransportFailure(provider, $"{provider}: the reply was cut off before it ended.", ex);
        }
    }

    private static SpeechProviderFailureException TransportFailure(string provider, string message, Exception innerException)
        => new(provider, SpeechProviderFailureSignal.Transport, code: null, message, innerException);

    /// <summary>
    /// Returns when the reply's status is <c>2xx</c>; otherwise reads the start of the body and
    /// throws the provider failure.
    /// </summary>
    /// <param name="provider">The provider name.</param>
    /// <param name="response">The reply whose status is checked.</param>
    /// <param name="credential">The client's own credential, masked wherever the body repeats it.</param>
    /// <param name="ct">
    /// The caller's token. A cancellation while the body is read surfaces as
    /// <see cref="OperationCanceledException"/>, never as a provider failure.
    /// </param>
    internal static async ValueTask EnsureSuccessAsync(
        string provider,
        HttpResponseMessage response,
        string? credential,
        CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = await ReadBodyStartAsync(response, ct).ConfigureAwait(false);
        throw Failure(provider, response.StatusCode, body, credential);
    }

    /// <summary>The provider failure for a non-<c>2xx</c> status and the start of its body.</summary>
    internal static SpeechProviderFailureException Failure(
        string provider,
        HttpStatusCode statusCode,
        string? body,
        string? credential)
    {
        var code = ((int)statusCode).ToString(CultureInfo.InvariantCulture);
        var excerpt = Excerpt(body, credential);
        var message = excerpt is null
            ? $"{provider} answered the request with HTTP {code} and no body."
            : $"{provider} answered the request with HTTP {code}: {excerpt}";

        return new SpeechProviderFailureException(
            provider,
            SpeechProviderFailureSignal.HttpStatus,
            code,
            message,
            new HttpRequestException(
                $"Response status code does not indicate success: {code}.",
                inner: null,
                statusCode));
    }

    /// <summary>
    /// The body as the message carries it: credential masked, control characters flattened to spaces,
    /// trimmed, and cut at <see cref="BodyExcerptLimit"/> characters (one fewer when the cut would split
    /// a surrogate pair); <see langword="null"/> when nothing is left.
    /// </summary>
    internal static string? Excerpt(string? body, string? credential)
    {
        if (string.IsNullOrEmpty(body))
            return null;

        // Masked before the cut, so a credential that straddles the cut is never left half-visible.
        if (!string.IsNullOrEmpty(credential))
            body = body.Replace(credential, CredentialMask, StringComparison.Ordinal);

        var builder = new StringBuilder(Math.Min(body.Length, BodyExcerptLimit + 1));
        foreach (var c in body)
        {
            if (builder.Length == BodyExcerptLimit)
            {
                // Never end on the first half of a surrogate pair whose second half was cut off.
                if (char.IsHighSurrogate(builder[^1]))
                    builder.Length--;

                var kept = builder.ToString().Trim();
                return kept.Length == 0 ? null : kept + "…";
            }

            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        var whole = builder.ToString().Trim();
        return whole.Length == 0 ? null : whole;
    }

    /// <summary>
    /// Reads at most <see cref="BodyReadLimit"/> bytes of the body as UTF-8. A body that fails to
    /// arrive does not hide the status: the failure is reported without an excerpt.
    /// </summary>
    private static async ValueTask<string?> ReadBodyStartAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var buffer = new byte[BodyReadLimit];
                var filled = 0;
                int read;
                while (filled < buffer.Length
                       && (read = await stream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false)) > 0)
                {
                    filled += read;
                }

                return filled == 0 ? null : Encoding.UTF8.GetString(buffer, 0, filled);
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return null;
        }
    }
}
