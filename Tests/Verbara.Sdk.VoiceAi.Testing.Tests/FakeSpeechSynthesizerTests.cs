using Verbara.Sdk.Audio;
using FluentAssertions;

namespace Verbara.Sdk.VoiceAi.Testing.Tests;

public class FakeSpeechSynthesizerTests
{
    [Fact]
    public async Task SynthesizeAsync_ShouldGenerateSilenceFrames_WithConfiguredDuration()
    {
        var fake = new FakeSpeechSynthesizer().WithSilence(TimeSpan.FromMilliseconds(60));
        var frames = await fake.SynthesizeAsync("test", AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        // 60ms / 20ms per frame = 3 frames of 320 bytes each (160 samples * 2 bytes)
        frames.Should().HaveCount(3);
        frames.All(f => f.Length == 320).Should().BeTrue();
    }

    [Fact]
    public async Task SynthesizeAsync_ShouldTrackSynthesizedTexts()
    {
        var fake = new FakeSpeechSynthesizer().WithSilence(TimeSpan.FromMilliseconds(20));
        await fake.SynthesizeAsync("hola", AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        await fake.SynthesizeAsync("mundo", AudioFormat.Slin16Mono8kHz, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        fake.SynthesizedTexts.Should().Equal("hola", "mundo");
    }

    [Fact]
    public async Task SynthesizeAsync_ShouldThrow_WhenConfiguredToError()
    {
        var fake = new FakeSpeechSynthesizer().WithError(new InvalidOperationException("tts fail"));
        var act = async () => await fake.SynthesizeAsync("test", AudioFormat.Slin16Mono8kHz).ToListAsync();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("tts fail");
    }

    /// <summary>
    /// A thread that runs a single-threaded <see cref="SynchronizationContext"/>, as a UI thread does, and blocks on the
    /// synthesis until its last frame does not hang: the pause before each frame does not resume on the caller's context.
    /// </summary>
    [Fact]
    public async Task SynthesizeAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        var fake = new FakeSpeechSynthesizer().WithSilence(TimeSpan.FromMilliseconds(60));
        var frames = 0;
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, ReadToTheEndAsync, HangBound);

        blocking.Should().Be(new BlockingCall(Done: true, PostedWhileBlocked: false, BlockingCall.Returned));
        frames.Should().Be(3, "60 ms are three frames of 20 ms");

        // Its awaits leave the context too: they are the test's code, and a resume posted by them would read as the fake's.
        async Task ReadToTheEndAsync()
        {
            await foreach (var _ in fake.SynthesizeAsync("test", AudioFormat.Slin16Mono8kHz).ConfigureAwait(false))
                frames++;
        }
    }

    /// <summary>The control of the blocking test: the same blocking read from a thread that has no context completes.</summary>
    [Fact]
    public async Task SynthesizeAsync_ShouldComplete_WhenAThreadWithoutAContextBlocksOnIt()
    {
        var fake = new FakeSpeechSynthesizer().WithSilence(TimeSpan.FromMilliseconds(60));

        var blocking = await BlockingCall.WithoutAContextAsync(
            async () => await fake.SynthesizeAsync("test", AudioFormat.Slin16Mono8kHz).ToListAsync().ConfigureAwait(false), HangBound);

        blocking.Should().Be(new BlockingCall(Done: true, PostedWhileBlocked: false, BlockingCall.Returned));
    }

    /// <summary>The guard of the other side: a caller that awaits the synthesis on its context resumes there.</summary>
    [Fact]
    public async Task SynthesizeAsync_ShouldResumeTheCallersAwaitOnItsContext_WhenAnAsyncCallerAwaitsIt()
    {
        var fake = new FakeSpeechSynthesizer().WithSilence(TimeSpan.FromMilliseconds(60));
        using var context = new ValvedSingleThreadContext();

        var onContext = await BlockingCall.AwaiterResumesOnAsync(
            context, () => fake.SynthesizeAsync("test", AudioFormat.Slin16Mono8kHz).ToListAsync().AsTask(), HangBound);
        context.Close();

        onContext.Should().BeTrue("the caller's own await resumes on the context it awaited from");
    }

    /// <summary>
    /// The fake gives up the thread before every silence frame, so a reader never gets two frames in one turn and can
    /// cancel between them. Each time the synthesis resumes, the runtime switches the resuming thread to the flow the reader
    /// started it in, and the reader's thread never leaves that flow: one switch per frame is one pause per frame.
    /// </summary>
    [Fact]
    public async Task SynthesizeAsync_ShouldYieldBeforeEachSilenceFrame()
    {
        var resumes = 0;
        var flow = new AsyncLocal<bool>(change =>
        {
            if (change is { ThreadContextChanged: true, CurrentValue: true })
                Interlocked.Increment(ref resumes);
        });
        var fake = new FakeSpeechSynthesizer().WithSilence(TimeSpan.FromMilliseconds(60));
        var resumesAtEachFrame = new List<int>();

        // A thread of its own that blocks for each frame, so no await of the reader's is counted.
        var reader = TestThread.Create(() =>
        {
            flow.Value = true;
            var frames = fake.SynthesizeAsync("test", AudioFormat.Slin16Mono8kHz).GetAsyncEnumerator();
            while (frames.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                resumesAtEachFrame.Add(Volatile.Read(ref resumes));
        }, "Frame reader");
        using (ExecutionContext.SuppressFlow())
            reader.Start();
        await reader.Completion.WaitAsync(HangBound, TestContext.Current.CancellationToken);

        resumesAtEachFrame.Should().Equal([1, 2, 3], "the synthesis paused once before each frame");
    }

    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan HangBound = TimeSpan.FromSeconds(10);
}
