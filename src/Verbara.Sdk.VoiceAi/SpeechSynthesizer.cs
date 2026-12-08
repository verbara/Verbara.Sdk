using Verbara.Sdk.Audio;

namespace Verbara.Sdk.VoiceAi;

/// <summary>
/// Base class for text-to-speech engines. Implementations convert text into
/// a stream of audio frames in the requested format.
/// </summary>
public abstract class SpeechSynthesizer : IAsyncDisposable
{
    /// <summary>
    /// Stable, allocation-free identifier for this TTS provider (e.g. <c>"Azure"</c>, <c>"ElevenLabs"</c>).
    /// Used as an activity/metric tag in the pipeline hot path; override to avoid <c>GetType().Name</c> reflection.
    /// </summary>
    public virtual string ProviderName => GetType().Name;

    /// <summary>Synthesizes text into a stream of audio frames.</summary>
    /// <remarks>
    /// <para>
    /// Every provider in this SDK signals a failure by throwing; a synthesis
    /// never ends quietly having produced nothing. Because these are raised from the enumeration,
    /// they surface at <c>MoveNextAsync</c> — that is, from the <c>await foreach</c> — and not from
    /// the call that hands back this enumerable.
    /// </para>
    /// <para>
    /// A third-party implementation is free not to throw, which is why the pipeline keeps a
    /// zero-output counter as a backstop. The counter is not a substitute: a
    /// caller of this method directly sees nothing unless the implementation throws.
    /// </para>
    /// <para>
    /// <paramref name="text"/> that is empty or whitespace yields no audio and does <em>not</em>
    /// throw: no provider was asked for anything, so there is no provider failure to report.
    /// </para>
    /// </remarks>
    /// <exception cref="SpeechProviderFailureException">
    /// The provider reported a failure — its own error frame, a failure close code, a rejected
    /// upgrade, a connection that died mid-stream, or, on a request/response provider (Azure, LMNT
    /// over HTTP, Speechmatics), a reply whose HTTP status is not <c>2xx</c>
    /// (<see cref="SpeechProviderFailureSignal.HttpStatus"/>, the status in
    /// <see cref="SpeechProviderFailureException.Code"/>) or a request that got no HTTP answer at all:
    /// a refused or reset connection, a name or a TLS handshake that failed, or the HTTP client's own
    /// timeout while <paramref name="ct"/> was not cancelled
    /// (<see cref="SpeechProviderFailureSignal.Transport"/>, no code, the client's exception inside).
    /// On those providers a reply body cut off before it ends is the same
    /// <see cref="SpeechProviderFailureSignal.Transport"/> failure; the HTTP client's timeout covers only
    /// the wait for the reply's headers, so a body that stalls after them ends when
    /// <paramref name="ct"/> is cancelled.
    /// <see cref="SpeechProviderFailureException.Signal"/> says which.
    /// </exception>
    /// <exception cref="SpeechProviderEmptyResultException">
    /// The session ended cleanly, was not cancelled, reported no failure, and produced no audio.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> was cancelled. Cancellation is never reported as a provider failure,
    /// so a barge-in that ends a synthesis at zero bytes arrives here and not
    /// as a <see cref="SpeechProviderException"/>.
    /// </exception>
    public abstract IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
        string text,
        AudioFormat outputFormat,
        CancellationToken ct = default);

    /// <inheritdoc />
    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return default;
    }
}
