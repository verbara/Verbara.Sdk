using System.Net.Sockets;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;
using static Verbara.Sdk.Agi.Tests.Server.AgiChannelFencedCommandTests;
using LivePeer = Verbara.Sdk.Agi.Tests.Server.AgiChannelFencedReadTests.LivePeer;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// <see cref="AgiChannel.SpeechRecognizeAsync"/> and <see cref="AgiChannel.ReceiveTextAsync"/>: each sends its command and
/// then the fence, reads every line up to its echo and returns the reply whole, line feeds kept. Replayed from the replies
/// a real Asterisk sent to those commands followed by the fence (Recordings/agi-exec-reply/README.md, "Digits, speech and
/// text with an echo fence"), and from replies written for the cases Asterisk was not measured sending.
/// </summary>
public sealed class AgiChannelSpeechTextReadTests
{
    private const string FenceSent = "GET FULL VARIABLE \"<N>\"";
    private const string Control = "GET VARIABLE \"CELLMARK\"";
    private const string SpeechFields = "endpos=0 results=1 score0=900 ";
    private const string Alive = "200 result=1 (alive)\n{FENCE}\n";

    private static readonly TimeSpan ThreeSeconds = TimeSpan.FromSeconds(3);

    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    /// <summary>The two reads, by name: a call that returns when the read ends.</summary>
    public static TheoryData<string> Reads() => ["SPEECH RECOGNIZE", "RECEIVE TEXT"];

