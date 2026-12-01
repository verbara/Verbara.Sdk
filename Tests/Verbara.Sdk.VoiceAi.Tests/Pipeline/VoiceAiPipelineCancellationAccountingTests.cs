using System.Diagnostics;
using System.Runtime.CompilerServices;
using Verbara.Sdk.Audio;
using Verbara.Sdk.VoiceAi.AudioSocket;
using Verbara.Sdk.VoiceAi.Diagnostics;
using Verbara.Sdk.VoiceAi.Events;
using Verbara.Sdk.VoiceAi.Pipeline;
using Verbara.Sdk.VoiceAi.Testing;
using Verbara.Sdk.VoiceAi.Tests.Internal;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Tests.Pipeline;

/// <summary>
/// Pins how a <see cref="VoiceAiPipeline"/> session is classified when it ends for a reason nobody
/// called a fault (the caller cancelled the token, or the caller disposed the pipeline while the
/// assistant was still speaking), and how a synthesis is classified when a cancellation ends it.
/// </summary>
/// <remarks>
/// <para>
/// Both endings used to arrive at the bare <c>catch</c> that wraps the two loops, which counted a
/// failure and rethrew. <c>ADR-0054</c> settles the disagreement this created with
/// <c>OpenAiRealtimeBridge</c> (<c>ADR-0053</c>): one <c>ISessionHandler</c> interface reports one
/// number, and a requested ending is a completion.
/// </para>
/// <para>
/// A synthesis is classified by the same rule one level down: by whose cancellation ended it. The
/// caller's token and the synthesis's own source (cancelled by a barge-in or a disposal) are requested
/// endings, and a requested ending is not a synthesis failure. A synthesizer that cancels itself while
/// neither is cancelled has failed, and used to be booked as a barge-in (<c>ADR-0050</c> E6/E8: the
/// token is the discriminator). A requested ending counts the synthesis cancelled — never completed,
/// never failed — so every started synthesis ends in exactly one of the three.
/// </para>
/// <para>
/// Nothing here waits on a clock to establish an ordering. The synthesizer parks between chunks, or in
/// its enumerator's <c>DisposeAsync</c> after cancelling itself, and says so; the turn detector — which
/// the pipeline calls synchronously, one call per frame — says which frame it just decided on. Every
/// step is therefore ordered by construction, which is the whole point: a race test built on a delay
/// would reintroduce the defect class <c>ADR-0045</c> and <c>ADR-0053</c> exist about.
/// </para>
/// </remarks>
[Collection(SessionCounterGroup.Name)]
public sealed class VoiceAiPipelineCancellationAccountingTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    private const string MeterName = "Verbara.Sdk.VoiceAi";

    /// <summary>
    /// The synthesis counters are untagged process-wide statics too, and only a pipeline emits them,
    /// so <see cref="SessionCounterGroup"/> isolates them the same way.
    /// </summary>
    private const string TtsMeterName = "Verbara.Sdk.VoiceAi.Tts";

    [Fact]
    public async Task HandleSessionAsync_ShouldEndCleanlyAndStayAccountedFor_WhenTheCallerCancels()
    {
        // Arrange — the session has nothing to do but read frames, so the only thing that can end it
        // is the token.
        var detector = new ScriptedTurnDetector();
        await using var tts = new ParkingSpeechSynthesizer();
        await using var pipeline = BuildPipeline(tts, detector);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var metrics = new MeterCapture(MeterName);
        using var cts = new CancellationTokenSource();

        // Act — the cancelled token goes to the subject and nowhere else (ADR-0052 F3)
        var sessionTask = pipeline.HandleSessionAsync(session, cts.Token).AsTask();
        await client.SendAudioAsync(SilenceFrame(), TestContext.Current.CancellationToken);
        await detector.FirstAnalyzed.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);   // both loops are demonstrably running
        await cts.CancelAsync();

        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert — all of it in one scope, so a pre-fix run reports the whole defect at once
        using (new AssertionScope())
        {
            fault.Should().BeNull("a cancellation the caller asked for is not a fault");
            metrics.Get("voiceai.sessions.started").Should().Be(1);
            metrics.Get("voiceai.sessions.cancelled").Should()
                .Be(1, "the terminal block must run wherever the cancel landed");
            metrics.Get("voiceai.sessions.completed").Should().Be(0, "a cancelled session is not completed");
            metrics.Get("voiceai.sessions.failed").Should().Be(0);
            metrics.GetDouble("voiceai.session.duration_ms").Should().BeGreaterThan(0);
        }

        await CleanupAsync(client, server);
    }

    // ---- A session ends in exactly one of completed, failed or cancelled ----

    /// <summary>
    /// A session the caller cancelled is counted in <c>voiceai.sessions.cancelled</c> and in no other
    /// ending, and its duration sample says so. The counter is read by name, so before it exists it reads
    /// as no measurement and the assertion, not the build, fails.
    /// </summary>
    [Fact]
    public async Task HandleSessionAsync_ShouldCountTheSessionCancelled_WhenTheCallerCancels()
    {
        // Arrange — nothing to do but read frames, so the only thing that can end the session is the token.
        var detector = new ScriptedTurnDetector();
        await using var tts = new ParkingSpeechSynthesizer();
        await using var pipeline = BuildPipeline(tts, detector);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var metrics = new MeterCapture(MeterName);
        using var cts = new CancellationTokenSource();

        var sessionTask = pipeline.HandleSessionAsync(session, cts.Token).AsTask();
        await client.SendAudioAsync(SilenceFrame(), TestContext.Current.CancellationToken);
        await detector.FirstAnalyzed.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act
        await cts.CancelAsync();
        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            fault.Should().BeNull("a cancellation the caller asked for is not rethrown");
            metrics.Get("voiceai.sessions.started").Should().Be(1);
            metrics.Get("voiceai.sessions.cancelled").Should().Be(1, "the caller's token ended the session");
            metrics.Get("voiceai.sessions.completed").Should().Be(0, "a cancelled session is not completed");
            metrics.Get("voiceai.sessions.failed").Should().Be(0);
            metrics.Tags("voiceai.session.duration_ms").Should().ContainSingle()
                .Which.Should().Be(
                    "voiceai.ending=session-cancelled",
                    "the one duration sample of a cancelled session carries what ended it");
        }

        await CleanupAsync(client, server);
    }

    /// <summary>What ends a session in the partition theory below.</summary>
    public enum SessionEnding
    {
        /// <summary>The far end sends a hangup frame; nobody in the process asked for the ending.</summary>
        FarEndHangsUp,

        /// <summary>The handler ends with an exception it rethrows.</summary>
        HandlerFails,

        /// <summary>The token handed to <c>HandleSessionAsync</c> is cancelled.</summary>
        HostCancels,

        /// <summary>The broker's graceful stop ends the session with a hangup frame and cancels no token.</summary>
        BrokerStopsGracefully,

        /// <summary>
        /// The broker's stop runs out of budget (its token is cancelled) while the handler is parked inside
        /// a synthesis, so the parked handler sees its own token cancelled.
        /// </summary>
        BrokerStopsPastItsBudget,
    }

    /// <summary>
    /// Every session the pipeline starts is counted in exactly one of completed, failed or cancelled, and
    /// each ending lands in its own bucket: cancelled only when the handler token was cancelled. The sum
    /// <c>started = completed + failed + cancelled</c> is checked as a guard; it is not what turns red
    /// before the fix, because the old <c>finally</c> counted completed for everything not failed.
    /// </summary>
    [Theory]
    [InlineData(SessionEnding.FarEndHangsUp)]
    [InlineData(SessionEnding.HandlerFails)]
    [InlineData(SessionEnding.HostCancels)]
    [InlineData(SessionEnding.BrokerStopsGracefully)]
    [InlineData(SessionEnding.BrokerStopsPastItsBudget)]
    public async Task HandleSessionAsync_ShouldCountTheSessionInItsOwnBucket_WhateverEndsIt(SessionEnding ending)
    {
        using var metrics = new MeterCapture(MeterName);
        var fault = ending is SessionEnding.BrokerStopsGracefully or SessionEnding.BrokerStopsPastItsBudget
            ? await EndBehindTheBrokerAsync(ending, metrics)
            : await EndDirectlyAsync(ending);

        var (completed, failed, cancelled) = ending switch
        {
            SessionEnding.HostCancels or SessionEnding.BrokerStopsPastItsBudget => (0L, 0L, 1L),
            SessionEnding.HandlerFails => (0L, 1L, 0L),
            _ => (1L, 0L, 0L),
        };

        using (new AssertionScope())
        {
            if (ending == SessionEnding.HandlerFails)
                fault.Should().BeOfType<InvalidOperationException>("a handler failure is rethrown");
            else
                fault.Should().BeNull("no other ending here is rethrown ({0})", ending);

            metrics.Get("voiceai.sessions.cancelled").Should().Be(cancelled, "ending {0}", ending);
            metrics.Get("voiceai.sessions.completed").Should().Be(completed, "ending {0}", ending);
            metrics.Get("voiceai.sessions.failed").Should().Be(failed, "ending {0}", ending);
            metrics.Tags("voiceai.session.duration_ms").Should().ContainSingle(
                    "one duration sample per session ({0})", ending)
                .Which.Should().Be(
                    cancelled == 1 ? "voiceai.ending=session-cancelled" : string.Empty,
                    "the sample is tagged only when the session was cancelled ({0})", ending);

            // Guard, not the red: one session started, and it ended in exactly one bucket.
            var started = metrics.Get("voiceai.sessions.started");
            started.Should().Be(1);
            (metrics.Get("voiceai.sessions.completed") + metrics.Get("voiceai.sessions.failed")
                + metrics.Get("voiceai.sessions.cancelled")).Should().Be(started, "ending {0}", ending);
        }
    }

    /// <summary>Runs one session by calling <c>HandleSessionAsync</c> directly and ends it as asked.</summary>
    private static async Task<Exception?> EndDirectlyAsync(SessionEnding ending)
    {
        ITurnDetector detector = ending == SessionEnding.HandlerFails
            ? new ThrowingTurnDetector()
            : new ScriptedTurnDetector();
        await using var tts = new ParkingSpeechSynthesizer();
        await using var pipeline = BuildPipeline(tts, detector);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var cts = new CancellationTokenSource();

        var sessionTask = pipeline.HandleSessionAsync(session, cts.Token).AsTask();
        await client.SendAudioAsync(SilenceFrame());

        switch (ending)
        {
            case SessionEnding.FarEndHangsUp:
                await ((ScriptedTurnDetector)detector).FirstAnalyzed.WaitAsync(SignalTimeout);
                await client.SendHangupAsync();
                break;

            case SessionEnding.HostCancels:
                await ((ScriptedTurnDetector)detector).FirstAnalyzed.WaitAsync(SignalTimeout);
                await cts.CancelAsync();
                break;

            case SessionEnding.HandlerFails:
                // The first frame throws out of the monitor loop, which is the handler failing.
                break;
        }

        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout));
        await CleanupAsync(client, server);
        return fault;
    }

    /// <summary>
    /// Runs one session behind a real <see cref="VoiceAiSessionBroker"/> and ends it through the broker's
    /// stop: graceful (a hangup frame, no token cancelled), or past its budget with the handler parked in
    /// a synthesis. The handler's return is the pipeline's session counter, which it records last.
    /// </summary>
    private static async Task<Exception?> EndBehindTheBrokerAsync(SessionEnding ending, MeterCapture metrics)
    {
        var detector = ending == SessionEnding.BrokerStopsPastItsBudget
            ? new ScriptedTurnDetector(TurnAction.SpeechStarted, TurnAction.EndOfUtterance)
            : new ScriptedTurnDetector();
        await using var tts = new ParkingSpeechSynthesizer();
        await using var pipeline = BuildPipeline(tts, detector);
        await using var server = new AudioSocketServer(
            new AudioSocketOptions { Port = 0 }, NullLogger<AudioSocketServer>.Instance);
        using var broker = new VoiceAiSessionBroker(server, pipeline, NullLogger<VoiceAiSessionBroker>.Instance);
        await broker.StartAsync(CancellationToken.None);
        await server.StartAsync(CancellationToken.None);

        // 127.0.0.1, never "localhost": the name resolves ::1 first on this host.
        await using var client = new AudioSocketClient("127.0.0.1", server.BoundPort, Guid.NewGuid());
        await client.ConnectAsync(CancellationToken.None);

        if (ending == SessionEnding.BrokerStopsGracefully)
        {
            await client.SendAudioAsync(SilenceFrame());
            await detector.FirstAnalyzed.WaitAsync(SignalTimeout);
            await broker.StopAsync(CancellationToken.None).WaitAsync(SignalTimeout);
        }
        else
        {
            await client.SendAudioAsync(VoiceFrame());
            await detector.Analyzed(0).WaitAsync(SignalTimeout);
            await client.SendAudioAsync(VoiceFrame());
            await detector.Analyzed(1).WaitAsync(SignalTimeout);
            await tts.Parked.WaitAsync(SignalTimeout);

            // Started, then its token cancelled, then awaited: the stop has run out of budget while the
            // handler is parked inside the synthesis.
            using var stopToken = new CancellationTokenSource();
            var stopping = broker.StopAsync(stopToken.Token);
            await stopToken.CancelAsync();
            await stopping.WaitAsync(SignalTimeout);
            broker.Dispose();
        }

        return await Record.ExceptionAsync(() => metrics.SessionEnded.WaitAsync(SignalTimeout));
    }

    [Fact]
    public async Task HandleSessionAsync_ShouldEndCleanlyAndStayAccountedFor_WhenABargeInFollowsDisposal()
    {
        // Arrange — three frames drive the whole session: speech, end of utterance, barge-in. The
        // synthesizer parks after its first chunk, so the barge-in lands while a synthesis is live.
        var detector = new ScriptedTurnDetector(
            TurnAction.SpeechStarted, TurnAction.EndOfUtterance, TurnAction.BargIn);
        await using var tts = new ParkingSpeechSynthesizer();
        var pipeline = BuildPipeline(tts, detector);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var metrics = new MeterCapture(MeterName);

        var sessionTask = pipeline.HandleSessionAsync(session, CancellationToken.None).AsTask();

        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(0).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(1).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // The synthesizer has yielded and parked, so `_ttsCts` is assigned and PipelineLoop's
        // `finally` has not run. Both facts are established by a signal, not by elapsed time.
        await tts.Parked.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act — dispose while the assistant is mid-sentence, then barge in on top of it.
        await pipeline.DisposeAsync();
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(2).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Let the parked synthesis go, so the session can finish however it is going to finish.
        // Pre-fix the barge-in has already thrown out of AudioMonitorLoop by now; releasing is what
        // stops Task.WhenAll waiting forever on the loop that is still parked.
        tts.Release();
        await SendHangupToleratingATornDownSessionAsync(client);

        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            fault.Should().BeNull(
                "a barge-in is a feature working; disposing the pipeline must not turn it into a throw");
            metrics.Get("voiceai.sessions.failed").Should()
                .Be(0, "nothing failed — the caller barged in and the caller disposed");
            metrics.Get("voiceai.sessions.completed").Should().Be(1);
        }

        await CleanupAsync(client, server);
    }

    // ---- A synthesis ended by a cancellation: whose cancellation it was decides what it counts as ----

    /// <summary>The shapes a synthesizer's own cancellation takes when nobody asked it to stop.</summary>
    public enum OwnCancellation
    {
        /// <summary>
        /// What an elapsed <c>HttpClient.Timeout</c> raises: a <see cref="TaskCanceledException"/> whose
        /// inner exception is a <see cref="TimeoutException"/>, carrying the token of a source the
        /// synthesizer owns and has cancelled.
        /// </summary>
        HttpClientTimeout,

        /// <summary>
        /// A bare <see cref="OperationCanceledException"/>, which any implementation of the public base
        /// is free to raise from a deadline of its own.
        /// </summary>
        PlainOperationCanceled,
    }

    /// <summary>The cancellations that end a synthesis because somebody asked it to stop.</summary>
    public enum RequestedEnding
    {
        /// <summary>The caller speaks over the assistant, which cancels the synthesis's own source.</summary>
        BargIn,

        /// <summary>The pipeline is disposed, which cancels the same source a barge-in does.</summary>
        PipelineDisposal,

        /// <summary>The caller cancels the token it handed the session.</summary>
        CallerToken,
    }

    /// <summary>
    /// A synthesizer that cancels itself, while nobody the pipeline answers to asked it to stop, has
    /// failed: the caller heard nothing, or heard the answer cut off. It is reported the way every
    /// other synthesis failure is, instead of being booked as the barge-in the unfiltered <c>catch</c>
    /// assumed every non-caller cancellation to be.
    /// </summary>
    /// <remarks>
    /// Two real inputs were measured reaching that <c>catch</c> with the caller's token live, and both
    /// were a <see cref="TaskCanceledException"/> carrying a cancelled token the pipeline never held:
    /// an elapsed <c>HttpClient.Timeout</c>, and <c>DeepgramSpeechSynthesizer</c>'s own connect
    /// deadline. The <see cref="OwnCancellation.HttpClientTimeout"/> shape carries such a token too, so
    /// a filter that also trusted the exception's token fails here. The plain shape stands for any
    /// other implementation of the public base. Each shape is raised before any audio and after one
    /// chunk has been written to the session, so a filter that asked whether audio had already been
    /// played fails here.
    /// </remarks>
    [Theory]
    [InlineData(OwnCancellation.HttpClientTimeout, 0)]
    [InlineData(OwnCancellation.PlainOperationCanceled, 0)]
    [InlineData(OwnCancellation.HttpClientTimeout, 1)]
    [InlineData(OwnCancellation.PlainOperationCanceled, 1)]
    public async Task HandleSessionAsync_ShouldPublishTtsPipelineError_WhenSynthesizerCancelsOnItsOwn(
        OwnCancellation shape, int chunksBeforeCancelling)
    {
        // Arrange — the synthesizer yields its chunks, cancels a source of its own, then throws from
        // the MoveNextAsync after them. The pipeline writes each chunk to the session before it asks
        // for the next one.
        var detector = new ScriptedTurnDetector(TurnAction.SpeechStarted, TurnAction.EndOfUtterance);
        await using var tts = new SelfCancellingSpeechSynthesizer(
            ownToken => OwnCancellationOf(shape, ownToken), chunksBeforeCancelling);
        var logger = new RecordingLogger();
        await using var pipeline = BuildPipeline(tts, detector, logger);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var sessionMetrics = new MeterCapture(MeterName);
        using var ttsMetrics = new MeterCapture(TtsMeterName);
        using var activities = new SynthesisActivityRecorder();
        using var capture = new PipelineEventCapture(pipeline);

        // Act — no caller token at all, no barge-in and no disposal.
        var sessionTask = pipeline.HandleSessionAsync(session, CancellationToken.None).AsTask();
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(0).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(1).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Either ending of the response cycle completes this wait, so an unfixed pipeline fails on
        // the assertions below rather than on the bound.
        await capture.WaitForResponseCycle().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        await client.SendHangupAsync(TestContext.Current.CancellationToken);
        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert — after the session ended, so the synthesis activity has already stopped.
        using (new AssertionScope())
        {
            // The premise a filter that trusted the exception's token trips on: the measured shape
            // carries a token its synthesizer cancelled, and the plain shape carries none.
            tts.OwnCancellation.CancellationToken.IsCancellationRequested.Should()
                .Be(shape == OwnCancellation.HttpClientTimeout);

            fault.Should().BeNull("a failed synthesis is reported, not rethrown");
            capture.Events.OfType<PipelineErrorEvent>().Should().ContainSingle(
                e => e.Source == PipelineErrorSource.Tts && ReferenceEquals(e.Exception, tts.OwnCancellation),
                "the synthesizer cancelled itself while nobody had asked it to stop");
            capture.Events.OfType<SynthesisEndedEvent>().Should()
                .BeEmpty("a synthesis that failed did not end");
            ttsMetrics.Get("tts.syntheses.started").Should().Be(1);
            ttsMetrics.Get("tts.syntheses.completed").Should().Be(0);
            ttsMetrics.Get("tts.syntheses.failed").Should().Be(1);
            ttsMetrics.Get("tts.syntheses.silent").Should()
                .Be(0, "only a synthesis that completes can be counted silent");
            (ttsMetrics.GetDouble("tts.synthesis.ttfa_ms") > 0).Should().Be(
                chunksBeforeCancelling > 0, "time to first audio is recorded exactly when audio was yielded");
            ttsMetrics.GetDouble("tts.synthesis.latency_ms").Should().BeGreaterThan(0);
            sessionMetrics.Get("voiceai.sessions.failed").Should()
                .Be(0, "a failed synthesis fails its turn, not the session");
            sessionMetrics.Get("voiceai.sessions.completed").Should().Be(1);
            logger.Entries.Should().ContainSingle(
                e => e.Level == LogLevel.Warning && e.Message.Contains("[Tts]", StringComparison.Ordinal));
            activities.Statuses.Should().Equal(ActivityStatusCode.Error);
        }

        await CleanupAsync(client, server);
    }

    /// <summary>
    /// A synthesis that failed because the synthesizer cancelled itself fails its turn, not the
    /// conversation: the pipeline goes on to recognise, handle and synthesise the caller's next
    /// utterance.
    /// </summary>
    /// <remarks>
    /// The synthesizer cancels only its first synthesis and answers the second, so the second response
    /// cycle ends only if the loop went on past the failure.
    /// </remarks>
    [Fact]
    public async Task HandleSessionAsync_ShouldAnswerTheNextUtterance_WhenSynthesizerCancelsOnItsOwn()
    {
        // Arrange — two utterances, each a speech frame followed by an end-of-utterance frame.
        var detector = new ScriptedTurnDetector(
            TurnAction.SpeechStarted, TurnAction.EndOfUtterance,
            TurnAction.SpeechStarted, TurnAction.EndOfUtterance);
        await using var tts = new SelfCancellingSpeechSynthesizer(
            ownToken => OwnCancellationOf(OwnCancellation.HttpClientTimeout, ownToken),
            chunksBeforeCancelling: 0);
        await using var pipeline = BuildPipeline(tts, detector);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var sessionMetrics = new MeterCapture(MeterName);
        using var ttsMetrics = new MeterCapture(TtsMeterName);
        using var capture = new PipelineEventCapture(pipeline);

        var sessionTask = pipeline.HandleSessionAsync(session, CancellationToken.None).AsTask();
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(0).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(1).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await capture.WaitForResponseCycle().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act — the caller speaks again after the failed synthesis.
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(2).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(3).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // A loop that stopped after the failure never ends a second cycle. The wait is recorded rather
        // than thrown, so that case is reported together with the counters below.
        var secondCycle = await Record.ExceptionAsync(
            () => capture.WaitForResponseCycle(2).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        await client.SendHangupAsync(TestContext.Current.CancellationToken);
        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            secondCycle.Should().BeNull("the pipeline goes on to the caller's next utterance");
            fault.Should().BeNull("a failed synthesis is reported, not rethrown");
            capture.Events.OfType<TranscriptReceivedEvent>().Should()
                .HaveCount(2, "both utterances were recognised");
            capture.Events.OfType<ResponseGeneratedEvent>().Should()
                .HaveCount(2, "both transcripts were handled");
            ttsMetrics.Get("tts.syntheses.started").Should().Be(2, "both responses were synthesised");
            ttsMetrics.Get("tts.syntheses.failed").Should().Be(1);
            ttsMetrics.Get("tts.syntheses.completed").Should().Be(1, "nothing cancelled the second synthesis");
            capture.Events.OfType<PipelineErrorEvent>().Should().ContainSingle(
                e => e.Source == PipelineErrorSource.Tts && ReferenceEquals(e.Exception, tts.OwnCancellation));
            capture.Events.OfType<SynthesisEndedEvent>().Should().ContainSingle();
            sessionMetrics.Get("voiceai.sessions.failed").Should().Be(0);
            sessionMetrics.Get("voiceai.sessions.completed").Should().Be(1);
        }

        await CleanupAsync(client, server);
    }

    /// <summary>
    /// The first control, and the half that keeps the fix from over-correcting: a barge-in cancels the
    /// synthesis's own source, so it stays a requested ending and is not a synthesis failure.
    /// </summary>
    [Fact]
    public async Task HandleSessionAsync_ShouldNotReportASynthesisFailure_WhenABargeInCancelsIt()
    {
        // Arrange — speech, end of utterance, then a barge-in while the synthesizer is parked.
        var detector = new ScriptedTurnDetector(
            TurnAction.SpeechStarted, TurnAction.EndOfUtterance, TurnAction.BargIn);
        await using var tts = new ParkingSpeechSynthesizer();
        var logger = new RecordingLogger();
        await using var pipeline = BuildPipeline(tts, detector, logger);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var sessionMetrics = new MeterCapture(MeterName);
        using var ttsMetrics = new MeterCapture(TtsMeterName);
        using var activities = new SynthesisActivityRecorder();
        using var capture = new PipelineEventCapture(pipeline);

        var sessionTask = pipeline.HandleSessionAsync(session, CancellationToken.None).AsTask();
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(0).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(1).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await tts.Parked.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act — the caller speaks over the assistant.
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(2).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await capture.WaitForResponseCycle().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        await client.SendHangupAsync(TestContext.Current.CancellationToken);
        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            fault.Should().BeNull();
            capture.Events.OfType<BargInDetectedEvent>().Should().ContainSingle();
            capture.Events.OfType<PipelineErrorEvent>().Should()
                .BeEmpty("a barge-in is a feature working, not a failed synthesis");
            ttsMetrics.Get("tts.syntheses.failed").Should().Be(0);
            sessionMetrics.Get("voiceai.sessions.failed").Should().Be(0);
            logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
            activities.Statuses.Should().ContainSingle().Which.Should().NotBe(ActivityStatusCode.Error);

            // Cut short by the caller, so cancelled and not completed; it still ends with its event.
            ttsMetrics.Get("tts.syntheses.completed").Should().Be(0, "a barge-in is not a completed synthesis");
            ttsMetrics.Get("tts.syntheses.cancelled").Should().Be(1, "a barge-in cancels the synthesis");
            capture.Events.OfType<SynthesisEndedEvent>().Should().ContainSingle();
        }

        await CleanupAsync(client, server);
    }

    /// <summary>
    /// The second control: disposing the pipeline mid-synthesis cancels the same source a barge-in
    /// does, so it is a requested ending too. Its events are no witness: disposal completes the event
    /// stream, and whether the synthesis publishes before that depends on where the cancellation's
    /// continuation runs, so the counters, the log and the activity carry the assertion.
    /// </summary>
    [Fact]
    public async Task HandleSessionAsync_ShouldNotReportASynthesisFailure_WhenDisposalCancelsIt()
    {
        // Arrange
        var detector = new ScriptedTurnDetector(TurnAction.SpeechStarted, TurnAction.EndOfUtterance);
        await using var tts = new ParkingSpeechSynthesizer();
        var logger = new RecordingLogger();
        var pipeline = BuildPipeline(tts, detector, logger);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var sessionMetrics = new MeterCapture(MeterName);
        using var ttsMetrics = new MeterCapture(TtsMeterName);
        using var activities = new SynthesisActivityRecorder();

        var sessionTask = pipeline.HandleSessionAsync(session, CancellationToken.None).AsTask();
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(0).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(1).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await tts.Parked.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act — nothing releases the parked synthesis before the assertions, so the session can only
        // finish once the cancellation raised by this disposal has run through PipelineLoop's catch.
        await pipeline.DisposeAsync();
        await client.SendHangupAsync(TestContext.Current.CancellationToken);
        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            fault.Should().BeNull();
            ttsMetrics.Get("tts.syntheses.failed").Should()
                .Be(0, "disposing the pipeline asked the synthesis to stop");
            sessionMetrics.Get("voiceai.sessions.failed").Should().Be(0);
            logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
            activities.Statuses.Should().ContainSingle().Which.Should().NotBe(ActivityStatusCode.Error);

            // Cut short by the disposal, so cancelled and not completed, as for a barge-in.
            ttsMetrics.Get("tts.syntheses.completed").Should().Be(0, "a disposal is not a completed synthesis");
            ttsMetrics.Get("tts.syntheses.cancelled").Should().Be(1, "a disposal cancels the synthesis");
        }

        await CleanupAsync(client, server);
    }

    /// <summary>
    /// The third control: the caller's own cancellation during a synthesis belongs to the caller. The
    /// loop rethrows it and the session counts itself cancelled, not failed (<c>ADR-0054</c> R1), so it is not a
    /// synthesis failure either.
    /// </summary>
    [Fact]
    public async Task HandleSessionAsync_ShouldNotReportASynthesisFailure_WhenTheCallerCancelsIt()
    {
        // Arrange
        var detector = new ScriptedTurnDetector(TurnAction.SpeechStarted, TurnAction.EndOfUtterance);
        await using var tts = new ParkingSpeechSynthesizer();
        var logger = new RecordingLogger();
        await using var pipeline = BuildPipeline(tts, detector, logger);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var sessionMetrics = new MeterCapture(MeterName);
        using var ttsMetrics = new MeterCapture(TtsMeterName);
        using var activities = new SynthesisActivityRecorder();
        using var capture = new PipelineEventCapture(pipeline);
        using var cts = new CancellationTokenSource();

        var sessionTask = pipeline.HandleSessionAsync(session, cts.Token).AsTask();
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(0).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(1).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await tts.Parked.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act — the cancelled token goes to the subject and nowhere else (ADR-0052 F3). Nothing
        // releases the parked synthesis, so the session can only finish through this cancellation.
        await cts.CancelAsync();
        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            fault.Should().BeNull("a cancellation the caller asked for is not a fault");
            capture.Events.OfType<PipelineErrorEvent>().Should().BeEmpty();
            ttsMetrics.Get("tts.syntheses.failed").Should()
                .Be(0, "the caller asked the synthesis to stop");
            sessionMetrics.Get("voiceai.sessions.failed").Should().Be(0);
            sessionMetrics.Get("voiceai.sessions.cancelled").Should().Be(1, "the caller's token ended the session");
            sessionMetrics.Get("voiceai.sessions.completed").Should().Be(0, "a cancelled session is not completed");
            logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
            activities.Statuses.Should().ContainSingle().Which.Should().NotBe(ActivityStatusCode.Error);

            // Today's accounting, not a requirement: the caller's clause counts the synthesis as
            // neither completed nor failed, and publishes nothing for it.
            ttsMetrics.Get("tts.syntheses.completed").Should().Be(0);
            capture.Events.OfType<SynthesisEndedEvent>().Should().BeEmpty();
        }

        await CleanupAsync(client, server);
    }

    /// <summary>
    /// A requested ending outranks the synthesizer's own cancellation when both are visible: a
    /// barge-in, a disposal or the caller's cancellation that lands while that cancellation is still
    /// unwinding is not reported as a synthesis failure.
    /// </summary>
    /// <remarks>
    /// The race is ordered by a seam, not by a sleep. <c>await foreach</c> awaits the enumerator's
    /// <c>DisposeAsync</c> before the exception reaches <c>PipelineLoop</c>'s catch filters, because an
    /// <c>await</c> in a <c>finally</c> is lowered as a catch, the await and a rethrow. The synthesizer
    /// throws its own cancellation from <c>MoveNextAsync</c> and parks in <c>DisposeAsync</c>; the
    /// test lands the requested ending there, proves it has cancelled what it cancels, and only then
    /// lets the synthesizer go. The exception carries an inner <see cref="TimeoutException"/>, so a
    /// filter that also asked what the exception looks like fails here.
    /// </remarks>
    [Theory]
    [InlineData(RequestedEnding.BargIn, 0L)]
    [InlineData(RequestedEnding.PipelineDisposal, 0L)]
    [InlineData(RequestedEnding.CallerToken, 0L)]
    public async Task HandleSessionAsync_ShouldNotReportASynthesisFailure_WhenARequestedEndingLandsWhileTheOwnCancellationUnwinds(
        RequestedEnding ending, long completed)
    {
        // Arrange
        var detector = new ScriptedTurnDetector(
            TurnAction.SpeechStarted, TurnAction.EndOfUtterance, TurnAction.BargIn);
        await using var tts = new UnwindingSelfCancellingSpeechSynthesizer();
        var logger = new RecordingLogger();
        await using var pipeline = BuildPipeline(tts, detector, logger);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var sessionMetrics = new MeterCapture(MeterName);
        using var ttsMetrics = new MeterCapture(TtsMeterName);
        using var activities = new SynthesisActivityRecorder();
        using var capture = new PipelineEventCapture(pipeline);
        using var cts = new CancellationTokenSource();

        var sessionTask = pipeline.HandleSessionAsync(session, cts.Token).AsTask();
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(0).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(1).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // The synthesizer has thrown its own cancellation, and PipelineLoop is awaiting the
        // enumerator's DisposeAsync: the synthesis source is still published, and no filter has run.
        await tts.Unwinding.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act — land the requested ending while the synthesizer is parked, then let it go.
        switch (ending)
        {
            case RequestedEnding.BargIn:
                await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);

                // Published on the monitor loop after CancelSynthesis has returned.
                await capture.WaitFor<BargInDetectedEvent>().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
                break;

            case RequestedEnding.PipelineDisposal:
                // Cancels the synthesis's own source before it returns.
                await pipeline.DisposeAsync();
                break;

            case RequestedEnding.CallerToken:
                await cts.CancelAsync();
                break;
        }

        tts.Release();
        await client.SendHangupAsync(TestContext.Current.CancellationToken);
        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert — after the session ended, so the synthesis activity has already stopped.
        using (new AssertionScope())
        {
            fault.Should().BeNull("a requested ending is not a fault");
            ttsMetrics.Get("tts.syntheses.failed").Should()
                .Be(0, "the requested ending was visible before the pipeline classified the synthesis");
            logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
            activities.Statuses.Should().ContainSingle().Which.Should().NotBe(ActivityStatusCode.Error);
            sessionMetrics.Get("voiceai.sessions.failed").Should().Be(0);

            // Only the caller's token cancels the session; a barge-in or a disposal ends the synthesis
            // and the session then ends at the hangup, so it is completed.
            var sessionCancelled = ending == RequestedEnding.CallerToken ? 1L : 0L;
            sessionMetrics.Get("voiceai.sessions.cancelled").Should()
                .Be(sessionCancelled, "the session is cancelled only when its token was ({0})", ending);
            sessionMetrics.Get("voiceai.sessions.completed").Should()
                .Be(1L - sessionCancelled, "the session is completed unless its token was cancelled ({0})", ending);

            // Disposal completes the event stream, so for that ending the counter, the log and the
            // activity above carry this assertion.
            capture.Events.OfType<PipelineErrorEvent>().Should().BeEmpty();

            // Every requested ending cuts the synthesis short: cancelled once, never completed.
            ttsMetrics.Get("tts.syntheses.completed").Should().Be(completed);
            ttsMetrics.Get("tts.syntheses.cancelled").Should()
                .Be(1, "the requested ending ({0}) cancelled the synthesis", ending);
        }

        await CleanupAsync(client, server);
    }

    // ---- A write that finds the audio session already gone: the far end left, nothing failed ----

    /// <summary>
    /// The regression. The commonest ending a call has — the caller hangs up while the assistant is
    /// still speaking — reaches <c>session.WriteAudioAsync</c> as an
    /// <see cref="ObjectDisposedException"/>. Nobody in the process asked for that ending, so it
    /// cancels neither the caller's token nor the synthesis's own source and neither cancellation
    /// filter can see it; the write therefore lands in the clause that books a synthesis failure
    /// (<c>ADR-0057</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ordered by construction, never by a delay. <c>AudioSocketSession</c>'s teardown runs for every
    /// ending it has, sets its disposed flag as its first statement, and only then fires
    /// <c>OnHangup</c> (<c>ReadLoopAsync</c>'s <c>finally</c> and <c>TerminateAsync</c>'s first statement). A subscription taken
    /// before the session starts therefore turns that event into the proof that the next write must
    /// throw, rather than a hint that it probably will.
    /// </para>
    /// <para>
    /// The synthesizer parks between its two chunks, so the first is written to a session that is
    /// still live and the second to one that has already been torn down — the single fact the whole
    /// test is built to establish.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task HandleSessionAsync_ShouldNotReportASynthesisFailure_WhenTheFarEndHangsUpMidPlayback()
    {
        // Arrange — no barge-in, no disposal, and a caller token that is never cancelled, so the
        // only thing that can end this playback is the far end leaving.
        var detector = new ScriptedTurnDetector(TurnAction.SpeechStarted, TurnAction.EndOfUtterance);
        await using var tts = new KeepsSpeakingAfterTheParkSpeechSynthesizer();
        var logger = new RecordingLogger();
        await using var pipeline = BuildPipeline(tts, detector, logger);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var sessionMetrics = new MeterCapture(MeterName);
        using var ttsMetrics = new MeterCapture(TtsMeterName);
        using var activities = new SynthesisActivityRecorder();
        using var capture = new PipelineEventCapture(pipeline);

        // Subscribed before the session starts, so the event cannot be missed, and read as an
        // ordering primitive: the flag the next write reads is already set when this completes.
        TaskCompletionSource hungUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHangup += () => hungUp.TrySetResult();

        var sessionTask = pipeline.HandleSessionAsync(session, CancellationToken.None).AsTask();
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(0).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(1).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // The first chunk has been written, to a session that was still connected.
        await tts.Parked.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act — the caller hangs up mid-answer, and only once the session has genuinely torn its
        // transport down does the rest of the answer arrive.
        await client.SendHangupAsync(TestContext.Current.CancellationToken);
        await hungUp.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        tts.Release();

        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert — all of it in one scope, so a pre-fix run reports the whole defect at once.
        using (new AssertionScope())
        {
            fault.Should().BeNull("the caller hanging up is how a call ends, not how it fails");
            ttsMetrics.Get("tts.syntheses.failed").Should()
                .Be(0, "nothing failed — the far end left while the assistant was still speaking");
            capture.Events.OfType<PipelineErrorEvent>().Should()
                .BeEmpty("a departed session is not a provider letting the pipeline down");
            logger.Entries.Should().NotContain(
                e => e.Level >= LogLevel.Warning,
                "the way every call normally ends must not reach the stream an operator pages on");
            logger.Entries.Should().ContainSingle(
                e => e.Level == LogLevel.Debug
                     && e.Message.Contains("the audio session had already ended", StringComparison.Ordinal),
                "the requirement asks for the ending to be visible in the log below Warning, so the "
                + "entry must be written and not merely available to write");
            activities.Statuses.Should().ContainSingle().Which.Should().NotBe(ActivityStatusCode.Error);
            sessionMetrics.Get("voiceai.sessions.failed").Should().Be(0);
            sessionMetrics.Get("voiceai.sessions.completed").Should().Be(1);

            // Playback stops rather than draining an answer nobody can hear. An async iterator's
            // DisposeAsync unwinds through `finally` blocks only, so the third increment — the one
            // after the second `yield return` — runs if and only if the pipeline asked again.
            tts.ChunksPulled.Should().Be(
                2, "the pipeline stops pulling audio once the far end is gone");

            // Cut short by the far end leaving, so cancelled and not completed; it still ends with its
            // event.
            ttsMetrics.Get("tts.syntheses.completed").Should()
                .Be(0, "the caller did not hear the whole answer");
            ttsMetrics.Get("tts.syntheses.cancelled").Should().Be(1, "the far end leaving cancels the synthesis");
            capture.Events.OfType<SynthesisEndedEvent>().Should().ContainSingle();
        }

        await CleanupAsync(client, server);
    }

    /// <summary>
    /// The far end leaving by resetting the connection mid-playback is the far end leaving, whatever
    /// exception the write meets: the synthesis is counted cancelled with <c>voiceai.ending=far-end</c>,
    /// never failed, and no pipeline error is published. A reset reaches the write as an
    /// <see cref="IOException"/>, not the <see cref="ObjectDisposedException"/> a torn-down session raises,
    /// so the guard that reads only the latter booked it as a synthesis failure.
    /// </summary>
    /// <remarks>
    /// A real server and a raw far end that never reads: the synthesizer streams until the socket's
    /// buffers are full, says it is speaking once a chunk has been written, and the far end then resets
    /// (<c>SO_LINGER</c> 0). Repeated 20 times inside the test; measured on the base, the write threw
    /// <see cref="IOException"/> for this ending 300 of 300.
    /// </remarks>
    [Fact]
    public async Task HandleSessionAsync_ShouldNotReportASynthesisFailure_WhenTheFarEndResetsMidPlayback()
    {
        const int Runs = 20;
        var outcomes = new List<string>();
        for (var run = 0; run < Runs; run++)
            outcomes.Add(await ResetMidPlaybackOnceAsync());

        const string Expected = "cancelled=[voiceai.ending=far-end] failed=0 errors=0 fault=none";
        var tally = string.Join("; ", outcomes.GroupBy(o => o).Select(g => $"{g.Count()}x {g.Key}"));
        outcomes.Count(o => o == Expected).Should().Be(
            Runs, "every reset mid-playback is the far end leaving, not a synthesis failure (runs: {0})", tally);
    }

    /// <summary>One session whose far end resets mid-playback; returns what the session counted and published.</summary>
    private static async Task<string> ResetMidPlaybackOnceAsync()
    {
        var detector = new ScriptedTurnDetector(TurnAction.SpeechStarted, TurnAction.EndOfUtterance);
        await using var tts = new EndlessSpeechSynthesizer();
        await using var pipeline = BuildPipeline(tts, detector);
        await using var server = new AudioSocketServer(
            new AudioSocketOptions { Port = 0 }, NullLogger<AudioSocketServer>.Instance);
        TaskCompletionSource<AudioSocketSession> accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnSessionStarted += s => { accepted.TrySetResult(s); return ValueTask.CompletedTask; };
        await server.StartAsync(CancellationToken.None);
        using var ttsMetrics = new MeterCapture(TtsMeterName);
        using var capture = new PipelineEventCapture(pipeline);

        // 127.0.0.1, never "localhost": the name resolves ::1 first on this host. A small receive buffer,
        // and the peer never reads, so the synthesis soon waits on the transport.
        using var peer = new System.Net.Sockets.TcpClient { ReceiveBufferSize = 4096 };
        await peer.ConnectAsync(System.Net.IPAddress.Loopback, server.BoundPort);
        var stream = peer.GetStream();
        var uuid = new byte[19];
        uuid[0] = (byte)AudioSocketFrameType.Uuid;
        uuid[2] = 16;
        Guid.NewGuid().TryWriteBytes(uuid.AsSpan(3), bigEndian: true, out _);
        await stream.WriteAsync(uuid);
        var session = await accepted.Task.WaitAsync(SignalTimeout);

        var sessionTask = pipeline.HandleSessionAsync(session, CancellationToken.None).AsTask();
        await stream.WriteAsync(AudioFrameOnTheWire(VoiceFrame()));
        await detector.Analyzed(0).WaitAsync(SignalTimeout);
        await stream.WriteAsync(AudioFrameOnTheWire(VoiceFrame()));
        await detector.Analyzed(1).WaitAsync(SignalTimeout);
        await tts.Speaking.WaitAsync(SignalTimeout);

        // Act — the far end resets the connection mid-playback.
        peer.Client.LingerState = new System.Net.Sockets.LingerOption(true, 0);
        peer.Close();

        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout));
        var cancelled = string.Join(",", ttsMetrics.Tags("tts.syntheses.cancelled"));
        var errors = capture.Events.OfType<PipelineErrorEvent>().Count();
        return $"cancelled=[{cancelled}] failed={ttsMetrics.Get("tts.syntheses.failed")} errors={errors} "
            + $"fault={fault?.GetType().Name ?? "none"}";
    }

    /// <summary>An 8 kHz audio frame as the far end puts it on the wire: type, big-endian length, payload.</summary>
    private static byte[] AudioFrameOnTheWire(ReadOnlyMemory<byte> payload)
    {
        var frame = new byte[3 + payload.Length];
        frame[0] = (byte)AudioSocketFrameType.Audio;
        frame[1] = (byte)(payload.Length >> 8);
        frame[2] = (byte)payload.Length;
        payload.Span.CopyTo(frame.AsSpan(3));
        return frame;
    }

    /// <summary>
    /// The control that keeps the write's guard scoped to the write: an
    /// <see cref="ObjectDisposedException"/> raised by the <em>synthesizer</em> — a provider client
    /// used after its own disposal — on a session that is still connected is a synthesis failure like
    /// any other. Green before the fix and after it.
    /// </summary>
    /// <remarks>
    /// The exception's type is the discriminator only at the write, where both of its origins are the
    /// session's own teardown. Widening the guard from the write to the whole synthesis would absorb
    /// this one, which is exactly what this test refuses.
    /// </remarks>
    [Fact]
    public async Task HandleSessionAsync_ShouldPublishTtsPipelineError_WhenTheSynthesizerIsUsedAfterItsOwnDisposal()
    {
        // Arrange
        var detector = new ScriptedTurnDetector(TurnAction.SpeechStarted, TurnAction.EndOfUtterance);
        await using var tts = new SelfDisposedSpeechSynthesizer();
        var logger = new RecordingLogger();
        await using var pipeline = BuildPipeline(tts, detector, logger);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var sessionMetrics = new MeterCapture(MeterName);
        using var ttsMetrics = new MeterCapture(TtsMeterName);
        using var activities = new SynthesisActivityRecorder();
        using var capture = new PipelineEventCapture(pipeline);

        // Act — no caller token, no barge-in, no disposal and no hangup until the turn is over.
        var sessionTask = pipeline.HandleSessionAsync(session, CancellationToken.None).AsTask();
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(0).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(1).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Either ending of the response cycle completes this wait, so a pipeline that absorbed the
        // provider's exception fails on the assertions below rather than on the bound.
        await capture.WaitForResponseCycle().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Read before the hangup: the premise of this control is that the transport was fine.
        var connectedWhenTheProviderFailed = session.IsConnected;

        await client.SendHangupAsync(TestContext.Current.CancellationToken);
        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            connectedWhenTheProviderFailed.Should()
                .BeTrue("the provider failed while the far end was still there");
            fault.Should().BeNull("a failed synthesis is reported, not rethrown");
            ttsMetrics.Get("tts.syntheses.failed").Should().Be(1);
            capture.Events.OfType<PipelineErrorEvent>().Should().ContainSingle(
                e => e.Source == PipelineErrorSource.Tts && ReferenceEquals(e.Exception, tts.OwnDisposal));
            capture.Events.OfType<SynthesisEndedEvent>().Should()
                .BeEmpty("a synthesis that failed did not end");
            ttsMetrics.Get("tts.syntheses.completed").Should().Be(0);
            logger.Entries.Should().ContainSingle(
                e => e.Level == LogLevel.Warning && e.Message.Contains("[Tts]", StringComparison.Ordinal));
            activities.Statuses.Should().Equal(ActivityStatusCode.Error);
            sessionMetrics.Get("voiceai.sessions.failed").Should()
                .Be(0, "a failed synthesis fails its turn, not the session");
            sessionMetrics.Get("voiceai.sessions.completed").Should().Be(1);
        }

        await CleanupAsync(client, server);
    }

    /// <summary>
    /// The control that keeps the write's guard from widening to every exception raised there: a
    /// write the caller's own token cancels still belongs to the caller's clause, which rethrows and
    /// lets the session count itself completed (<c>ADR-0054</c> R1).
    /// </summary>
    /// <remarks>
    /// The synthesizer ignores the token it is handed and parks on a signal of its own, so the
    /// cancellation is still unobserved when the next chunk reaches the write — which is the point:
    /// <c>HandleSessionAsync_ShouldNotReportASynthesisFailure_WhenTheCallerCancelsIt</c> already
    /// covers the synthesizer observing it, and this one covers the write.
    /// </remarks>
    [Fact]
    public async Task HandleSessionAsync_ShouldNotReportASynthesisFailure_WhenTheCallerCancelsTheWrite()
    {
        // Arrange
        var detector = new ScriptedTurnDetector(TurnAction.SpeechStarted, TurnAction.EndOfUtterance);
        await using var tts = new TokenIgnoringParkingSpeechSynthesizer();
        var logger = new RecordingLogger();
        await using var pipeline = BuildPipeline(tts, detector, logger);
        var (session, server, client) = await CreateAudioSessionAsync();
        using var sessionMetrics = new MeterCapture(MeterName);
        using var ttsMetrics = new MeterCapture(TtsMeterName);
        using var activities = new SynthesisActivityRecorder();
        using var capture = new PipelineEventCapture(pipeline);
        using var cts = new CancellationTokenSource();

        var sessionTask = pipeline.HandleSessionAsync(session, cts.Token).AsTask();
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(0).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await client.SendAudioAsync(VoiceFrame(), TestContext.Current.CancellationToken);
        await detector.Analyzed(1).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await tts.Parked.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        // Act — the cancelled token goes to the subject and nowhere else (ADR-0052 F3). Nothing has
        // torn the session down, so the next write finds a live session and a cancelled token.
        await cts.CancelAsync();
        tts.Release();

        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            fault.Should().BeNull("a cancellation the caller asked for is not a fault");
            capture.Events.OfType<PipelineErrorEvent>().Should().BeEmpty();
            ttsMetrics.Get("tts.syntheses.failed").Should()
                .Be(0, "the caller asked the write to stop");
            sessionMetrics.Get("voiceai.sessions.failed").Should().Be(0);
            sessionMetrics.Get("voiceai.sessions.cancelled").Should().Be(1, "the caller's token ended the session");
            sessionMetrics.Get("voiceai.sessions.completed").Should().Be(0, "a cancelled session is not completed");
            logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
            activities.Statuses.Should().ContainSingle().Which.Should().NotBe(ActivityStatusCode.Error);

            // Today's accounting, not a requirement: the caller's clause counts the synthesis as
            // neither completed nor failed, and publishes nothing for it. These two are what a guard
            // widened to `catch (Exception)` at the write would move.
            ttsMetrics.Get("tts.syntheses.completed").Should().Be(0);
            capture.Events.OfType<SynthesisEndedEvent>().Should().BeEmpty();
        }

        await CleanupAsync(client, server);
    }

    // ---- Harness ----

    /// <summary>
    /// The exception a synthesizer raises for <paramref name="shape"/>, given the token of a source it
    /// owns. The measured shape carries that token; the plain shape carries none.
    /// </summary>
    private static OperationCanceledException OwnCancellationOf(OwnCancellation shape, CancellationToken ownToken) =>
        shape == OwnCancellation.HttpClientTimeout
            ? new TaskCanceledException(
                "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.",
                new TimeoutException("The operation was canceled."),
                ownToken)
            : new OperationCanceledException("The synthesizer's own deadline elapsed.");

    private static VoiceAiPipeline BuildPipeline(
        SpeechSynthesizer tts, ITurnDetector detector, ILogger<VoiceAiPipeline>? logger = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConversationHandler>(
            new FakeConversationHandler().WithResponse("respuesta"));
        services.AddSingleton(detector);
        var provider = services.BuildServiceProvider();

        return new VoiceAiPipeline(
            new FakeSpeechRecognizer().WithTranscript("hola"),
            tts,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new VoiceAiPipelineOptions()),
            logger ?? NullLogger<VoiceAiPipeline>.Instance);
    }

    private static async Task<(AudioSocketSession Session, AudioSocketServer Server, AudioSocketClient Client)>
        CreateAudioSessionAsync()
    {
        var server = new AudioSocketServer(
            new AudioSocketOptions { Port = 0 },
            NullLogger<AudioSocketServer>.Instance);

        TaskCompletionSource<AudioSocketSession> accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnSessionStarted += s => { accepted.TrySetResult(s); return ValueTask.CompletedTask; };
        await server.StartAsync(CancellationToken.None);

        // 127.0.0.1, never "localhost": the name resolves ::1 first on this host (ADR-0044).
        var client = new AudioSocketClient("127.0.0.1", server.BoundPort, Guid.NewGuid());
        await client.ConnectAsync(CancellationToken.None);

        return (await accepted.Task.WaitAsync(SignalTimeout), server, client);
    }

    /// <summary>
    /// Hangs up, accepting that the server may already have torn the session down. Pre-fix that is
    /// exactly what happens — the point of the hangup is to end the session in the runs where the
    /// monitor loop is still reading.
    /// </summary>
    private static async Task SendHangupToleratingATornDownSessionAsync(AudioSocketClient client)
    {
        try
        {
            await client.SendHangupAsync();
        }
        catch (IOException)
        {
            // The session was already torn down, so the hangup frame could not be written.
        }
        catch (ObjectDisposedException)
        {
            // The same torn-down session, surfacing as a disposed stream instead of a failed write.
        }
    }

    private static async Task CleanupAsync(AudioSocketClient client, AudioSocketServer server)
    {
        await client.DisposeAsync();
        await server.StopAsync(CancellationToken.None);
    }

    private static ReadOnlyMemory<byte> SilenceFrame() => new byte[320];

    private static ReadOnlyMemory<byte> VoiceFrame()
    {
        var buf = new byte[320];
        for (int i = 0; i < 160; i++)
        {
            const short sample = 5000;
            buf[i * 2] = unchecked((byte)(sample & 0xFF));
            buf[i * 2 + 1] = unchecked((byte)(sample >> 8));
        }
        return buf;
    }
}

