using System.Text.Json.Serialization;

namespace Verbara.Sdk.VoiceAi.Stt.Internal;

// --- Deepgram DTOs ---
internal sealed class DeepgramResultMessage
{
    /// <remarks>Shared union decode: presence remains unenforced so lifecycle, transcript and failure variants keep their own shapes.</remarks>
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    /// <remarks>Shared union decode: presence remains unenforced so lifecycle, transcript and failure variants keep their own shapes.</remarks>
    [JsonPropertyName("is_final")] public bool IsFinal { get; set; }
    /// <remarks>Shared union decode: presence remains unenforced so lifecycle, transcript and failure variants keep their own shapes.</remarks>
    [JsonPropertyName("channel")] public DeepgramChannel? Channel { get; set; }

    /// <summary>
    /// Detail on a <c>type: "Error"</c> frame — the vendor's documented member, <b>not observed</b>.
    /// This surface rejects a bad credential at the handshake (<c>401</c>), so no live run has produced
    /// an in-band failure frame here and the field set of this message type is uncharacterised.
    /// </summary>
    /// <remarks>Shared union decode: presence remains unenforced so lifecycle, transcript and failure variants keep their own shapes.</remarks>
    [JsonPropertyName("description")] public string? Description { get; set; }

    /// <summary>
    /// The short label the same documented frame carries alongside <see cref="Description"/>. Also
    /// unobserved; read only as a fallback when <see cref="Description"/> is absent.
    /// </summary>
    /// <remarks>Shared union decode: presence remains unenforced so lifecycle, transcript and failure variants keep their own shapes.</remarks>
    [JsonPropertyName("message")] public string? Message { get; set; }
}

internal sealed class DeepgramChannel
{
    /// <remarks>
    /// Presence is required within a Results channel by the pinned Deepgram schema. The nullable array value remains permitted.
    /// <see href="https://github.com/deepgram/deepgram-api-specs/blob/0ccc6f4680b3fe5b8f9002be6a78cd50e5b32116/asyncapi.yml#L3735-L3737">Pinned contract.</see>
    /// </remarks>
    [JsonRequired]
    [JsonPropertyName("alternatives")] public DeepgramAlternative[]? Alternatives { get; set; }
}

internal sealed class DeepgramAlternative
{
    /// <remarks>
    /// Presence is required within a Results alternative by the pinned Deepgram schema.
    /// <see href="https://github.com/deepgram/deepgram-api-specs/blob/0ccc6f4680b3fe5b8f9002be6a78cd50e5b32116/asyncapi.yml#L3723-L3727">Pinned contract.</see>
    /// </remarks>
    [JsonRequired]
    [JsonPropertyName("transcript")] public string Transcript { get; set; } = string.Empty;
    /// <remarks>Presence is not enforced on this nested member; it retains its documented default when absent.</remarks>
    [JsonPropertyName("confidence")] public float Confidence { get; set; }
}

// --- Whisper / Azure Whisper DTO (shared) ---
internal sealed class WhisperTranscriptionResponse
{
    /// <remarks>
    /// Presence is required by both pinned OpenAI CreateTranscriptionResponseJson and Azure audioResponse contracts.
    /// <see href="https://github.com/openai/openai-openapi/blob/5532232eae061f5d8096fa347f98beae8b043082/openapi.yaml">OpenAI contract at 5532232e.</see>
    /// <see href="https://github.com/Azure/azure-rest-api-specs/blob/be93aca8c35ada896dd7fd6c7f65b1a9f766e84c/specification/cognitiveservices/data-plane/OpenAIInference/stable/2024-02-01/inference.json">Azure contract at be93aca8.</see>
    /// </remarks>
    [JsonRequired]
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
}

// --- Google STT DTOs ---
internal sealed class GoogleSpeechRequest
{
    [JsonPropertyName("config")] public GoogleSpeechConfig Config { get; set; } = new();
    [JsonPropertyName("audio")] public GoogleSpeechAudio Audio { get; set; } = new();
}

internal sealed class GoogleSpeechConfig
{
    [JsonPropertyName("encoding")] public string Encoding { get; set; } = "LINEAR16";
    [JsonPropertyName("sampleRateHertz")] public int SampleRateHertz { get; set; }
    [JsonPropertyName("languageCode")] public string LanguageCode { get; set; } = "es-CO";
    [JsonPropertyName("model")] public string Model { get; set; } = "default";
}

