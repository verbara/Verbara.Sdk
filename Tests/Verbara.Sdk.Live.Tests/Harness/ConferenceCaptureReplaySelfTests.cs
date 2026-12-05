using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;

namespace Verbara.Sdk.Live.Tests.Harness;

/// <summary>
/// <see cref="ConferenceCaptureReplay"/> is a witness only while it writes Asterisk's bytes and nothing of its own, and
/// while a request the capture holds no answer for is reported rather than answered by something else.
/// </summary>
public sealed class ConferenceCaptureReplaySelfTests
{
    public static TheoryData<string> Fixtures => new(ConferenceReliefCapture.Fixtures);

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Parse_ShouldGiveBackTheCaptureByteForByte_WhenItsFramesAreJoined(string fixture)
    {
        var bytes = ConferenceReliefCapture.Bytes(fixture);
        var frames = ConferenceReliefCapture.Parse(bytes);
        var banner = Encoding.Latin1.GetString(bytes)[..(Encoding.Latin1.GetString(bytes).IndexOf("\r\n", StringComparison.Ordinal) + 2)];

        using var scope = new AssertionScope();
        bytes.Should().OnlyContain(b => b < 0x80, "the capture is ASCII, so the UTF-8 the session writes is the same bytes");
        Encoding.Latin1.GetBytes(banner + string.Concat(frames.Select(f => f.Text))).Should().Equal(bytes,
            "the frames are cut from the capture without a byte added, dropped or rewritten");
    }

    [Fact]
    public async Task Replay_ShouldWriteOnlyCapturedFrames_WhenItAnswersTheSdksListing()
    {
        var fixture = ConferenceReliefCapture.Fixtures[0];
        var frames = ConferenceReliefCapture.Read(fixture);
        var captured = frames.Select(f => WithoutActionId(f.Text)).ToHashSet(StringComparer.Ordinal);
        await using var replay = await ConferenceCaptureReplay.StartAsync();

        await replay.ReplayAsync(frames, [ConferenceReliefCapture.AnchorStep, ConferenceReliefCapture.InboundRelief]);

        using var scope = new AssertionScope();
        replay.Written.Should().NotBeEmpty();
        replay.Written.Where(w => !captured.Contains(WithoutActionId(w))).Should().BeEmpty(
            "every frame written is one of the capture's, its ActionID aside");
        replay.Written.Where(w => w.Contains("ActionID: ", StringComparison.Ordinal))
            .Should().OnlyContain(w => w.Contains("Conference: capture-room", StringComparison.Ordinal)
                || w.StartsWith("Response: ", StringComparison.Ordinal)
                || w.StartsWith("Event: ConfbridgeListComplete", StringComparison.Ordinal),
                "the only frames carrying an ActionID are the captured answer to the SDK's own listing");
    }

    [Fact]
    public async Task AssertEveryRequestAnswered_ShouldThrow_WhenTheCaptureHoldsNoAnswerForTheSdksListing()
    {
        var fixture = ConferenceReliefCapture.Fixtures[0];
        var withoutAnswers = ConferenceReliefCapture.Read(fixture)
            .Where(f => !(f.ActionId is not null && (f.Is("ConfbridgeList") || f.Is("ConfbridgeListComplete"))))
            .ToList();
        await using var replay = await ConferenceCaptureReplay.StartAsync();

        await replay.ReplayAsync(withoutAnswers, [ConferenceReliefCapture.AnchorStep, ConferenceReliefCapture.InboundRelief]);
        await replay.Peer.AskedAtLeast("ConfbridgeList", 1).WaitAsync(Run.Bound, TestContext.Current.CancellationToken);

        replay.Invoking(r => r.AssertEveryRequestAnswered()).Should().Throw<InvalidOperationException>(
            "the SDK asked for the room's listing and the capture held no answer to give it");
    }

    private static string WithoutActionId(string frame) =>
        string.Join("\r\n", frame.Split("\r\n").Where(l => !l.StartsWith("ActionID: ", StringComparison.Ordinal)));
}
