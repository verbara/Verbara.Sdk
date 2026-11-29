using System.Diagnostics;
using System.Reactive.Subjects;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Verbara.Sdk.Audio;
using Verbara.Sdk.VoiceAi.AudioSocket;
using Verbara.Sdk.VoiceAi.Diagnostics;
using Verbara.Sdk.VoiceAi.Events;
using Verbara.Sdk.VoiceAi.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.VoiceAi.Pipeline;

/// <summary>
/// Orchestrates the Voice AI conversation loop: VAD → STT → handler → TTS,
/// with barge-in detection and error recovery.
/// </summary>
public sealed class VoiceAiPipeline : ISessionHandler, IAsyncDisposable
{
    private readonly SpeechRecognizer _stt;
    private readonly SpeechSynthesizer _tts;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly VoiceAiPipelineOptions _options;
    private readonly ILogger<VoiceAiPipeline> _logger;
    private readonly Subject<VoiceAiPipelineEvent> _events = new();
    private readonly GuardedEvents _guardedEvents;

    private volatile PipelineState _state = PipelineState.Idle;
    private int _disposed;

    /// <summary>
    /// Guards <see cref="_ttsCts"/>. Every read, write, cancel and dispose of that field happens
    /// under this gate, and the field is set to <c>null</c> under the gate <em>before</em> the
    /// source is disposed outside it. That is what makes cancel-after-dispose unreachable rather
    /// than merely unlikely: the only reference anyone can obtain is one taken while the field was
    /// still live, and once the field is null nobody can obtain one at all.
    /// </summary>
    private readonly Lock _ttsGate = new();

    /// <summary>
    /// The synthesis in flight, or <c>null</c> between syntheses. Owned by <see cref="PipelineLoop"/>,
    /// which is the only member that creates or disposes it; everyone else may only ask it to cancel,
    /// through <see cref="CancelSynthesis"/>.
    /// </summary>
    private CancellationTokenSource? _ttsCts;

    /// <summary>
    /// What cancelled <see cref="_ttsCts"/> — a barge-in or a disposal — or <c>null</c> while nothing
    /// has. Guarded by <see cref="_ttsGate"/> and written only by whoever cancels the source first, so a
    /// disposal landing after a barge-in does not relabel it.
    /// </summary>
    private string? _ttsEnding;

    /// <summary>Observable stream of pipeline lifecycle events.</summary>
    /// <remarks>
    /// A subscriber that throws (<see cref="OutOfMemoryException"/> excepted) stops nothing else: every other subscriber
    /// still receives the event, the session goes on, and nothing is thrown from <see cref="HandleSessionAsync"/> or
    /// <see cref="DisposeAsync"/>. Each failure is counted on <c>voiceai.pipeline.subscriber_faults</c> (meter
    /// <c>Verbara.Sdk.VoiceAi</c>) and then logged once at Warning with the exception; a logger that throws on that line
    /// is ignored. A subscriber subscribed directly stays subscribed; one composed through an operator (<c>Where</c>,
    /// <c>OfType</c>, …) is ended by that operator on its first failure. Only what throws on the delivering thread is
    /// caught.
    /// </remarks>
    public IObservable<VoiceAiPipelineEvent> Events => _guardedEvents;

    /// <summary>Creates a new pipeline instance.</summary>
    public VoiceAiPipeline(
        SpeechRecognizer stt,
        SpeechSynthesizer tts,
        IServiceScopeFactory scopeFactory,
        IOptions<VoiceAiPipelineOptions> options,
        ILogger<VoiceAiPipeline> logger)
    {
        _stt = stt;
        _tts = tts;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
        _guardedEvents = new GuardedEvents(this);
    }