internal sealed class GoogleSpeechAudio
{
    [JsonPropertyName("content")] public string Content { get; set; } = string.Empty;
}

internal sealed class GoogleSpeechResponse
{
    /// <remarks>The pinned Google discovery contract supplies no response required set; presence remains unenforced.</remarks>
    [JsonPropertyName("results")] public GoogleSpeechResult[]? Results { get; set; }
}

internal sealed class GoogleSpeechResult
{
    /// <remarks>The pinned Google discovery contract supplies no response required set; presence remains unenforced.</remarks>
    [JsonPropertyName("alternatives")] public GoogleSpeechAlternative[]? Alternatives { get; set; }
}

internal sealed class GoogleSpeechAlternative
{
    // Discovery has no response required-set or nullability guarantee. Accept null text;
    // the public recognition result represents an absent transcript as empty text.
    /// <remarks>The pinned Google discovery contract supplies no response required set; presence remains unenforced.</remarks>
    [JsonPropertyName("transcript")] public string? Transcript { get; set; } = string.Empty;
    /// <remarks>The pinned Google discovery contract supplies no response required set; presence remains unenforced.</remarks>
    [JsonPropertyName("confidence")] public float Confidence { get; set; }
}

// --- Cartesia STT DTOs ---
internal sealed class CartesiaSttTranscriptMessage
{
    // No openly licensed surface contract establishes non-nullability. A null kind
    // cannot be dispatched and is ignored, like an unknown message kind.
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("type")] public string? Type { get; set; } = string.Empty;
    // No openly licensed surface contract establishes non-nullability. Accept null text;
    // the public recognition result represents an absent transcript as empty text.
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("text")] public string? Text { get; set; } = string.Empty;
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("is_final")] public bool IsFinal { get; set; }
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("confidence")] public float? Confidence { get; set; }

    /// <summary>
    /// Numeric code on a <c>type: "error"</c> frame. Measured, not documented: the run that found the
    /// missing query string was answered
    /// <c>{"type":"error","code":400,"message":"Missing sample_rate: …"}</c> in band, then close
    /// <c>1008</c> — so the frame carries an HTTP-shaped code inside a WebSocket session.
    /// </summary>
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("code")] public int? Code { get; set; }

    /// <summary>The reason accompanying <see cref="Code"/> on an error frame.</summary>
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("message")] public string? Message { get; set; }
}

// --- AssemblyAI Universal Streaming v3 DTOs ---
internal sealed class AssemblyAiTurnMessage
{
    // No machine-readable surface contract establishes non-nullability. A null kind
    // cannot be dispatched and is ignored, like an unknown message kind.
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("type")] public string? Type { get; init; } = string.Empty;
    // No machine-readable surface contract establishes non-nullability. Accept null text;
    // the public recognition result represents an absent transcript as empty text.
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("transcript")] public string? Transcript { get; init; } = string.Empty;
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("end_of_turn")] public bool EndOfTurn { get; init; }
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("turn_is_formatted")] public bool TurnIsFormatted { get; init; }

    /// <summary>
    /// The vendor's numeric code on a <c>type: "Error"</c> frame. Measured: a sub-floor audio message
    /// is answered <c>3007</c> in band and the session then closes with the same <c>3007</c> as its
    /// WebSocket code.
    /// </summary>
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("error_code")] public int? ErrorCode { get; init; }

    /// <summary>
    /// The reason accompanying <see cref="ErrorCode"/> — measured as <c>"Input Duration Error: Input
    /// Duration Violation: 25.0 ms. Expected between 50 and 1000 ms"</c>, which is the rejection that
    /// states the window this client now coalesces to.
    /// </summary>
    /// <remarks>No pinned licensed contract establishes required presence; absent members retain their documented defaults.</remarks>
    [JsonPropertyName("error")] public string? Error { get; init; }
}

// --- Speechmatics Realtime DTOs ---
internal sealed class SpeechmaticsStartRecognitionMessage
{
    [JsonPropertyName("message")] public string Message { get; set; } = "StartRecognition";
    [JsonPropertyName("audio_format")] public SpeechmaticsAudioFormat AudioFormat { get; set; } = new();
    [JsonPropertyName("transcription_config")] public SpeechmaticsTranscriptionConfig TranscriptionConfig { get; set; } = new();
}