/// <summary>
/// Returns one scripted decision per frame and announces which frame it just decided on.
/// </summary>
/// <remarks>
/// <c>VoiceAiPipeline</c> calls <c>Analyze</c> synchronously, once per frame read, on
/// <c>AudioMonitorLoop</c>'s own thread. That makes "send one frame, wait for its signal" an exact
/// ordering primitive: when <see cref="Analyzed"/> completes, the frame has been decided on and the
/// next has not been read. Frames past the end of the script are <see cref="TurnAction.Continue"/>.
/// </remarks>
file sealed class ScriptedTurnDetector : ITurnDetector
{
    private readonly TurnAction[] _script;
    private readonly TaskCompletionSource[] _analyzed;
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _index;

    public ScriptedTurnDetector(params TurnAction[] script)
    {
        _script = script;
        _analyzed = [.. script.Select(
            _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))];
    }

    /// <summary>Completes once any frame at all has reached the detector.</summary>
    public Task FirstAnalyzed => _first.Task;

    /// <summary>Completes once the frame carrying script step <paramref name="step"/> was decided on.</summary>
    public Task Analyzed(int step) => _analyzed[step].Task;

    public TurnSignal Analyze(ReadOnlySpan<short> samples, bool isAssistantSpeaking)
    {
        _first.TrySetResult();

        var step = _index;
        if (step >= _script.Length)
            return new TurnSignal(TurnAction.Continue);

        _index = step + 1;
        _analyzed[step].TrySetResult();
        return new TurnSignal(_script[step]);
    }

    public void Reset() => _index = 0;
}