    /// <summary>
    /// Runs the full pipeline for a single AudioSocket session.
    /// Returns when the session ends or the token is cancelled.
    /// </summary>
    public async ValueTask HandleSessionAsync(
        AudioSocketSession session,
        CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<IConversationHandler>();
        var turnDetector = scope.ServiceProvider.GetService<ITurnDetector>()
            ?? new SilenceTurnDetector(Options.Create(_options));

        VoiceAiMetrics.SessionsStarted.Add(1);
        var sessionStart = Stopwatch.GetTimestamp();
        using var sessionActivity = VoiceAiActivitySource.StartSession(session.ChannelId, handler.GetType().Name);

        VoiceAiLog.PipelineStarted(_logger, session.ChannelId);
        _state = PipelineState.Listening;

        var utteranceChannel = Channel.CreateBounded<ReadOnlyMemory<byte>[]>(
            new BoundedChannelOptions(4)
            {
                SingleWriter = true,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });

        var history = new List<ConversationTurn>();
        var failed = false;
        var cancelled = false;

        try
        {
            await Task.WhenAll(
                AudioMonitorLoop(session, utteranceChannel.Writer, turnDetector, ct),
                PipelineLoop(session, utteranceChannel.Reader, handler, history, ct)
            ).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller asked for this, so it is how the session ended, not how it failed — the
            // same classification OpenAiRealtimeBridge uses: an ending is classified by who ended it. Swallowed
            // rather than rethrown, because the bridge does not rethrow either and one
            // ISessionHandler interface has to answer one way. Counted cancelled, not completed:
            // the session was cut short by its token, and the bridge counts the same ending the same way.
            cancelled = true;
        }
        catch
        {
            failed = true;
            sessionActivity?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
        finally
        {
            // The duration first, then exactly one of the three counters: a listener that treats the
            // session counter as "the handler returned" finds the duration sample already recorded.
            var duration = Stopwatch.GetElapsedTime(sessionStart).TotalMilliseconds;
            if (cancelled)
                VoiceAiMetrics.SessionDurationMs.Record(duration, TurnEnding.Tag(TurnEnding.SessionCancelled));
            else
                VoiceAiMetrics.SessionDurationMs.Record(duration);

            if (failed)
                VoiceAiMetrics.SessionsFailed.Add(1);
            else if (cancelled)
                VoiceAiMetrics.SessionsCancelled.Add(1);
            else
                VoiceAiMetrics.SessionsCompleted.Add(1);

            VoiceAiLog.PipelineStopped(_logger, session.ChannelId);
            _state = PipelineState.Idle;
        }
    }

    private async Task AudioMonitorLoop(
        AudioSocketSession session,
        ChannelWriter<ReadOnlyMemory<byte>[]> utteranceWriter,
        ITurnDetector turnDetector,
        CancellationToken ct)
    {
        var buffer = new List<ReadOnlyMemory<byte>>();
        var speechStartTime = DateTimeOffset.UtcNow;
        var isSpeaking = false;

        try
        {
            await foreach (var frame in session.ReadAudioAsync(ct).ConfigureAwait(false))
            {
                var shortSpan = MemoryMarshal.Cast<byte, short>(frame.Span);
                var signal = turnDetector.Analyze(shortSpan, _state == PipelineState.Speaking);

                switch (signal.Action)
                {
                    case TurnAction.SpeechStarted:
                        isSpeaking = true;
                        buffer.Clear();
                        speechStartTime = DateTimeOffset.UtcNow;
                        Publish(new SpeechStartedEvent(DateTimeOffset.UtcNow));
                        buffer.Add(frame);
                        break;

                    case TurnAction.EndOfUtterance:
                        await FlushUtterance(buffer, utteranceWriter, speechStartTime, ct).ConfigureAwait(false);
                        isSpeaking = false;
                        break;

                    case TurnAction.BargIn:
                        CancelSynthesis(TurnEnding.BargeIn);
                        VoiceAiLog.BargInDetected(_logger, session.ChannelId);
                        Publish(new BargInDetectedEvent(DateTimeOffset.UtcNow));
                        if (!isSpeaking)
                        {
                            isSpeaking = true;
                            buffer.Clear();
                            speechStartTime = DateTimeOffset.UtcNow;
                            Publish(new SpeechStartedEvent(DateTimeOffset.UtcNow));
                        }
                        buffer.Add(frame);
                        break;

                    case TurnAction.Continue:
                        if (isSpeaking)
                            buffer.Add(frame);
                        break;
                }
            }
        }
        finally
        {
            utteranceWriter.Complete();
        }
    }

    private async Task FlushUtterance(
        List<ReadOnlyMemory<byte>> buffer,
        ChannelWriter<ReadOnlyMemory<byte>[]> writer,
        DateTimeOffset speechStartTime,
        CancellationToken ct)
    {
        var captured = buffer.ToArray();
        buffer.Clear();
        var duration = DateTimeOffset.UtcNow - speechStartTime;
        Publish(new SpeechEndedEvent(DateTimeOffset.UtcNow, duration));
        await writer.WriteAsync(captured, ct).ConfigureAwait(false);
    }

    private async Task PipelineLoop(
        AudioSocketSession session,
        ChannelReader<ReadOnlyMemory<byte>[]> utteranceReader,
        IConversationHandler handler,
        List<ConversationTurn> history,
        CancellationToken ct)
    {
        var channelId = session.ChannelId;

        await foreach (var utterance in utteranceReader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            _state = PipelineState.Recognizing;

            SpeechRecognitionMetrics.TranscriptionsStarted.Add(1);
            var sttStart = Stopwatch.GetTimestamp();
            using var sttActivity = VoiceAiActivitySource.StartRecognition(_stt.ProviderName);

            string? transcript = null;

            // Set only by the arm that counts this transcription cancelled, to the value its increment
            // carries; the latency sample below then carries the same tag. Completed and failed turns
            // leave it null and record an untagged sample.
            string? sttEnding = null;
            try
            {
                await foreach (var result in _stt.StreamAsync(
                    ToAsyncEnumerable(utterance, ct), _options.InputFormat, ct).ConfigureAwait(false))
                {
                    Publish(new TranscriptReceivedEvent(
                        DateTimeOffset.UtcNow, result.Transcript, result.Confidence, result.IsFinal));
                    if (result.IsFinal)
                        transcript = result.Transcript;
                }
                SpeechRecognitionMetrics.TranscriptionsCompleted.Add(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The session's token was cancelled mid-transcription — by the host or by the session
                // broker's stop or disposal. Not a failure of the recognizer and not a completion: every
                // started transcription ends in exactly one of completed, failed or cancelled.
                sttEnding = TurnEnding.SessionCancelled;
                SpeechRecognitionMetrics.TranscriptionsCancelled.Add(1, TurnEnding.Tag(sttEnding));
                throw;
            }
            catch (Exception ex)
            {
                SpeechRecognitionMetrics.TranscriptionsFailed.Add(1);
                sttActivity?.SetStatus(ActivityStatusCode.Error);
                VoiceAiLog.PipelineError(_logger, PipelineErrorSource.Stt, channelId, ex.Message);
                Publish(new PipelineErrorEvent(DateTimeOffset.UtcNow, ex.Message, ex, PipelineErrorSource.Stt));
                _state = PipelineState.Listening;
                continue;
            }
            finally
            {
                // One sample per started transcription, whatever ended it; a cancelled one says who.
                var sttLatency = Stopwatch.GetElapsedTime(sttStart).TotalMilliseconds;
                if (sttEnding is null)
                    SpeechRecognitionMetrics.TranscriptionLatencyMs.Record(sttLatency);
                else
                    SpeechRecognitionMetrics.TranscriptionLatencyMs.Record(sttLatency, TurnEnding.Tag(sttEnding));
            }

            if (transcript is null)
            {
                _state = PipelineState.Listening;
                continue;
            }

            _state = PipelineState.Handling;
            string? response = null;
            try
            {
                var trimmedHistory = history.Count > _options.MaxHistoryTurns
                    ? history.Skip(history.Count - _options.MaxHistoryTurns).ToList()
                    : history;

                var context = new ConversationContext
                {
                    ChannelId = channelId,
                    History = trimmedHistory,
                    InputFormat = _options.InputFormat
                };
                response = await handler.HandleAsync(transcript, context, ct).ConfigureAwait(false);
                Publish(new ResponseGeneratedEvent(DateTimeOffset.UtcNow, response));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                VoiceAiLog.PipelineError(_logger, PipelineErrorSource.Handler, channelId, ex.Message);
                Publish(new PipelineErrorEvent(DateTimeOffset.UtcNow, ex.Message, ex, PipelineErrorSource.Handler));
                _state = PipelineState.Listening;
                continue;
            }

            _state = PipelineState.Speaking;
            var synthStart = DateTimeOffset.UtcNow;
            Publish(new SynthesisStartedEvent(synthStart));

            SpeechSynthesisMetrics.SynthesesStarted.Add(1);
            SpeechSynthesisMetrics.SynthesisCharacters.Add(response.Length);
            var ttsStart = Stopwatch.GetTimestamp();
            using var ttsActivity = VoiceAiActivitySource.StartSynthesis(_tts.ProviderName, response.Length);

            // Disposed when this iteration's block ends: after the finally below has unpublished it
            // under the gate, which is the order _ttsGate documents.
            using var ttsCts = new CancellationTokenSource();
            lock (_ttsGate)
            {
                // Publishing the source and observing an already-disposed pipeline have to happen
                // under one gate, or a DisposeAsync landing here would cancel nothing and leave this
                // synthesis running past the disposal that was meant to stop it.
                _ttsEnding = null;
                if (Volatile.Read(ref _disposed) != 0)
                {
                    _ttsEnding = TurnEnding.Disposal;
                    ttsCts.Cancel();
                }
                _ttsCts = ttsCts;
            }

            // Set only by the arms that count this synthesis cancelled, to the value their increment
            // carries; the latency sample below then carries the same tag. Completed and failed turns
            // leave it null and record an untagged sample.
            string? ttsEnding = null;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, ttsCts.Token);
                var ttfaRecorded = false;
                var farEndGone = false;
                await foreach (var audioChunk in _tts.SynthesizeAsync(
                    response, _options.OutputFormat, linked.Token).ConfigureAwait(false))
                {
                    if (!ttfaRecorded)
                    {
                        SpeechSynthesisMetrics.SynthesisTtfaMs.Record(
                            Stopwatch.GetElapsedTime(ttsStart).TotalMilliseconds,
                            new KeyValuePair<string, object?>("voiceai.provider", _tts.ProviderName));
                        // TODO(R1.5+): expose tts.model tag when SpeechSynthesizer exposes a Model property (non-breaking additive virtual property).
                        ttfaRecorded = true;
                    }

                    try
                    {
                        await session.WriteAudioAsync(audioChunk, linked.Token).ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        // A write to a departed session is an ending, not a failure: the write found the
                        // session already gone. For this sealed session
                        // type that can only mean its own teardown has run — the guard at the top of
                        // AudioSocketSession.WriteAudioAsync reads a flag none but that private
                        // terminate sets (TerminateAsync's first statement), and the transport a flush
                        // would touch is what the same terminate closes last (its _client.Dispose()).
                        // Nobody in the process asked for that ending, so it
                        // cancels neither token and neither filter below can see it: it is the far end's
                        // ending, which ends the sequence, seen from the write side, not a fault of the synthesizer.
                        //
                        // Scoped to this one call deliberately. An ObjectDisposedException raised by the
                        // *synthesizer* — a provider client used after its own disposal — still reaches
                        // the failure clause it belongs to, and a transport that breaks while the session
                        // is still connected surfaces as IOException/SocketException and is not caught here.
                        farEndGone = true;
                        break;
                    }
                    catch (IOException) when (!session.IsConnected)
                    {
                        // The same ending reaching the write as a transport failure: the far end reset the
                        // connection, or our own teardown closed it under a flush. A session whose write
                        // fails on its transport ends itself before the exception reaches this frame, so a
                        // disconnected session here means the far end left, not that the synthesizer
                        // failed. A transport failure on a session that is still connected is not caught
                        // and stays a synthesis failure. Scoped to the write call, like the arm above, so
                        // an IOException raised by the synthesizer never lands here.
                        farEndGone = true;
                        break;
                    }
                }

                if (farEndGone)
                {
                    // Leaving the enumeration above disposed the provider sequence rather than
                    // draining an answer nobody can hear.
                    //
                    // Accounted exactly as the barge-in clause below accounts its ending: both are
                    // someone outside the pipeline ending this playback, so the synthesis is cancelled,
                    // not completed — completed means all of its audio was written to the session — and
                    // the tag says who ended it.
                    //
                    // Not the normal-completion tail below: that one adds the turn to the conversation
                    // history and guards tts.syntheses.silent, and neither belongs to a turn whose
                    // listener has gone. The ending is visible at Debug and nowhere an operator pages.
                    VoiceAiLog.PlaybackStoppedSessionEnded(_logger, channelId);
                    ttsEnding = TurnEnding.FarEnd;
                    SpeechSynthesisMetrics.SynthesesCancelled.Add(1, TurnEnding.Tag(ttsEnding));
                    Publish(new SynthesisEndedEvent(
                        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow - synthStart));
                }
                else
                {
                    // The zero-output counter, and the whole reason it is additive: reaching this line means the
                    // synthesizer finished and threw nothing. For the eight WebSocket clients in this SDK
                    // it also means it was not cancelled: their reader alone could report a cancelled
                    // synthesis as a clean end (the receive loop ends the stream in reaction to the same
                    // cancel), so each re-checks its token once the stream has ended and raises
                    // OperationCanceledException into the clauses below. Nor can they arrive here empty —
                    // a clean session with no audio raises SpeechProviderEmptyResultException and lands
                    // in the catch below. What can arrive here empty is the residual: an HTTP-backed
                    // synthesizer, or any third-party subclass of the public base, returning silence in
                    // silence. `ttfaRecorded` is the flag to test because it is set exactly once, on the
                    // first chunk yielded.
                    //
                    // Only the provider is tagged. The two-type discriminator the failure exceptions carry
                    // is not a variable at this site — nothing was thrown here, which is precisely what
                    // makes the sample worth taking.
                    if (!ttfaRecorded)
                    {
                        SpeechSynthesisMetrics.SynthesesSilent.Add(1,
                            new KeyValuePair<string, object?>("voiceai.provider", _tts.ProviderName));
                    }

                    SpeechSynthesisMetrics.SynthesesCompleted.Add(1);
                    Publish(new SynthesisEndedEvent(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow - synthStart));
                    history.Add(new ConversationTurn(transcript, response, DateTimeOffset.UtcNow));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The session's token was cancelled mid-synthesis — by the host or by the session
                // broker's stop or disposal. Counted cancelled so the started synthesis ends in exactly
                // one bucket; no SynthesisEndedEvent, since the session itself is ending.
                ttsEnding = TurnEnding.SessionCancelled;
                SpeechSynthesisMetrics.SynthesesCancelled.Add(1, TurnEnding.Tag(ttsEnding));
                throw;
            }
            catch (OperationCanceledException) when (ttsCts.IsCancellationRequested)
            {
                // A requested ending: a barge-in or a disposal. Nothing else cancels this source, and
                // both reach it only through CancelSynthesis or, when the pipeline was already
                // disposed, at publication above. It is still undisposed here: it is released when
                // this iteration's block ends, after the finally below.
                //
                // The filter reads the source rather than comparing ex.CancellationToken. A synthesizer
                // is handed the linked token, never ttsCts.Token, and one that links sources of its own
                // raises whichever token it observed, so comparing tokens would miss a genuine barge-in
                // (the bridge's ConnectAsync fell into the same trap).
                //
                // Cancelled, not completed: the caller did not hear the answer in full. The tag is
                // whichever of the two cancelled the source first, recorded by that canceller under the
                // gate.
                lock (_ttsGate)
                    ttsEnding = _ttsEnding ?? TurnEnding.BargeIn;
                SpeechSynthesisMetrics.SynthesesCancelled.Add(1, TurnEnding.Tag(ttsEnding));
                Publish(new SynthesisEndedEvent(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow - synthStart));
            }
            catch (Exception ex)
            {
                // Also reached by an OperationCanceledException that neither filter above explains:
                // the synthesizer cancelled itself (an HttpClient.Timeout, a connect deadline it set)
                // while nobody asked it to stop, so the synthesis failed. The tokens the pipeline holds
                // are the discriminator, not the exception's shape or token.
                //
                // The filters run only once await foreach has awaited the enumerator's DisposeAsync,
                // so a barge-in, a disposal or the caller's cancellation that lands while such a
                // cancellation is still unwinding is visible to them, and wins.
                SpeechSynthesisMetrics.SynthesesFailed.Add(1);
                ttsActivity?.SetStatus(ActivityStatusCode.Error);
                VoiceAiLog.PipelineError(_logger, PipelineErrorSource.Tts, channelId, ex.Message);
                Publish(new PipelineErrorEvent(DateTimeOffset.UtcNow, ex.Message, ex, PipelineErrorSource.Tts));
            }
            finally
            {
                // One sample per started synthesis, whatever ended it; a cancelled one says who.
                var ttsLatency = Stopwatch.GetElapsedTime(ttsStart).TotalMilliseconds;
                if (ttsEnding is null)
                    SpeechSynthesisMetrics.SynthesisLatencyMs.Record(ttsLatency);
                else
                    SpeechSynthesisMetrics.SynthesisLatencyMs.Record(ttsLatency, TurnEnding.Tag(ttsEnding));
                lock (_ttsGate)
                    _ttsCts = null;
            }

            _state = PipelineState.Listening;
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ToAsyncEnumerable(
        ReadOnlyMemory<byte>[] frames,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var frame in frames)
        {
            ct.ThrowIfCancellationRequested();
            yield return frame;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private void Publish(VoiceAiPipelineEvent evt) => _events.OnNext(evt);

    /// <summary>
    /// Counts a subscriber's failure, then logs it; what the logger throws goes no further, so the fault stays counted
    /// and the event goes on to the later subscribers.
    /// </summary>
    private void ReportSubscriberFailure(Exception failure, string notification)
    {
        VoiceAiMetrics.PipelineSubscriberFaults.Add(1);
        try
        {
            VoiceAiLog.EventSubscriberFailed(_logger, failure, notification);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The report is the only trace a subscriber's failure leaves besides the count; when it fails too, the
            // fault stays counted and delivery goes on.
        }
    }

    /// <summary>
    /// <see cref="Events"/>: every subscriber is wrapped in its own guard, subscribed to the subject in its place, so
    /// it covers every publish, present and future, with no site to forget.
    /// </summary>
    private sealed class GuardedEvents(VoiceAiPipeline owner) : IObservable<VoiceAiPipelineEvent>
    {
        public IDisposable Subscribe(IObserver<VoiceAiPipelineEvent> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            return owner._events.Subscribe(new SubscriberGuard(owner, observer));
        }
    }

    /// <summary>One subscriber behind its guard. Internal so a test can reach the arm no publish does (<c>OnError</c>).</summary>
    internal sealed class SubscriberGuard(VoiceAiPipeline owner, IObserver<VoiceAiPipelineEvent> inner) : IObserver<VoiceAiPipelineEvent>
    {
        public void OnNext(VoiceAiPipelineEvent value)
        {
            try
            {
                inner.OnNext(value);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                owner.ReportSubscriberFailure(ex, value.GetType().Name);
            }
        }

        public void OnError(Exception error)
        {
            try
            {
                inner.OnError(error);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                owner.ReportSubscriberFailure(ex, "error");
            }
        }

        public void OnCompleted()
        {
            try
            {
                inner.OnCompleted();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                owner.ReportSubscriberFailure(ex, "completion");
            }
        }
    }

    /// <summary>
    /// Asks the synthesis in flight, if any, to stop. This is the only way anything other than
    /// <see cref="PipelineLoop"/> may touch <see cref="_ttsCts"/>.
    /// </summary>
    private void CancelSynthesis(string ending)
    {
        lock (_ttsGate)
        {
            if (_ttsCts is not { IsCancellationRequested: false } cts)
                return;
            _ttsEnding = ending;
            cts.Cancel();
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        // Intent, not mechanism (one owner for the synthesis token): a disposed pipeline
        // wants the synthesis stopped, but PipelineLoop's finally is what releases the source.
        CancelSynthesis(TurnEnding.Disposal);

        // Completed, deliberately not disposed. The two loops outlive this call — Task.WhenAll has
        // not observed them yet — and they publish as they unwind. OnCompleted has already dropped
        // every observer, so those publishes are silent no-ops; Dispose would instead make each one
        // throw ObjectDisposedException, which is the very defect this change exists to remove.
        _events.OnCompleted();
        return ValueTask.CompletedTask;
    }
}