internal sealed class SpeechmaticsAudioFormat
{
    [JsonPropertyName("type")] public string Type { get; set; } = "raw";
    [JsonPropertyName("encoding")] public string Encoding { get; set; } = "pcm_s16le";
    [JsonPropertyName("sample_rate")] public int SampleRate { get; set; }
}

internal sealed class SpeechmaticsTranscriptionConfig
{
    [JsonPropertyName("language")] public string Language { get; set; } = string.Empty;
    [JsonPropertyName("operating_point")] public string OperatingPoint { get; set; } = "enhanced";
    [JsonPropertyName("enable_partials")] public bool EnablePartials { get; set; }
    [JsonPropertyName("max_delay")] public double MaxDelay { get; set; }
}

/// <summary>
/// The end-of-input terminator. <c>last_seq_no</c> is the number of audio chunks sent on the
/// session — the service uses it to know how much audio it is still expected to account for, which
/// is why the send loop counts binary frames rather than sending a constant frame the way the other
/// three clients can.
/// </summary>
internal sealed class SpeechmaticsEndOfStreamMessage
{
    [JsonPropertyName("message")] public string Message { get; set; } = "EndOfStream";
    [JsonPropertyName("last_seq_no")] public int LastSeqNo { get; set; }
}

/// <summary>
/// The session greeting. Modelled for one field: the language pack's <c>word_delimiter</c>, which is
/// the vendor's own answer to "what separates two tokens in this language" and was previously read by
/// nothing — the recognizer discarded every non-transcript message.
/// </summary>
internal sealed class SpeechmaticsRecognitionStartedMessage
{
    /// <remarks>The first union decode already dispatches on this discriminator; requiring it only on this second decode adds no missing-key detection.</remarks>
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;

    /// <remarks>The pinned greeting contract makes this parent optional; an absent pack keeps the session delimiter fallback.</remarks>
    [JsonPropertyName("language_pack_info")] public SpeechmaticsLanguagePackInfo? LanguagePackInfo { get; set; }
}

/// <summary>
/// The <c>language_pack_info</c> object nested in <c>RecognitionStarted</c>. Confirmed live on
/// 2026-08-18 as <c>{language_description, word_delimiter, writing_direction, itn, adapted}</c>; only
/// the delimiter is modelled, because only it changes what this client emits.
/// </summary>
internal sealed class SpeechmaticsLanguagePackInfo
{
    /// <summary>
    /// What joins two tokens in this language pack — <c>" "</c> for English and Spanish, and empty for
    /// a language that does not space-separate words. Nullable so "the vendor did not say" stays
    /// distinguishable from "the vendor said empty", which are different instructions.
    /// </summary>
    /// <remarks>
    /// Presence is required by the pinned LanguagePackInfo schema when its optional parent exists; explicit null retains the delimiter fallback.
    /// <see href="https://github.com/speechmatics/docs/blob/517cdf9a215281bf48f4621e4bde33713d6a23fc/spec/realtime.yaml#L1147">Pinned contract.</see>
    /// </remarks>
    [JsonRequired]
    [JsonPropertyName("word_delimiter")] public string? WordDelimiter { get; set; }
}

/// <summary>
/// The <c>metadata</c> object on a transcript message. <c>transcript</c> is the vendor's own assembly
/// of the segment — the authority this client now yields, rather than rebuilding the segment from the
/// token stream.
/// </summary>
internal sealed class SpeechmaticsTranscriptMetadata
{
    /// <remarks>Presence is not enforced on this nested member; it retains its documented default when absent.</remarks>
    [JsonPropertyName("transcript")] public string? Transcript { get; set; }
}

internal sealed class SpeechmaticsTranscriptMessage
{
    /// <summary>
    /// The message <em>kind</em>, not human text — <c>AddTranscript</c>, <c>RecognitionStarted</c>,
    /// <c>Error</c>. This vendor names the discriminator <c>message</c>, where others name it
    /// <c>type</c>.
    /// </summary>
    /// <remarks>Shared union decode: presence remains unenforced so lifecycle, transcript and failure variants keep their own shapes.</remarks>
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;

    // Elements are nullable in the type: the read fence checks members, not collection elements,
    // so the compiler is what makes every element read check for null.
    /// <remarks>Shared union decode: presence remains unenforced so lifecycle, transcript and failure variants keep their own shapes.</remarks>
    [JsonPropertyName("results")] public SpeechmaticsResult?[]? Results { get; set; }