/// <summary>
/// Throws from the first frame it is asked about: <c>VoiceAiPipeline</c> calls the detector on its
/// monitor loop, so the exception leaves the session handler as a failure it rethrows.
/// </summary>
file sealed class ThrowingTurnDetector : ITurnDetector
{
    public TurnSignal Analyze(ReadOnlySpan<short> samples, bool isAssistantSpeaking) =>
        throw new InvalidOperationException("The turn detector failed.");

    public void Reset()
    {
    }
}

/// <summary>
/// Cancels its first synthesis on its own: yields a fixed number of chunks, cancels a source it owns,
/// and raises its own cancellation from the next <c>MoveNextAsync</c> while the token it was handed is
/// still live. Every later synthesis yields one chunk and completes.
/// </summary>
/// <remarks>
/// The pipeline writes each yielded chunk to the session before it asks for the next one, so with one
/// chunk the cancellation arrives after audio has reached the session. The source stands for an elapsed
/// <c>HttpClient.Timeout</c> or a connect deadline: it is linked to nothing the pipeline holds.
/// </remarks>
file sealed class SelfCancellingSpeechSynthesizer : SpeechSynthesizer
{
    private readonly CancellationTokenSource _ownDeadline = new();
    private readonly int _chunksBeforeCancelling;
    private int _syntheses;

    public SelfCancellingSpeechSynthesizer(
        Func<CancellationToken, OperationCanceledException> ownCancellation, int chunksBeforeCancelling)
    {
        OwnCancellation = ownCancellation(_ownDeadline.Token);
        _chunksBeforeCancelling = chunksBeforeCancelling;
    }

    public override string ProviderName => "SelfCancelling";

    /// <summary>The exception the first synthesis ends with.</summary>
    public OperationCanceledException OwnCancellation { get; }

    public override async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
        string text,
        AudioFormat outputFormat,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // The pipeline runs one synthesis at a time, so a plain count is enough.
        if (++_syntheses > 1)
        {
            yield return new byte[320];
            yield break;
        }

        for (var chunk = 0; chunk < _chunksBeforeCancelling; chunk++)
            yield return new byte[320];

        // Nothing is registered on the source, so this completes synchronously and the throw lands on
        // the MoveNextAsync that follows the last chunk.
        await _ownDeadline.CancelAsync().ConfigureAwait(false);
        throw OwnCancellation;
    }

    public override ValueTask DisposeAsync()
    {
        _ownDeadline.Dispose();
        return base.DisposeAsync();
    }
}

