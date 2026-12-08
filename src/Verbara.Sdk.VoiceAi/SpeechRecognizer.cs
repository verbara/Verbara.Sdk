using Verbara.Sdk.Audio;

namespace Verbara.Sdk.VoiceAi;

/// <summary>
/// Base class for speech-to-text engines. Implementations stream audio frames
/// and yield incremental recognition results (partial and final).
/// </summary>
public abstract class SpeechRecognizer : IAsyncDisposable
{
    /// <summary>
    /// Stable, allocation-free identifier for this STT provider (e.g. <c>"Deepgram"</c>, <c>"Whisper"</c>).
    /// Used as an activity/metric tag in the pipeline hot path; override to avoid <c>GetType().Name</c> reflection.
    /// </summary>
    public virtual string ProviderName => GetType().Name;

    /// <summary>Streams audio frames to the STT engine and yields recognition results.</summary>
    /// <remarks>
    /// <para>
    /// Every provider in this SDK signals a failure by throwing, so a caller cannot miss it. Because these
    /// are raised from the enumeration, they surface at <c>MoveNextAsync</c> — that is, from the
    /// <c>await foreach</c> — and not from the call that hands back this enumerable.
    /// </para>
    /// <para>
    /// <b>Zero transcripts is not a failure here</b>, and the asymmetry with
    /// <see cref="SpeechSynthesizer.SynthesizeAsync"/> is deliberate. Voice
    /// activity detection flushes an utterance on any turn trigger, so a session carrying noise and
    /// no speech is a healthy session that yields nothing — on at least one vendor it presents as
    /// lifecycle frames with no content frames, which a blanket rule could not tell apart from a
    /// rejected session. Only a session where <em>no vendor frame arrived at all</em> is empty in the
    /// sense that throws.
    /// </para>
    /// </remarks>
    /// <exception cref="SpeechProviderFailureException">
    /// The provider reported a failure — its own error frame, a failure close code, a rejected
    /// upgrade, a connection that died mid-stream, or, on a request/response provider, a reply whose
    /// HTTP status is not <c>2xx</c> (<see cref="SpeechProviderFailureSignal.HttpStatus"/>, the status
    /// in <see cref="SpeechProviderFailureException.Code"/>).
    /// <see cref="SpeechProviderFailureException.Signal"/> says which. On a request/response
    /// provider (Whisper, Azure Whisper, Google) a reply body this client cannot read is the failed
    /// recognition and is reported here too, as <see cref="SpeechProviderFailureSignal.ErrorFrame"/>
    /// with the body verbatim in the message: among them a reply that omits, renames or recases a field
    /// the vendor's contract requires. A streaming provider does not end the session for one message it
    /// cannot read; that message is counted and skipped.
    /// </exception>
    /// <exception cref="SpeechProviderEmptyResultException">
    /// The session ended cleanly, was not cancelled, reported no failure, and no frame of any kind
    /// arrived from the vendor.
    /// </exception>
    /// <exception cref="HttpRequestException">
    /// A request/response provider got no HTTP answer at all: the connection was refused or reset, or
    /// the name or the TLS handshake failed. No status exists, so this is not reported as
    /// <see cref="SpeechProviderFailureSignal.HttpStatus"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> was cancelled. Cancellation is never reported as a provider failure,
    /// because the caller, not the vendor, ended the stream.
    /// </exception>
    public abstract IAsyncEnumerable<SpeechRecognitionResult> StreamAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> audioFrames,
        AudioFormat format,
        CancellationToken ct = default);

    /// <inheritdoc />
    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return default;
    }
}
