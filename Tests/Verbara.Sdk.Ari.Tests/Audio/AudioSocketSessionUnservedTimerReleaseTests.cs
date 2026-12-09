using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Tests.TestSupport;

namespace Verbara.Sdk.Ari.Tests.Audio;

/// <summary>
/// The unserved-stream clock gives its timer back as soon as it can no longer run out: on the first read or write, on
/// an ending that is not the deadline's, and when either of those lands between the arm's claim and the arm's store of
/// the timer. A timer left in the queue would hold the session (its state) until the deadline, even though its expiry
/// then does nothing.
/// </summary>
/// <remarks>
/// The race cases run the touch or the ending from inside <c>AudioSocketSession.UnservedClaimed</c>, at the arm's own
/// claim, so the window between the claim and the store is entered on every run rather than hoped for. The hook is
/// process-wide, so this class runs in a non-parallel collection and the hook acts only on the session under test.
/// </remarks>
[Collection(AudioStreamMetricsGroup.Name)]
public sealed class AudioSocketSessionUnservedTimerReleaseTests
{
    private const int Armed = 1;

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static readonly byte[] Audio = [5, 6, 7, 8];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AudioSocketSession NewSession(Stream stream) => new(stream, "slin16", NullLogger.Instance);

    [Fact]
    public async Task ArmUnservedClock_ShouldKeepTheTimer_WhenNothingTouchedOrEndedTheStream()
    {
        await using var stream = new MemoryStream();
        await using var session = NewSession(stream);
        var clock = new DisposalRecordingTimeProvider();

        session.ArmUnservedClock(Deadline, clock, _ => { });

        clock.Timers.Should().ContainSingle().Which.Disposed.Should().BeFalse("the clock runs until a touch or an ending");
    }

    [Fact]
    public async Task WriteFrameAsync_ShouldReleaseTheUnservedTimer_WhenItIsTheFirstTouch()
    {
        await using var stream = new MemoryStream();
        await using var session = NewSession(stream);
        var clock = new DisposalRecordingTimeProvider();
        var expiries = 0;
        session.ArmUnservedClock(Deadline, clock, _ => Interlocked.Increment(ref expiries));

        await session.WriteFrameAsync(Audio, Ct);

        using var scope = new AssertionScope();
        clock.Timers.Should().ContainSingle().Which.Disposed.Should().BeTrue(
            "a served stream's clock can never run out, so its timer is given back at once, not at the deadline");
        clock.Advance(Deadline);
        Volatile.Read(ref expiries).Should().Be(0);
    }

    [Fact]
    public async Task DisposeAsync_ShouldReleaseTheUnservedTimer_WhenTheStreamEndsUntouched()
    {
        await using var stream = new MemoryStream();
        var session = NewSession(stream);
        var clock = new DisposalRecordingTimeProvider();
        var expiries = 0;
        session.ArmUnservedClock(Deadline, clock, _ => Interlocked.Increment(ref expiries));

        await session.DisposeAsync();

        using var scope = new AssertionScope();
        clock.Timers.Should().ContainSingle().Which.Disposed.Should().BeTrue(
            "an ended stream's clock can never run out, so its timer is given back at once, not at the deadline");
        clock.Advance(Deadline);
        Volatile.Read(ref expiries).Should().Be(0);
    }

    [Fact]
    public async Task ArmUnservedClock_ShouldReleaseTheTimer_WhenTheFirstTouchLandsBetweenTheClaimAndTheStore()
    {
        await using var stream = new MemoryStream();
        await using var session = NewSession(stream);
        var clock = new DisposalRecordingTimeProvider();
        ValueTask write = default;

        RunAtArmClaim(session, () => write = session.WriteFrameAsync(Audio, Ct), () =>
            session.ArmUnservedClock(Deadline, clock, _ => { }));
        await write;

        clock.Timers.Should().ContainSingle().Which.Disposed.Should().BeTrue(
            "the touch found no timer to give back, so the arm gives back the one it stores after the touch");
    }

    [Fact]
    public async Task ArmUnservedClock_ShouldReleaseTheTimer_WhenAnEndingLandsBetweenTheClaimAndTheStore()
    {
        await using var stream = new MemoryStream();
        var session = NewSession(stream);
        var clock = new DisposalRecordingTimeProvider();
        ValueTask ending = default;

        RunAtArmClaim(session, () => ending = session.DisposeAsync(), () =>
            session.ArmUnservedClock(Deadline, clock, _ => { }));
        await ending;

        clock.Timers.Should().ContainSingle().Which.Disposed.Should().BeTrue(
            "the ending found no timer to give back, so the arm gives back the one it stores after the ending");
    }

    /// <summary>Runs <paramref name="arm"/> with <paramref name="intrude"/> run once, right after the arm's claim.</summary>
    private static void RunAtArmClaim(AudioSocketSession session, Action intrude, Action arm)
    {
        var intruded = 0;
        AudioSocketSession.UnservedClaimed = (claimed, state) =>
        {
            if (ReferenceEquals(claimed, session) && state == Armed && Interlocked.Exchange(ref intruded, 1) == 0)
                intrude();
        };
        try
        {
            arm();
        }
        finally
        {
            AudioSocketSession.UnservedClaimed = null;
        }

        Volatile.Read(ref intruded).Should().Be(1, "the intrusion ran inside the arm's window");
    }
}

/// <summary>A fake clock that records every timer it creates and whether the timer was disposed.</summary>
internal sealed class DisposalRecordingTimeProvider : TimeProvider
{
    private readonly FakeTimeProvider _inner = new();
    private readonly List<RecordedTimer> _timers = [];

    public IReadOnlyList<RecordedTimer> Timers
    {
        get
        {
            lock (_timers)
                return [.. _timers];
        }
    }

    public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

    public override long GetTimestamp() => _inner.GetTimestamp();

    public override long TimestampFrequency => _inner.TimestampFrequency;

    public void Advance(TimeSpan delta) => _inner.Advance(delta);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new RecordedTimer(_inner.CreateTimer(callback, state, dueTime, period));
        lock (_timers)
            _timers.Add(timer);
        return timer;
    }

    internal sealed class RecordedTimer(ITimer inner) : ITimer
    {
        private int _disposed;

        public bool Disposed => Volatile.Read(ref _disposed) == 1;

        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

        public void Dispose()
        {
            Volatile.Write(ref _disposed, 1);
            inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Volatile.Write(ref _disposed, 1);
            return inner.DisposeAsync();
        }
    }
}