/// <summary>
/// Raises its own cancellation from the first <c>MoveNextAsync</c>, then parks in its enumerator's
/// <c>DisposeAsync</c> until released.
/// </summary>
/// <remarks>
/// <c>await foreach</c> awaits <c>DisposeAsync</c> before the exception it caught reaches the caller's
/// catch filters. Between <see cref="Unwinding"/> and <see cref="Release"/> the synthesis has ended on
/// the synthesizer's own cancellation and has not been classified yet, so whatever the test cancels
/// there is visible when it is.
/// </remarks>
file sealed class UnwindingSelfCancellingSpeechSynthesizer : SpeechSynthesizer
{
    private readonly TaskCompletionSource _unwinding = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _ownDeadline = new();

    public UnwindingSelfCancellingSpeechSynthesizer() =>
        OwnCancellation = new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.",
            new TimeoutException("The operation was canceled."),
            _ownDeadline.Token);

    public override string ProviderName => "UnwindingSelfCancelling";

    /// <summary>
    /// What an elapsed <c>HttpClient.Timeout</c> raises: inner <see cref="TimeoutException"/> included,
    /// carrying the token of a source this synthesizer owns and cancels when it throws.
    /// </summary>
    public Exception OwnCancellation { get; }

    /// <summary>Completes once the enumerator's <c>DisposeAsync</c> is entered, after the throw.</summary>
    public Task Unwinding => _unwinding.Task;

    /// <summary>Lets the parked <c>DisposeAsync</c> complete. Safe to call more than once.</summary>
    public void Release() => _release.TrySetResult();

    public override IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
        string text,
        AudioFormat outputFormat,
        CancellationToken ct = default) => new Sequence(this);

    public override ValueTask DisposeAsync()
    {
        Release();
        _ownDeadline.Dispose();
        return base.DisposeAsync();
    }

    private sealed class Sequence(UnwindingSelfCancellingSpeechSynthesizer owner)
        : IAsyncEnumerable<ReadOnlyMemory<byte>>
    {
        public IAsyncEnumerator<ReadOnlyMemory<byte>> GetAsyncEnumerator(
            CancellationToken cancellationToken = default) => new Enumerator(owner);
    }

    private sealed class Enumerator(UnwindingSelfCancellingSpeechSynthesizer owner)
        : IAsyncEnumerator<ReadOnlyMemory<byte>>
    {
        public ReadOnlyMemory<byte> Current => default;

        public ValueTask<bool> MoveNextAsync()
        {
            owner._ownDeadline.Cancel();
            return ValueTask.FromException<bool>(owner.OwnCancellation);
        }

        public async ValueTask DisposeAsync()
        {
            owner._unwinding.TrySetResult();
            await owner._release.Task.ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Yields one chunk, parks until released, then yields a second — the shape of
/// <c>ParkingSpeechSynthesizer</c> with audio still to play after the park.
/// </summary>
/// <remarks>
/// <para>
/// The two chunks straddle the ending a test stages while it is parked: the first is written to a
/// session that is still live, the second to one that has already been torn down.
/// </para>
/// <para>
/// <see cref="ChunksPulled"/> is what makes "the pipeline stopped pulling" observable. An async
/// iterator's <c>DisposeAsync</c> unwinds through <c>finally</c> blocks only and never resumes the
/// body after a <c>yield return</c>, so the third increment runs if and only if the pipeline asked
/// for another chunk after the write that found the session gone.
/// </para>
/// </remarks>
file sealed class KeepsSpeakingAfterTheParkSpeechSynthesizer : SpeechSynthesizer
{
    private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _chunksPulled;

    public override string ProviderName => "KeepsSpeakingAfterThePark";

    /// <summary>Completes once the first chunk has been consumed and the synthesis is parked.</summary>
    public Task Parked => _parked.Task;

    /// <summary>How many chunks the pipeline has pulled from this synthesis.</summary>
    public int ChunksPulled => Volatile.Read(ref _chunksPulled);

    /// <summary>Ends the park. Safe to call when the synthesis was already cancelled.</summary>
    public void Release() => _release.TrySetResult();

    public override async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
        string text,
        AudioFormat outputFormat,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        Interlocked.Increment(ref _chunksPulled);
        yield return new byte[320];

        _parked.TrySetResult();
        await _release.Task.WaitAsync(ct).ConfigureAwait(false);

        Interlocked.Increment(ref _chunksPulled);
        yield return new byte[320];

        // Reached only on a third MoveNextAsync: a pipeline that went on draining the answer after
        // the write that found the session gone.
        Interlocked.Increment(ref _chunksPulled);
    }

    public override ValueTask DisposeAsync()
    {
        Release();
        return base.DisposeAsync();
    }
}

/// <summary>
/// Streams 320-byte chunks until the token it was handed is cancelled or the pipeline stops pulling, and
/// says it is speaking once the pipeline has asked for a second chunk, which it does only after writing
/// the first to the session.
/// </summary>
file sealed class EndlessSpeechSynthesizer : SpeechSynthesizer
{
    private readonly TaskCompletionSource _speaking = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override string ProviderName => "Endless";

    /// <summary>Completes once a chunk has been written to the session.</summary>
    public Task Speaking => _speaking.Task;

    public override async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
        string text,
        AudioFormat outputFormat,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return new byte[320];
        while (true)
        {
            _speaking.TrySetResult();
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return new byte[320];
        }
    }
}

