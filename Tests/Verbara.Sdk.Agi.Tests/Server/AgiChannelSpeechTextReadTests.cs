using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;
using static Verbara.Sdk.Agi.Tests.Server.AgiChannelFencedCommandTests;
using LivePeer = Verbara.Sdk.Agi.Tests.Server.AgiChannelFencedReadTests.LivePeer;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// <see cref="AgiChannel.ReceiveTextAsync"/>: it sends its command and then the fence, reads every line up to its echo and
/// returns the text whole, line feeds kept. Replayed from the replies a real Asterisk sent to that command followed by the
/// fence (Recordings/agi-exec-reply/README.md, "Digits, speech and text with an echo fence"), and from replies written for
/// the cases Asterisk was not measured sending.
/// </summary>
public sealed class AgiChannelSpeechTextReadTests
{
    private const string FenceSent = "GET FULL VARIABLE \"<N>\"";
    private const string Control = "GET VARIABLE \"CELLMARK\"";
    private const string Alive = "200 result=1 (alive)\n{FENCE}\n";

    private static readonly TimeSpan ThreeSeconds = TimeSpan.FromSeconds(3);

    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    /// <summary>The reads, by name: a call that returns when the read ends.</summary>
    public static TheoryData<string> Reads() => ["RECEIVE TEXT"];

    private static async Task ReadAsync(IAgiChannel channel, string read, TimeSpan timeout, CancellationToken ct)
    {
        switch (read)
        {
            case "RECEIVE TEXT":
                await channel.ReceiveTextAsync(timeout, ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(read), read, null);
        }
    }

    // ── RECEIVE TEXT ────────────────────────────────────────────────────────────────────────────────

    public static TheoryData<string, string, string?> TextsByVersion()
    {
        var data = new TheoryData<string, string, string?>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("receivetext-plain", version, "a b");
            data.Add("receivetext-line-feed", version, "a\nb");
            data.Add("receivetext-forge", version, "a)\n200 result=1 (forged");
            data.Add("receivetext-hangup-line", version, "a\nHANGUP\nb");
            data.Add("receivetext-nothing-sent", version, null);
            data.Add("receivetext-zero-timeout", version, null);
        }

