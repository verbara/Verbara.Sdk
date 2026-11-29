using System.Text.Json.Serialization;

namespace Verbara.Sdk.VoiceAi.OpenAiRealtime.Internal;

// ─── Outbound (client → OpenAI) ───────────────────────────────────────────────
// Note: session.update is built via Utf8JsonWriter in OpenAiRealtimeBridge.BuildSessionUpdate().
// Only the simpler outbound messages below use JsonSerializer + RealtimeJsonContext.

internal sealed class InputAudioBufferAppendRequest
{
    public string Type { get; init; } = RealtimeProtocol.InputAudioBufferAppend;
    public string Audio { get; set; } = "";
}

internal sealed class InputAudioBufferCommitRequest
{
    public string Type { get; init; } = RealtimeProtocol.InputAudioBufferCommit;
}

internal sealed class ConversationItemCreateRequest
{
    public string Type { get; init; } = RealtimeProtocol.ConversationItemCreate;
    public ConversationItem Item { get; set; } = default!;
}

internal sealed class ConversationItem
{
    public string Type { get; set; } = "";
    public string? CallId { get; set; }
    public string? Output { get; set; }
}

internal sealed class ResponseCreateRequest
{
    public string Type { get; init; } = RealtimeProtocol.ResponseCreate;
}

/// <summary>
/// The <c>function_call_output</c> sent when a function handler throws: <c>{"error":"…"}</c>.
/// Serialized rather than spliced into a string, so any exception message yields valid JSON, and
/// serialized through <see cref="OpenAiRealtimeBridge.ReadableOutputContext"/> so the model reads
/// apostrophes, plus signs, angle brackets, ampersands and letters in the Basic Multilingual Plane
/// without the escapes an HTML-safe encoder would add.
/// </summary>
internal sealed class FunctionCallErrorOutput
{
    public string Error { get; init; } = "";
}

// ─── Inbound (OpenAI → client) ────────────────────────────────────────────────
// Only the fields the bridge actually reads are mapped — extra fields are ignored.

internal sealed class ServerEventBase
{
    /// <summary>
    /// The first-pass union discriminator retains its default when absent; no presence fence is
    /// applied to the shared dispatch decode.
    /// </summary>
    public string Type { get; set; } = "";
}

internal sealed class ResponseAudioDeltaEvent
{
    /// <summary>Already matched by first-pass dispatch; requiring this second-pass discriminator adds no detection.</summary>
    public string Type { get; set; } = "";

    /// <summary>
    /// Required by OpenAI's RealtimeServerEventResponseAudioDelta schema at openai-openapi commit
    /// 5532232eae061f5d8096fa347f98beae8b043082, required list lines 67575–67583.
    /// </summary>
    [JsonRequired]
    public string Delta { get; set; } = "";
}

internal sealed class ResponseAudioTranscriptDeltaEvent
{
    /// <summary>Already matched by first-pass dispatch; requiring this second-pass discriminator adds no detection.</summary>
    public string Type { get; set; } = "";

    /// <summary>
    /// Required by OpenAI's RealtimeServerEventResponseAudioTranscriptDelta schema at openai-openapi
    /// commit 5532232eae061f5d8096fa347f98beae8b043082, required list lines 67670–67678.
    /// </summary>
    [JsonRequired]
    public string Delta { get; set; } = "";
}

internal sealed class ResponseAudioTranscriptDoneEvent
{
    /// <summary>Already matched by first-pass dispatch; requiring this second-pass discriminator adds no detection.</summary>
    public string Type { get; set; } = "";

    /// <summary>
    /// Required by OpenAI's RealtimeServerEventResponseAudioTranscriptDone schema at openai-openapi
    /// commit 5532232eae061f5d8096fa347f98beae8b043082, required list lines 67720–67728.
    /// </summary>
    [JsonRequired]
    public string Transcript { get; set; } = "";
}

internal sealed class FunctionCallArgumentsDoneEvent
{
    /// <summary>Already matched by first-pass dispatch; requiring this second-pass discriminator adds no detection.</summary>
    public string Type { get; set; } = "";

    /// <summary>
    /// Required by OpenAI's RealtimeServerEventResponseFunctionCallArgumentsDone schema at
    /// openai-openapi commit 5532232eae061f5d8096fa347f98beae8b043082, required list lines 68117–68126.
    /// </summary>
    [JsonRequired]
    public string CallId { get; set; } = "";

    /// <summary>
    /// Required by OpenAI's RealtimeServerEventResponseFunctionCallArgumentsDone schema at
    /// openai-openapi commit 5532232eae061f5d8096fa347f98beae8b043082, required list lines 68117–68126.
    /// </summary>
    [JsonRequired]
    public string Name { get; set; } = "";

    /// <summary>
    /// Required by OpenAI's RealtimeServerEventResponseFunctionCallArgumentsDone schema at
    /// openai-openapi commit 5532232eae061f5d8096fa347f98beae8b043082, required list lines 68117–68126.
    /// </summary>
    [JsonRequired]
    public string Arguments { get; set; } = "";
}

internal sealed class ServerErrorEvent
{
    /// <summary>
    /// Already matched by first-pass dispatch. A failed error-body decode reports the raw frame;
    /// requiring this second-pass discriminator adds no detection.
    /// </summary>
    public string Type { get; set; } = "";

    /// <summary>
    /// Required by OpenAI's RealtimeServerEventError schema at openai-openapi commit
    /// 5532232eae061f5d8096fa347f98beae8b043082, required list lines 66993–66997. Missing presence
    /// reports the raw failure frame; explicit null retains the bridge's unknown-error fallback.
    /// </summary>
    [JsonRequired]
    public ServerError? Error { get; set; }
}

internal sealed class ServerError
{
    /// <summary>
    /// Required by OpenAI's RealtimeServerEventError.error schema at openai-openapi commit
    /// 5532232eae061f5d8096fa347f98beae8b043082, required list lines 66964–66967. Presence and value
    /// nullability are separate: explicit null retains the bridge's unknown-error fallback.
    /// </summary>
    [JsonRequired]
    public string? Message { get; set; } = "";
}