/// <summary>
/// A synthesizer whose own provider client was disposed under it: it yields one chunk to a live
/// session, then raises an <see cref="ObjectDisposedException"/> of its own from the next
/// <c>MoveNextAsync</c>.
/// </summary>
/// <remarks>
/// The exception is the same type a departed session raises at the write, and this is the control
/// that says so is not enough on its own: it comes out of the synthesis, not out of the write, and
/// the session it ran against was connected throughout.
/// </remarks>
file sealed class SelfDisposedSpeechSynthesizer : SpeechSynthesizer
{
    public override string ProviderName => "SelfDisposed";

    /// <summary>The exception the synthesis ends with — the provider's, never the session's.</summary>
    public ObjectDisposedException OwnDisposal { get; } = new(
        "ProviderStreamingClient",
        "The provider client was disposed before this synthesis ended.");

    public override async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
        string text,
        AudioFormat outputFormat,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // One chunk first, so the failure lands after audio has reached a live session.
        yield return new byte[320];
        await Task.CompletedTask.ConfigureAwait(false);
        throw OwnDisposal;
    }
}

/// <summary>
/// Parks between its two chunks on a signal of its own, ignoring the token it was handed.
/// </summary>
/// <remarks>
/// A cancellation that lands while it is parked is therefore still unobserved when the second chunk
/// reaches <c>session.WriteAudioAsync</c>, which is what moves the observation from the synthesizer
/// to the write.
/// </remarks>
file sealed class TokenIgnoringParkingSpeechSynthesizer : SpeechSynthesizer
{
    private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override string ProviderName => "TokenIgnoringParking";

    /// <summary>Completes once the first chunk has been consumed and the synthesis is parked.</summary>
    public Task Parked => _parked.Task;

    /// <summary>Ends the park. Safe to call more than once.</summary>
    public void Release() => _release.TrySetResult();

    public override async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
        string text,
        AudioFormat outputFormat,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return new byte[320];

        _parked.TrySetResult();

        // No WaitAsync(ct), deliberately: this synthesizer is the one that does not look.
        await _release.Task.ConfigureAwait(false);

        yield return new byte[320];
    }

    public override ValueTask DisposeAsync()
    {
        Release();
        return base.DisposeAsync();
    }
}

