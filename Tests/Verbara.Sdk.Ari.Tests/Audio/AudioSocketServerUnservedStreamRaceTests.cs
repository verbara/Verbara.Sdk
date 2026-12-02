using System.Collections.Concurrent;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Tests.TestSupport;

namespace Verbara.Sdk.Ari.Tests.Audio;

/// <summary>
/// A first read or write, or the server's stop, that races the unserved-stream deadline's expiry leaves exactly one
/// outcome: the stream is served (or ended by the stop) and nothing is counted, or the deadline hangs it up once and
/// counts it once. Never a hangup frame interleaved with an audio frame, never two outcomes.
/// </summary>
/// <remarks>
/// Each run starts the two parties together on two threads, many times. The claim that decides between them is one
/// compare-and-swap; <c>AudioSocketSession.AtUnservedClaim</c> runs at the claim point, where a widened-window control
/// inserts a delay, and <c>AudioSocketSession.UnservedClaimed</c> reports each claim that moved the state, so a run
/// can tell which party won. Exactly one of the racing parties may win.
/// </remarks>
[Collection(AudioStreamMetricsGroup.Name)]
public sealed class AudioSocketServerUnservedStreamRaceTests
{
    private const int Runs = 20;

    private const int Touched = 2;
    private const int Expired = 3;
    private const int Ended = 4;

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    private static readonly byte[] Audio = [5, 6, 7, 8];

    private static TimeSpan SignalTimeout => UnservedStreamRig.SignalTimeout;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public Task FirstWriteAndExpiry_ShouldEndInExactlyOneOutcome_WhenTheyRunAtOnce() => RepeatAsync(async (rig, peer, stream, claims) =>
    {
        Exception? writeFault = null;
        await RaceAsync(
            () => rig.Clock.Advance(Deadline),
            async () =>
            {
                try
                {
                    await stream.WriteFrameAsync(Audio, CancellationToken.None);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or IOException)
                {
                    writeFault = ex;
                }
            });

        var winners = claims.Where(c => c is Touched or Expired).ToList();
        var counted = rig.Unserved.Total;
        if (counted == 0)
            await peer.SendAsync(AudioSocketFrames.Hangup());
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);

        using (new AssertionScope())
        {
            winners.Should().ContainSingle("the first write and the expiry decide between them once");
            (writeFault is null && counted == 1).Should().BeFalse("the write is never accepted on a stream the deadline hung up");
            (writeFault is not null && counted == 0).Should().BeFalse("a write that won the claim is accepted");
            read.Bytes.Should().Equal(
                counted == 1 ? UnservedStreamRig.HangupFrame : AudioSocketFrames.Build(AudioFrameType.Audio, Audio),
                "the far end reads either the deadline's one hangup frame or the audio frame, never both");
        }
    });

    [Fact]
    public Task FirstReadAndExpiry_ShouldEndInExactlyOneOutcome_WhenTheyRunAtOnce() => RepeatAsync(async (rig, peer, stream, claims) =>
    {
        await peer.SendAsync(AudioSocketFrames.Audio(1));
        var frame = ReadOnlyMemory<byte>.Empty;
        await RaceAsync(
            () => rig.Clock.Advance(Deadline),
            async () => frame = await stream.ReadFrameAsync(CancellationToken.None));

        var winners = claims.Where(c => c is Touched or Expired).ToList();
        var counted = rig.Unserved.Total;
        if (counted == 0)
            await peer.SendAsync(AudioSocketFrames.Hangup());
        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);

        using (new AssertionScope())
        {
            winners.Should().ContainSingle("the first read and the expiry decide between them once");
            (counted == 1 && !frame.IsEmpty).Should().BeFalse("a read on a stream the deadline hung up reads its end");
            (counted == 0 && frame.IsEmpty).Should().BeFalse("a read that won the claim reads the frame");
            read.Bytes.Should().Equal(counted == 1 ? UnservedStreamRig.HangupFrame : Array.Empty<byte>(), "one hangup frame only when the deadline won");
        }
    });

    [Fact]
    public Task ExpiryAndStop_ShouldEndInExactlyOneOutcome_WhenTheyRunAtOnce() => RepeatAsync(async (rig, peer, stream, claims) =>
    {
        await RaceAsync(
            () => rig.Clock.Advance(Deadline),
            async () => await rig.Server.StopAsync(CancellationToken.None));

        var read = await peer.Read.WaitAsync(SignalTimeout, Ct);
        var winners = claims.Where(c => c is Expired or Ended).ToList();

        using (new AssertionScope())
        {
            winners.Should().ContainSingle("the expiry and the stop decide between them once");
            rig.Unserved.Total.Should().Be(winners.SingleOrDefault() == Expired ? 1 : 0, "counted only when the expiry won");
            read.Bytes.Length.Should().BeLessThanOrEqualTo(UnservedStreamRig.HangupFrame.Length, "at most one hangup frame");
            if (read.Bytes.Length > 0)
                read.Bytes.Should().Equal(UnservedStreamRig.HangupFrame);
        }
    });

    private static async Task RepeatAsync(
        Func<UnservedStreamRig, UnservedStreamPeer, IAudioStream, ConcurrentQueue<int>, Task> race)
    {
        for (var run = 0; run < Runs; run++)
        {
            await using var rig = await UnservedStreamRig.StartAsync(Deadline, _ => { });
            var id = Guid.NewGuid();
            using var peer = await rig.ConnectAsync(id);
            var stream = await rig.AnnouncedAsync(id);

            var claims = new ConcurrentQueue<int>();
            void Record(AudioSocketSession claimed, int state)
            {
                if (ReferenceEquals(claimed, stream))
                    claims.Enqueue(state);
            }

            AudioSocketSession.UnservedClaimed += Record;
            try
            {
                await race(rig, peer, stream, claims);
            }
            finally
            {
                AudioSocketSession.UnservedClaimed -= Record;
            }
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
