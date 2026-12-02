using System.Collections.Concurrent;
using FluentAssertions;
using FluentAssertions.Execution;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// A touch or another ending that races the unserved-session deadline's expiry leaves exactly one outcome: the session
/// is served (or ended by the other party) and nothing is counted, or the deadline hangs it up once and counts it once.
/// Never both, never two hangup frames, and the session's hangup is raised once.
/// </summary>
/// <remarks>
/// Each run starts the two parties together on two threads, many times. The claim that decides between them is one
/// compare-and-swap; <see cref="AudioSocketSession.AtUnservedClaim"/> runs at the claim point, where a widened-window
/// control inserts a delay, and <see cref="AudioSocketSession.UnservedClaimed"/> reports each claim that moved the state,
/// so a run can tell which party won. Exactly one of the racing parties may win.
/// </remarks>
[Collection(AudioSocketConnectionMetricsGroup.Name)]
public sealed class AudioSocketServerUnservedSessionRaceTests
{
    private const int Runs = 20;

    private const int Touched = 2;
    private const int Expired = 3;
    private const int Ended = 4;

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The deadline of the race against the stop: shorter than <see cref="AudioSocketServer.StopEndingBound"/>, which the
    /// stop arms on the same fake clock. With the 10 s deadline the advance that runs the deadline out would also run
    /// the stop's bound out and close the session without its frame, which is the bound's documented outcome and not
    /// the race under test.
    /// </summary>
    private static readonly TimeSpan ShortDeadline = TimeSpan.FromMilliseconds(500);

    private static TimeSpan SignalTimeout => UnservedSessionRig.SignalTimeout;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public Task FirstWriteAndExpiry_ShouldEndInExactlyOneOutcome_WhenTheyRunAtOnce() => RepeatAsync(async (rig, peer, session, claims, hangups) =>
    {
        var payload = UnservedPeer.Payload(5);
        Exception? writeFault = null;

        await RaceAsync(
            () => rig.Clock.Advance(Deadline),
            async () =>
            {
                try
                {
                    await session.WriteAudioAsync(payload, CancellationToken.None);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or IOException or OperationCanceledException)
                {
                    writeFault = ex;
                }
            });

        var winners = claims.Where(c => c is Touched or Expired).ToList();
        var counted = rig.Unserved.Total;
        UnservedPeerRead read;
        if (counted == 0)
        {
            await peer.SendHangupAsync();
            read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        }
        else
        {
            read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        }

        using (new AssertionScope())
        {
            winners.Should().ContainSingle("the first write and the expiry decide between them once");
            (writeFault is null && counted == 1).Should().BeFalse("the write is never accepted on a session the deadline hung up");
            (writeFault is not null && counted == 0).Should().BeFalse("a write that won the claim is accepted");
            counted.Should().BeLessThanOrEqualTo(1);
            read.Bytes.Should().Equal(
                counted == 1 ? UnservedSessionRig.HangupFrame : UnservedPeer.AudioFrame(payload),
                "the far end reads either the deadline's one hangup frame or the audio frame, never both");
        }

        await hangups.WaitAsync(SignalTimeout, Ct);
    });

    [Fact]
    public Task ExpiryAndStop_ShouldEndInExactlyOneOutcome_WhenTheyRunAtOnce() => RepeatAsync(ShortDeadline, async (rig, peer, session, claims, hangups) =>
    {
        await RaceAsync(
            () => rig.Clock.Advance(rig.Timeout),
            async () => await rig.Server.StopAsync(CancellationToken.None));

        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        await hangups.WaitAsync(SignalTimeout, Ct);
        var winners = claims.Where(c => c is Expired or Ended).ToList();

        using (new AssertionScope())
        {
            winners.Should().ContainSingle("the expiry and the stop's ending decide between them once");
            rig.Unserved.Total.Should().Be(winners.SingleOrDefault() == Expired ? 1 : 0, "counted only when the expiry won");
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "one hangup frame between the two endings");
        }
    });

    [Fact]
    public Task ExpiryAndHangup_ShouldEndInExactlyOneOutcome_WhenTheyRunAtOnce() => RepeatAsync(async (rig, peer, session, claims, hangups) =>
    {
        await RaceAsync(
            () => rig.Clock.Advance(Deadline),
            async () => await session.HangupAsync(CancellationToken.None));

        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        await hangups.WaitAsync(SignalTimeout, Ct);
        var winners = claims.Where(c => c is Touched or Expired).ToList();

        using (new AssertionScope())
        {
            winners.Should().ContainSingle("the hangup's touch and the expiry decide between them once");
            rig.Unserved.Total.Should().Be(winners.SingleOrDefault() == Expired ? 1 : 0, "counted only when the expiry won");
            read.Bytes.Should().Equal(UnservedSessionRig.HangupFrame, "one hangup frame between the two endings");
        }
    });

    /// <summary>
    /// Runs <paramref name="race"/> <see cref="Runs"/> times, each on a fresh server whose only subscriber returned
    /// at once, so the session's clock is armed when the race starts. The claims list holds the states the session's
    /// claims moved to after the arm; the task completes when the session's hangup has been raised, and the run then
    /// checks it was raised once.
    /// </summary>
    private static Task RepeatAsync(
        Func<UnservedSessionRig, UnservedPeer, AudioSocketSession, ConcurrentQueue<int>, Task, Task> race) =>
        RepeatAsync(Deadline, race);

    private static async Task RepeatAsync(
        TimeSpan deadline, Func<UnservedSessionRig, UnservedPeer, AudioSocketSession, ConcurrentQueue<int>, Task, Task> race)
    {
        for (var run = 0; run < Runs; run++)
        {
            await using var rig = await UnservedSessionRig.StartAsync(deadline);
            var subscriber = new RecordingSubscriber();
            rig.Server.OnSessionStarted += subscriber.Handle;
            await using var peer = await rig.ConnectAsync();
            await rig.DecidedAsync(peer);
            var session = await subscriber.Session.WaitAsync(SignalTimeout, Ct);

            var claims = new ConcurrentQueue<int>();
            void Record(AudioSocketSession claimed, int state)
            {
                if (ReferenceEquals(claimed, session))
                    claims.Enqueue(state);
            }

            AudioSocketSession.UnservedClaimed += Record;
            try
            {
                await race(rig, peer, session, claims, subscriber.HungUp);
            }
            finally
            {
                AudioSocketSession.UnservedClaimed -= Record;
            }

            subscriber.Hangups.Should().Be(1, $"run {run}: the session's hangup is raised once");
        }
    }

    /// <summary>Starts both parties on their own threads at the same moment and waits for both.</summary>
    private static async Task RaceAsync(Action first, Func<Task> second)
    {
        using var go = new ManualResetEventSlim();
        var a = Task.Run(() =>
        {
            go.Wait(Ct);
            first();
        }, Ct);
        var b = Task.Run(async () =>
        {
            go.Wait(Ct);
            await second();
        }, Ct);
        go.Set();
        await Task.WhenAll(a, b).WaitAsync(SignalTimeout, Ct);
    }
}