    /// <summary>
    /// Carries the vendor's assembled <c>transcript</c> for this segment. Present on every
    /// <c>AddTranscript</c> and <c>AddPartialTranscript</c> observed live on 2026-08-18, and on both
    /// committed fixtures — but modelled as nullable, because a client that yields nothing when the
    /// vendor omits a field it usually sends is a worse failure than one that falls back.
    /// </summary>
    /// <remarks>Shared union decode: presence remains unenforced so lifecycle, transcript and failure variants keep their own shapes.</remarks>
    [JsonPropertyName("metadata")] public SpeechmaticsTranscriptMetadata? Metadata { get; set; }

    /// <summary>
    /// The vendor's symbolic code on an <c>Error</c> or <c>Warning</c> message —
    /// <c>not_authorised</c> and the like. Note the inversion against every other provider here:
    /// on this surface <c>type</c> is the code and <c>message</c> is the kind.
    /// </summary>
    /// <remarks>Shared union decode: presence remains unenforced so lifecycle, transcript and failure variants keep their own shapes.</remarks>
    [JsonPropertyName("type")] public string? Type { get; set; }

    /// <summary>Human-readable detail accompanying <see cref="Type"/>.</summary>
    /// <remarks>Shared union decode: presence remains unenforced so lifecycle, transcript and failure variants keep their own shapes.</remarks>
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

internal sealed class SpeechmaticsResult
{
    // Elements are nullable in the type: the read fence checks members, not collection elements,
    // so the compiler is what makes every element read check for null.
    /// <remarks>Presence is not enforced on this nested member; it retains its documented default when absent.</remarks>
    [JsonPropertyName("alternatives")] public SpeechmaticsAlternative?[]? Alternatives { get; set; }

    /// <summary>The token's kind — <c>word</c>, <c>punctuation</c>. Observed live on 2026-08-18.</summary>
    /// <remarks>Presence is not enforced on this nested member; it retains its documented default when absent.</remarks>
    [JsonPropertyName("type")] public string? Type { get; set; }

    /// <summary>
    /// <c>"previous"</c> when this token binds to the one before it with no separator — how the vendor
    /// says that a full stop belongs against the last word rather than a delimiter away from it. Only
    /// consulted by the local-assembly fallback; the vendor's own <c>metadata.transcript</c> has
    /// already applied it.
    /// </summary>
    /// <remarks>Presence is not enforced on this nested member; it retains its documented default when absent.</remarks>
    [JsonPropertyName("attaches_to")] public string? AttachesTo { get; set; }
}

internal sealed class SpeechmaticsAlternative
{
    /// <remarks>Presence is not enforced on this nested member; it retains its documented default when absent.</remarks>
    [JsonPropertyName("content")] public string Content { get; set; } = string.Empty;
    /// <remarks>Presence is not enforced on this nested member; it retains its documented default when absent.</remarks>
    [JsonPropertyName("confidence")] public float Confidence { get; set; }
}

[JsonSerializable(typeof(DeepgramResultMessage))]
[JsonSerializable(typeof(WhisperTranscriptionResponse))]
[JsonSerializable(typeof(GoogleSpeechRequest))]
[JsonSerializable(typeof(GoogleSpeechConfig))]
[JsonSerializable(typeof(GoogleSpeechAudio))]
[JsonSerializable(typeof(GoogleSpeechResponse))]
[JsonSerializable(typeof(GoogleSpeechResult))]
[JsonSerializable(typeof(GoogleSpeechAlternative))]
[JsonSerializable(typeof(CartesiaSttTranscriptMessage))]
[JsonSerializable(typeof(AssemblyAiTurnMessage))]
[JsonSerializable(typeof(SpeechmaticsStartRecognitionMessage))]
[JsonSerializable(typeof(SpeechmaticsAudioFormat))]
[JsonSerializable(typeof(SpeechmaticsTranscriptionConfig))]
[JsonSerializable(typeof(SpeechmaticsEndOfStreamMessage))]
[JsonSerializable(typeof(SpeechmaticsRecognitionStartedMessage))]
[JsonSerializable(typeof(SpeechmaticsLanguagePackInfo))]
[JsonSerializable(typeof(SpeechmaticsTranscriptMetadata))]
[JsonSerializable(typeof(SpeechmaticsTranscriptMessage))]
[JsonSerializable(typeof(SpeechmaticsResult))]
[JsonSerializable(typeof(SpeechmaticsAlternative))]
internal partial class VoiceAiSttJsonContext : JsonSerializerContext;
