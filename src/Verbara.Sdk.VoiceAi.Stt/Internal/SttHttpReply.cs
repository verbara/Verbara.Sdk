using System.Text.Json;

namespace Verbara.Sdk.VoiceAi.Stt.Internal;

/// <summary>
/// The failure a request/response recognizer (Whisper, Azure Whisper, Google) raises when it cannot
/// read the one reply body it received.
/// </summary>
/// <remarks>
/// On these surfaces the body is the whole result, so a body this client cannot read is a failed
/// recognition, not a frame to skip. It is reported the way every other provider failure is, as a
/// <see cref="SpeechProviderFailureException"/> naming the provider and carrying the body verbatim,
/// because the member the decode failed on may be the one that held the server's own error text
/// (a self-hosted server that answers <c>200 {"error":"…"}</c>). The decode exception is kept as the
/// inner exception.
/// </remarks>
internal static class SttHttpReply
{
    internal static SpeechProviderFailureException Unreadable(string provider, string body, JsonException decodeFailure)
        => new(
            provider,
            SpeechProviderFailureSignal.ErrorFrame,
            code: null,
            $"{provider} returned a reply this client cannot read: {body}",
            decodeFailure);
}