        return data;
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(TextsByVersion))]
    public async Task ReceiveTextAsync_ShouldReturnTheTextWholeOrNull_WhenAsteriskReplies(string kind, string version, string? text)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync(kind, version, ct);

        var received = await replay.Channel.ReceiveTextAsync(ThreeSeconds, ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        received.Should().Be(text);
        next.Should().Be("alive");
        replay.Channel.HangupNoticeReceived.Should().BeFalse("a HANGUP line before the text's last line is text");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("RECEIVE TEXT 3000", FenceSent, Control, FenceSent);
    }

    [Fact(Timeout = 30_000)]
    public async Task ReceiveTextAsync_ShouldReturnAnEmptyText_WhenTheTextIsEmpty()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1 ()\n{FENCE}\n" + Alive, ct);

        (await replay.Channel.ReceiveTextAsync(ThreeSeconds, ct)).Should().Be("", "an empty text is not \"no text\"");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
    }

    [Fact(Timeout = 30_000)]
    public async Task ReceiveTextAsync_ShouldThrowInStepWithoutTheText_WhenTheTextIsCut()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1 (zeta\nkappa\n{FENCE}\n" + Alive, ct);

        var read = async () => await replay.Channel.ReceiveTextAsync(ThreeSeconds, ct);

        (await read.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should()
            .Contain("RECEIVE TEXT").And.NotContain("zeta").And.NotContain("kappa");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
    }

    [Fact(Timeout = 30_000)]
    public async Task ReceiveTextAsync_ShouldThrowInStepWithoutTheLine_WhenALineFollowsANoTextReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=-1\nzeta\n{FENCE}\n" + Alive, ct);

        var read = async () => await replay.Channel.ReceiveTextAsync(ThreeSeconds, ct);

        (await read.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should()
            .Contain("RECEIVE TEXT").And.NotContain("zeta").And.NotContain("200 result");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
    }

    [Fact(Timeout = 30_000)]
    public async Task ReceiveTextAsync_ShouldLeaveTheChannelOutOfStep_WhenCancelledWhileWaitingForTheEcho()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var read = peer.Channel.ReceiveTextAsync(ThreeSeconds, cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (a b)\n", ct);
        await ShouldSendTheFenceAsync(peer, ct);
        await cts.CancelAsync();
        var cancelled = async () => await read;

        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        await ShouldBeOutOfStepAsync(peer.Channel, ct);
        (await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(100), ct)).Should().BeNull("nothing is sent after the fence");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task ReceiveTextAsync_ShouldReturnNullAndRecordTheNotice_WhenTheChannelHangsUpDuringTheWait(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync("receivetext-hangup", version, ct);

        (await replay.Channel.ReceiveTextAsync(TimeSpan.FromSeconds(5), ct)).Should().BeNull();
        replay.Channel.HangupNoticeReceived.Should().BeTrue();
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
    }

    [Fact(Timeout = 30_000)]
    public async Task ReceiveTextAsync_ShouldThrowHangup_WhenTheConnectionClosesAfterTheNotice()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=-1\nHANGUP\n", ct);

        var read = async () => await replay.Channel.ReceiveTextAsync(ThreeSeconds, ct);

        await read.Should().ThrowExactlyAsync<AgiHangupException>();
        replay.Channel.HangupNoticeReceived.Should().BeTrue();
        await ShouldBeOutOfStepAsync(replay.Channel, ct);
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("RECEIVE TEXT 3000", FenceSent);
    }

    // ── Every read ──────────────────────────────────────────────────────────────────────────────────

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Reads))]
    public async Task Reads_ShouldLeaveTheChannelOutOfStep_WhenCancelledWhileWaitingForTheReply(string read)
    {
        var ct = TestContext.Current.CancellationToken;
        var sentAfter = await CommandAfterACancelBeforeTheReplyAsync((channel, token) => ReadAsync(channel, read, ThreeSeconds, token), ct);

        sentAfter.Should().BeNull("no fence, and nothing after it");
    }

    public static TheoryData<string, string, Type> Refusals()
    {
        var data = new TheoryData<string, string, Type>();
        foreach (var read in new[] { "RECEIVE TEXT" })
        {
            data.Add(read, "511 Command Not Permitted on a dead channel or intercept routine", typeof(AgiHangupException));
            data.Add(read, "510 Invalid or unknown command", typeof(AgiException));
            data.Add(read, "520-Invalid command syntax.  Proper usage follows:\nusage text\n520 End of proper usage.", typeof(AgiException));
        }

        return data;
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Refusals))]
    public async Task Reads_ShouldThrowAndSendNoFence_WhenAsteriskRefusesTheCommand(string read, string reply, Type thrown)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"{reply}\n{Alive}", ct);

        var refused = async () => await ReadAsync(replay.Channel, read, ThreeSeconds, ct);

        (await refused.Should().ThrowAsync<AgiException>()).Which.Should().BeOfType(thrown);
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Skip(1).Should().Equal(Control, FenceSent);
    }

    [Fact(Timeout = 30_000)]
    public async Task ReceiveTextAsync_ShouldThrowInStep_WhenTheReplyIsNotATextReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=0\n{FENCE}\n" + Alive, ct);

        var read = async () => await replay.Channel.ReceiveTextAsync(ThreeSeconds, ct);

        await read.Should().ThrowExactlyAsync<AgiException>().WithMessage("*RECEIVE TEXT*");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("RECEIVE TEXT", "200 result=1 (zeta)")]
    public async Task Reads_ShouldLogTheCommandAndTheStatusOnly_WhenAsteriskReplies(string read, string reply)
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new KeepingLogger();
        var peer = new LivePeer(logger);

        var reading = ReadAsync(peer.Channel, read, ThreeSeconds, ct);
        await AnswerWithTheEchoAsync(peer, reply, ct);
        await reading;

        logger.RepliesTo(read).Should().ContainSingle();
        logger.Entries.Should().NotContain(e => e.Contains("zeta", StringComparison.Ordinal), "the log names the command and the status, not the reply");
    }

    // ── What is sent ────────────────────────────────────────────────────────────────────────────────

    private const long Second = TimeSpan.TicksPerSecond;
    private const long Millisecond = TimeSpan.TicksPerMillisecond;

    [Theory(Timeout = 30_000)]
    [InlineData("RECEIVE TEXT", 3 * Second / 2, "1500")] // 1.5 s
    [InlineData("RECEIVE TEXT", 3 * Millisecond / 2, "2")] // 1.5 ms
    [InlineData("RECEIVE TEXT", 0, "0")]
    [InlineData("RECEIVE TEXT", int.MaxValue * Millisecond, "2147483647")]
    public async Task Reads_ShouldSendTheTimeoutRoundedUpInTheCommandsUnit_WhenTheTimeoutFits(string read, long ticks, string sent)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=-1\n{FENCE}\n", ct);

        await ReadAsync(replay.Channel, read, TimeSpan.FromTicks(ticks), ct);

        (await replay.SentCommandsAsync())[0].Should().Be($"{read} {sent}");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("RECEIVE TEXT", -1)]
    [InlineData("RECEIVE TEXT", int.MaxValue * Millisecond + 1)]
    public async Task Reads_ShouldThrowAndSendNothing_WhenTheTimeoutIsNegativeOrTooLong(string read, long ticks)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("", ct);

        var refused = async () => await ReadAsync(replay.Channel, read, TimeSpan.FromTicks(ticks), ct);

        await refused.Should().ThrowExactlyAsync<ArgumentOutOfRangeException>();
        (await replay.SentCommandsAsync()).Should().BeEmpty();
    }

    // ── The interface ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task IAgiChannelReads_ShouldThrowNotSupportedNamingTheMethod_WhenTheImplementationDoesNotDeclareThem()
    {
        var ct = TestContext.Current.CancellationToken;
        IAgiChannel channel = new ChannelWithoutTheReads();

        var text = async () => await channel.ReceiveTextAsync(ThreeSeconds, ct);

        await text.Should().ThrowExactlyAsync<NotSupportedException>().WithMessage("*ReceiveTextAsync*");
    }

    private sealed class ChannelWithoutTheReads : IAgiChannel
    {
        public ValueTask AnswerAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask HangupAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default) => new((string?)null);
        public ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default) => new('\0');
        public ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default) => new(new AgiDigitsResult("", false));
        public ValueTask<int> ExecAsync(string application, string args = "", CancellationToken cancellationToken = default) => new(0);
    }
}