/// <summary>One entry the pipeline logged.</summary>
file sealed record LogEntry(LogLevel Level, string Message);

/// <summary>
/// Records what the pipeline logs, so a test can say at which level a synthesis ending was reported.
/// </summary>
file sealed class RecordingLogger : ILogger<VoiceAiPipeline>
{
    private readonly Lock _gate = new();
    private readonly List<LogEntry> _entries = [];

    /// <summary>A snapshot of everything logged so far, oldest first.</summary>
    public IReadOnlyList<LogEntry> Entries
    {
        get { lock (_gate) return [.. _entries]; }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_gate)
            _entries.Add(new LogEntry(logLevel, formatter(state, exception)));
    }
}

/// <summary>Records the status each <c>voiceai.tts.synthesis</c> activity stopped with.</summary>
/// <remarks>
/// An <see cref="ActivityListener"/> is process-wide, like the meters. Only <c>VoiceAiPipeline</c>
/// starts this operation, and every class in this assembly that runs a pipeline shares
/// <see cref="SessionCounterGroup"/>, so what this records belongs to the test that created it.
/// </remarks>
file sealed class SynthesisActivityRecorder : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<ActivityStatusCode> _statuses = [];
    private readonly ActivityListener _listener;

    public SynthesisActivityRecorder()
    {
        // Read before registering, never inside ShouldListenTo. Registration calls that delegate, so a
        // first read of the static there initialises the source while the registration is still
        // running. Measured: read that way, the first test in this class to run recorded no synthesis
        // activity at all.
        var voiceAiSource = VoiceAiActivitySource.Source;
        _listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, voiceAiSource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = OnStopped,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>The status of every synthesis activity stopped so far, oldest first.</summary>
    public IReadOnlyList<ActivityStatusCode> Statuses
    {
        get { lock (_gate) return [.. _statuses]; }
    }

    private void OnStopped(Activity activity)
    {
        if (activity.OperationName != "voiceai.tts.synthesis")
            return;

        lock (_gate)
            _statuses.Add(activity.Status);
    }

    public void Dispose() => _listener.Dispose();
}