    private static async Task ReadAsync(IAgiChannel channel, string read, TimeSpan timeout, CancellationToken ct)
    {
        switch (read)
        {
            case "SPEECH RECOGNIZE":
                await channel.SpeechRecognizeAsync("beep", timeout, ct);
                break;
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

    [Theory(Timeout = 30_000)]
    [InlineData("200 result=1 (zeta\nkappa){FENCE}\n")]
    [InlineData("200 result=-1\nzeta{FENCE}\n")]
    [InlineData("200 result=1 (zeta)\nkappa){FENCE}\n")] // the first line closes: only the glued text tells the cut
    public async Task ReceiveTextAsync_ShouldThrowInStepWithoutTheText_WhenTheEchoIsGluedToALine(string replies)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(replies + Alive, ct);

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

    /// <summary>A text can go on over later lines, so it is whole before a notice once its last line ends in <c>)</c>.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData("200 result=1 (a\nb)\nHANGUP\n", true)]
    [InlineData("200 result=1 (a\nb\nHANGUP\n", false)] // no line ends the text: HANGUP may be part of it
    public async Task ReceiveTextAsync_ShouldReadTheLastLineAsANoticeOnlyAfterAWholeText_WhenTheStreamEnds(string replies, bool whole)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(replies, ct);

        var read = async () => await replay.Channel.ReceiveTextAsync(ThreeSeconds, ct);

        (await read.Should().ThrowAsync<AgiException>()).Which.Should().BeOfType(whole ? typeof(AgiHangupException) : typeof(AgiException));
        replay.Channel.HangupNoticeReceived.Should().Be(whole);
        await ShouldBeOutOfStepAsync(replay.Channel, ct);
    }

    // ── SPEECH RECOGNIZE ────────────────────────────────────────────────────────────────────────────

    public static TheoryData<string, string, AgiSpeechOutcome, string, bool> SpeechRepliesByVersion()
    {
        var data = new TheoryData<string, string, AgiSpeechOutcome, string, bool>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("speech-plain", version, AgiSpeechOutcome.Speech, SpeechFields + "text0=\"a b\" grammar0=g1", false);
            data.Add("speech-text-line-feed", version, AgiSpeechOutcome.Speech, SpeechFields + "text0=\"a\nb\" grammar0=g1", false);
            data.Add("speech-grammar-forge", version, AgiSpeechOutcome.Speech, SpeechFields + "text0=\"ab\" grammar0=g1\n200 result=1 (forged)", false);
            // On the wire a grammar's own HANGUP line and Asterisk's notice are the same bytes.
            data.Add("speech-grammar-hangup-line", version, AgiSpeechOutcome.Speech, SpeechFields + "text0=\"ab\" grammar0=g1", true);
            data.Add("speech-digit", version, AgiSpeechOutcome.Digit, "digit=5 endpos=0", false);
            data.Add("speech-timeout", version, AgiSpeechOutcome.Timeout, "endpos=0", false);
            data.Add("speech-hangup", version, AgiSpeechOutcome.Hangup, "endpos=0", true);
            data.Add("speech-zero-timeout-hangup", version, AgiSpeechOutcome.Hangup, "endpos=0", true);
            data.Add("speech-no-speech-object", version, AgiSpeechOutcome.NotAttempted, "", false);
        }

        return data;
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(SpeechRepliesByVersion))]
    public async Task SpeechRecognizeAsync_ShouldReturnTheOutcomeAndTheFieldsWhole_WhenAsteriskReplies(
        string kind, string version, AgiSpeechOutcome outcome, string fields, bool notice)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync(kind, version, ct);

        var result = await replay.Channel.SpeechRecognizeAsync("beep", ThreeSeconds, ct);
        var noticed = replay.Channel.HangupNoticeReceived;
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        result.Outcome.Should().Be(outcome);
        result.Fields.Should().Be(fields);
        noticed.Should().Be(notice);
        next.Should().Be("alive");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "SPEECH RECOGNIZE \"beep\" 3", FenceSent, Control, FenceSent);
    }

    /// <summary>Written for the test: read from Asterisk's source as a form it cannot reach, so it was never captured.</summary>
    [Fact(Timeout = 30_000)]
    public async Task SpeechRecognizeAsync_ShouldReturnNotAttemptedWithItsFields_WhenResultZeroCarriesAnEndPosition()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=0 endpos=7\n{FENCE}\n", ct);

        var result = await replay.Channel.SpeechRecognizeAsync("beep", ThreeSeconds, ct);

        (result.Outcome, result.Fields).Should().Be((AgiSpeechOutcome.NotAttempted, "endpos=7"));
    }

    [Theory(Timeout = 30_000)]
    [InlineData("200 result=1 (digit) digit=5 endpos=0\nx\n{FENCE}\n", "digit=5")] // a line after a one-line form
    [InlineData("200 result=1 (timeout) endpos=0\nzeta\n{FENCE}\n", "zeta")]
    [InlineData("200 result=1 (hangup) endpos=0\nzeta\n{FENCE}\n", "zeta")]
    [InlineData("200 result=0\nzeta\n{FENCE}\n", "zeta")]
    [InlineData("200 result=1 (speech) endpos=0 text0=\"zeta\"\ng1{FENCE}\n", "zeta")] // the echo glued to a line
    [InlineData("200 result=1 (other) endpos=0\n{FENCE}\n", "(other)")] // none of the command's forms
    [InlineData("200 result=01\n{FENCE}\n", "result=01")] // a longer number that starts as result=0
    public async Task SpeechRecognizeAsync_ShouldThrowInStepWithoutTheReplysText_WhenTheReplyIsNotWholeOrNotASpeechReply(
        string replies, string text)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(replies + Alive, ct);

        var read = async () => await replay.Channel.SpeechRecognizeAsync("beep", ThreeSeconds, ct);

        (await read.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should()
            .Contain("SPEECH RECOGNIZE").And.NotContain(text).And.NotContain("200 result");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
    }

    [Fact(Timeout = 30_000)]
    public async Task SpeechRecognizeAsync_ShouldRecordTheNoticeAndThrow_WhenItFollowsAReplyInNoneOfTheForms()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1 (other) endpos=0\nHANGUP\n{FENCE}\n" + Alive, ct);

        var read = async () => await replay.Channel.SpeechRecognizeAsync("beep", ThreeSeconds, ct);

        await read.Should().ThrowExactlyAsync<AgiException>();
        replay.Channel.HangupNoticeReceived.Should().BeTrue("the echo was read, so the HANGUP line right before it is a notice");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
    }

    /// <summary>How the connection ends: closed, or failed as a reset the transport reports.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpeechRecognizeAsync_ShouldThrowHangup_WhenTheConnectionEndsAfterAHangupReplyAndItsNotice(bool reset)
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer(sendWaitsUntilRead: true);
        var error = reset ? new IOException("Connection reset by peer", new SocketException((int)SocketError.ConnectionReset)) : null;

        var read = peer.Channel.SpeechRecognizeAsync("beep", ThreeSeconds, ct).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (hangup) endpos=0\n", ct);
        await ShouldSendTheFenceAsync(peer, ct);
        await peer.SendAsync("HANGUP\n", ct);
        await peer.EndAsync(error);
        var ended = async () => await read;

        (await ended.Should().ThrowExactlyAsync<AgiHangupException>()).Which.InnerException.Should().BeSameAs(error);
        peer.Channel.HangupNoticeReceived.Should().BeTrue();
        await ShouldBeOutOfStepAsync(peer.Channel, ct);
        (await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(100), ct)).Should().BeNull("nothing is written after the fence");
    }

    /// <summary>Only <c>(speech)</c> goes on over later lines, so only there is a reply of two lines whole before a notice.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData("200 result=1 (speech) endpos=0\ng1\nHANGUP\n", true)]
    [InlineData("200 result=1 (digit) digit=5 endpos=0\nx\nHANGUP\n", false)]
    [InlineData("200 result=1 (other) endpos=0\nHANGUP\n", false)]
    public async Task SpeechRecognizeAsync_ShouldReadTheLastLineAsANoticeOnlyAfterAWholeReply_WhenTheStreamEnds(string replies, bool whole)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(replies, ct);

        var read = async () => await replay.Channel.SpeechRecognizeAsync("beep", ThreeSeconds, ct);

        (await read.Should().ThrowAsync<AgiException>()).Which.Should().BeOfType(whole ? typeof(AgiHangupException) : typeof(AgiException));
        replay.Channel.HangupNoticeReceived.Should().Be(whole);
        await ShouldBeOutOfStepAsync(replay.Channel, ct);
    }

    [Fact(Timeout = 30_000)]
    public async Task SpeechRecognizeAsync_ShouldRethrowTheResetAndStopTheChannel_WhenNoNoticeCameBeforeIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer(sendWaitsUntilRead: true);
        var reset = new IOException("Connection reset by peer", new SocketException((int)SocketError.ConnectionReset));

        var read = peer.Channel.SpeechRecognizeAsync("beep", ThreeSeconds, ct).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (timeout) endpos=0\n", ct);
        await ShouldSendTheFenceAsync(peer, ct);
        await peer.EndAsync(reset);
        var ended = async () => await read;

        (await ended.Should().ThrowExactlyAsync<IOException>()).Which.Should().BeSameAs(reset);
        peer.Channel.HangupNoticeReceived.Should().BeFalse();
        await ShouldBeOutOfStepAsync(peer.Channel, ct);
    }

    [Fact(Timeout = 30_000)]
    public async Task SpeechRecognizeAsync_ShouldRecordTheNotice_WhenCancelledAfterIt()
    {
        var ct = TestContext.Current.CancellationToken;
        // Each send returns once the channel has read every byte of it: the notice is read before the cancel.
        var peer = new LivePeer(sendWaitsUntilRead: true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var read = peer.Channel.SpeechRecognizeAsync("beep", ThreeSeconds, cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (hangup) endpos=0\n", ct);
        await ShouldSendTheFenceAsync(peer, ct);
        await peer.SendAsync("HANGUP\n", ct);
        await cts.CancelAsync();
        var cancelled = async () => await read;

        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        peer.Channel.HangupNoticeReceived.Should().BeTrue();
        await ShouldBeOutOfStepAsync(peer.Channel, ct);
    }

    // ── Both reads ──────────────────────────────────────────────────────────────────────────────────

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
        foreach (var read in new[] { "SPEECH RECOGNIZE", "RECEIVE TEXT" })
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

        var refusal = (await refused.Should().ThrowAsync<AgiException>()).Which;
        refusal.Should().BeOfType(thrown);
        refusal.Message.Should().NotContainAny("Not Permitted", "Invalid", "usage text");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Skip(1).Should().Equal(Control, FenceSent);
    }

    [Fact(Timeout = 30_000)]
    public async Task ReceiveTextAsync_ShouldThrowInStepWithoutTheReply_WhenItIsNotATextReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=0 (zeta)\n{FENCE}\n" + Alive, ct);

        var read = async () => await replay.Channel.ReceiveTextAsync(ThreeSeconds, ct);

        (await read.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should()
            .Contain("RECEIVE TEXT").And.NotContain("zeta").And.NotContain("200 result");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("SPEECH RECOGNIZE", "200 result=1 (speech) endpos=0 text0=\"zeta\" grammar0=g1")]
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
    [InlineData("SPEECH RECOGNIZE", 1, "1")] // one tick: 0 would wait with no time limit
    [InlineData("SPEECH RECOGNIZE", 21 * Second / 10, "3")] // 2.1 s
    [InlineData("SPEECH RECOGNIZE", 5 * Second / 2, "3")] // 2.5 s
    [InlineData("SPEECH RECOGNIZE", 3 * Second, "3")]
    [InlineData("SPEECH RECOGNIZE", 0, "0")]
    [InlineData("SPEECH RECOGNIZE", int.MaxValue * Second, "2147483647")]
    [InlineData("RECEIVE TEXT", 1, "1")] // one tick: 0 would not wait
    [InlineData("RECEIVE TEXT", 21 * Millisecond / 10, "3")] // 2.1 ms
    [InlineData("RECEIVE TEXT", 3 * Second / 2, "1500")] // 1.5 s
    [InlineData("RECEIVE TEXT", 3 * Millisecond / 2, "2")] // 1.5 ms
    [InlineData("RECEIVE TEXT", 0, "0")]
    [InlineData("RECEIVE TEXT", int.MaxValue * Millisecond, "2147483647")]
    public async Task Reads_ShouldSendTheTimeoutRoundedUpInTheCommandsUnit_WhenTheTimeoutFits(string read, long ticks, string sent)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            (read == "SPEECH RECOGNIZE" ? "200 result=0" : "200 result=-1") + "\n{FENCE}\n", ct);

        await ReadAsync(replay.Channel, read, TimeSpan.FromTicks(ticks), ct);

        (await replay.SentCommandsAsync())[0].Should().Be(read == "SPEECH RECOGNIZE" ? $"SPEECH RECOGNIZE \"beep\" {sent}" : $"RECEIVE TEXT {sent}");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("SPEECH RECOGNIZE", -1)]
    [InlineData("SPEECH RECOGNIZE", int.MaxValue * Second + 1)]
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

    [Fact(Timeout = 30_000)]
    public async Task SpeechRecognizeAsync_ShouldSendThePromptQuotedAndEscaped_WhenItHoldsASpaceAQuoteAndABackslash()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=0\n{FENCE}\n", ct);

        await replay.Channel.SpeechRecognizeAsync("/tmp/a b\"c\\d", ThreeSeconds, ct);

        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("SPEECH RECOGNIZE \"/tmp/a b\\\"c\\\\d\" 3", FenceSent);
    }

    [Fact(Timeout = 30_000)]
    public async Task SpeechRecognizeAsync_ShouldThrowAndSendNothing_WhenThePromptIsNull()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("", ct);

        var read = async () => await replay.Channel.SpeechRecognizeAsync(null!, ThreeSeconds, ct);

        await read.Should().ThrowExactlyAsync<ArgumentNullException>();
        (await replay.SentCommandsAsync()).Should().BeEmpty();
    }

    // ── The result ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>The outcome's zero value is <c>Speech</c>: a result built without one would read as recognized speech.</summary>
    [Fact]
    public void Outcome_ShouldBeRequired_WhenAResultIsBuilt() =>
        typeof(AgiSpeechResult).GetProperty(nameof(AgiSpeechResult.Outcome))
            .Should().BeDecoratedWith<System.Runtime.CompilerServices.RequiredMemberAttribute>();

    // ── The interface ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task IAgiChannelReads_ShouldThrowNotSupportedNamingTheMethod_WhenTheImplementationDoesNotDeclareThem()
    {
        var ct = TestContext.Current.CancellationToken;
        IAgiChannel channel = new ChannelWithoutTheReads();

        var speech = async () => await channel.SpeechRecognizeAsync("beep", ThreeSeconds, ct);
        var text = async () => await channel.ReceiveTextAsync(ThreeSeconds, ct);

        await speech.Should().ThrowExactlyAsync<NotSupportedException>().WithMessage("*SpeechRecognizeAsync*");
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
