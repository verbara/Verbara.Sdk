using System.Globalization;
using System.Net;
using System.Text;

namespace Verbara.Sdk.VoiceAi.Internal;

/// <summary>
/// The one rule every request/response speech provider applies to the status of its reply: a status
/// outside <c>2xx</c> is a provider failure, raised as <see cref="SpeechProviderFailureException"/> with
/// <see cref="SpeechProviderFailureSignal.HttpStatus"/>.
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

    /// <summary>Sends the request. No behaviour yet: the tests that pin a request with no HTTP answer compile against it.</summary>
    internal static async ValueTask<HttpResponseMessage> SendAsync(
        string provider,
        HttpClient http,
        HttpRequestMessage request,
        HttpCompletionOption completion,
        CancellationToken ct)
    {
        _ = provider;
        return await http.SendAsync(request, completion, ct).ConfigureAwait(false);
    }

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
