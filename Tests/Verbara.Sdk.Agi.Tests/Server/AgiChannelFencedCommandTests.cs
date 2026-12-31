using Microsoft.Extensions.Logging;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;
using LivePeer = Verbara.Sdk.Agi.Tests.Server.AgiChannelFencedReadTests.LivePeer;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// <c>GET DATA</c> through <see cref="AgiChannel.GetDataAsync"/>, and <c>SPEECH RECOGNIZE</c>, <c>RECEIVE TEXT</c> and
/// <c>GET DATA</c> through <see cref="AgiChannel.SendCommandAsync(AgiCommandBase, CancellationToken)"/>: each sends the
/// command and then the fence, and reads every line up to its echo, so a reply split by a line feed leaves nothing for the
/// next command. Replayed from the replies a real Asterisk sent to those commands followed by the fence
/// (Recordings/agi-exec-reply/README.md, "Digits, speech and text with an echo fence"), and from replies written for the
/// cases Asterisk was not measured sending.
/// </summary>
public sealed class AgiChannelFencedCommandTests
{
    private const string FenceSent = "GET FULL VARIABLE \"<N>\"";
    private const string Control = "GET VARIABLE \"CELLMARK\"";
    private const string SpeechStart = "200 result=1 (speech) endpos=0 results=1 score0=900 ";

    // The bound on a call the channel must refuse at once, and on a fence that must be sent: a channel that does neither
    // fails on the assertion instead of waiting for a peer that never answers.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    /// <summary>The three command classes the typed overload fences.</summary>
    public static TheoryData<string> FencedCommands() => ["SPEECH RECOGNIZE", "RECEIVE TEXT", "GET DATA"];

    private static AgiCommandBase CommandOf(string name) => name switch
    {
        "SPEECH RECOGNIZE" => new SpeechRecognizeCommand { Prompt = "beep", Timeout = 3 },
        "RECEIVE TEXT" => new ReceiveTextCommand { Timeout = 3000 },
        "GET DATA" => new GetDataCommand { File = "beep", Timeout = 3000, MaxDigits = 4 },
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    // ── GetDataAsync ────────────────────────────────────────────────────────────────────────────────

    public static TheoryData<string, string, string, bool> DigitReadsByVersion()
    {
        var data = new TheoryData<string, string, string, bool>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("getdata-timeout-after-digits", version, "12", true);
            data.Add("getdata-max-digits", version, "12", false);
            data.Add("getdata-timeout-no-digits", version, "", true);
        }

        return data;
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(DigitReadsByVersion))]
    public async Task GetDataAsync_ShouldReturnTheDigitsAndReadTheFence_WhenAsteriskRepliesWithDigits(
        string kind, string version, string digits, bool timedOut)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync(kind, version, ct);

        var result = await replay.Channel.GetDataAsync("beep", 3000, 4, ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        result.Should().Be(new AgiDigitsResult(digits, timedOut));
        next.Should().Be("alive", "the fence's echo was read by the digits read, not by the next command");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "GET DATA \"beep\" 3000 4", FenceSent, Control, FenceSent);
    }

    /// <summary>Written for the test: Asterisk was measured sending an interim line for <c>GOSUB</c> only.</summary>
    [Fact(Timeout = 30_000)]
    public async Task GetDataAsync_ShouldReadTheReplyAfterIt_WhenAnInterimLineComesFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"100 result=0 Trying...\n200 result=12\n{AgiExecCapture.Fence}\n200 result=1 (alive)\n{AgiExecCapture.Fence}\n", ct);

        var result = await replay.Channel.GetDataAsync("beep", cancellationToken: ct);

        result.Should().Be(new AgiDigitsResult("12", false), "a 100 line announces the reply and is not the reply");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("GET DATA \"beep\"", FenceSent, Control, FenceSent);
    }

    /// <summary>A control: a refusal is answered without a fence, before and after.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData("511 Command Not Permitted on a dead channel or intercept routine", typeof(AgiHangupException))]
    [InlineData("510 Invalid or unknown command", typeof(AgiException))]
    [InlineData("520-Invalid command syntax.  Proper usage follows:\nusage text\n520 End of proper usage.", typeof(AgiException))]
    public async Task GetDataAsync_ShouldSendNoFence_WhenAsteriskRefusesTheCommand(string reply, Type thrown)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"{reply}\n200 result=1 (alive)\n{AgiExecCapture.Fence}\n", ct);

        var read = async () => await replay.Channel.GetDataAsync("beep", cancellationToken: ct);

        (await read.Should().ThrowAsync<AgiException>()).Which.Should().BeOfType(thrown);
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("GET DATA \"beep\"", Control, FenceSent);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("200 result=1\n2 (timeout)\n{FENCE}\n")] // a digit string holding a line feed
    [InlineData("200 result=1\n2{FENCE}\n")] // the echo glued to the second line
    public async Task GetDataAsync_ShouldThrowInStepWithoutTheReplysText_WhenTheReplyIsSplitOrGluedToTheEcho(string replies)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"{replies}200 result=1 (alive)\n{AgiExecCapture.Fence}\n", ct);

        var read = async () => await replay.Channel.GetDataAsync("beep", cancellationToken: ct);

        (await read.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should()
            .Contain("GET DATA").And.NotContain("200 result").And.NotContain("(timeout)");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive", "the echo was read: the channel is in step");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task GetDataAsync_ShouldThrowAndRecordTheNotice_WhenTheChannelHangsUpDuringTheWait(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync("getdata-hangup", version, ct);

        var read = async () => await replay.Channel.GetDataAsync("beep", 5000, 4, ct);

        await read.Should().ThrowExactlyAsync<AgiException>();
        replay.Channel.HangupNoticeReceived.Should().BeTrue("the notice came between the reply and the echo, which this read read");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetDataAsync_ShouldLeaveTheChannelOutOfStep_WhenCancelledWhileWaitingForTheEcho()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var read = peer.Channel.GetDataAsync("beep", cancellationToken: cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=12 (timeout)\n", ct);
        await ShouldSendTheFenceAsync(peer, ct);
        await cts.CancelAsync();
        var cancelled = async () => await read;

        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        await ShouldBeOutOfStepAsync(peer.Channel, ct);
        (await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(100), ct)).Should().BeNull("nothing is sent after the fence");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetDataAsync_ShouldThrowAndLeaveTheChannelOutOfStep_WhenTheStreamEndsAfterTheReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=12 (timeout)\n", ct);

        var read = async () => await replay.Channel.GetDataAsync("beep", cancellationToken: ct);

        await read.Should().ThrowExactlyAsync<AgiException>("the echo never came, and no notice says the channel hung up");
        await ShouldBeOutOfStepAsync(replay.Channel, ct);
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("GET DATA \"beep\"", FenceSent);
    }

    [Fact(Timeout = 30_000)]
    public async Task GetDataAsync_ShouldThrowHangup_WhenTheStreamEndsAfterTheReplyAndANotice()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=-1\nHANGUP\n", ct);

        var read = async () => await replay.Channel.GetDataAsync("beep", cancellationToken: ct);

        await read.Should().ThrowExactlyAsync<AgiHangupException>("the reply is whole and the notice followed it");
        replay.Channel.HangupNoticeReceived.Should().BeTrue();
        await ShouldBeOutOfStepAsync(replay.Channel, ct);
    }

    [Fact(Timeout = 30_000)]
    public async Task GetDataAsync_ShouldNotReadTheLastLineAsANotice_WhenTheStreamEndsAfterASplitReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1\n2\nHANGUP\n", ct);

        var read = async () => await replay.Channel.GetDataAsync("beep", cancellationToken: ct);

        await read.Should().ThrowExactlyAsync<AgiException>("the reply is not one line, so it was not read whole");
        replay.Channel.HangupNoticeReceived.Should().BeFalse();
        await ShouldBeOutOfStepAsync(replay.Channel, ct);
    }

    [Fact(Timeout = 30_000)]
    public async Task GetDataAsync_ShouldLeaveTheChannelOutOfStep_WhenCancelledWhileWaitingForTheReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var sentAfter = await CommandAfterACancelBeforeTheReplyAsync((channel, token) => channel.GetDataAsync("beep", cancellationToken: token).AsTask(), ct);

        sentAfter.Should().BeNull("no fence, and nothing after it");
    }

    // ── The typed overload ──────────────────────────────────────────────────────────────────────────

    /// <summary>Each captured reply of more than one line and the raw line the typed overload returns for it.</summary>
    public static TheoryData<string, string, string, string> SplitRepliesByVersion()
    {
        var data = new TheoryData<string, string, string, string>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("speech-text-line-feed", version, "SPEECH RECOGNIZE", SpeechStart + "text0=\"a\nb\" grammar0=g1");
            data.Add("speech-grammar-forge", version, "SPEECH RECOGNIZE", SpeechStart + "text0=\"ab\" grammar0=g1\n200 result=1 (forged)");
            data.Add("receivetext-line-feed", version, "RECEIVE TEXT", "200 result=1 (a\nb)");
            data.Add("receivetext-forge", version, "RECEIVE TEXT", "200 result=1 (a)\n200 result=1 (forged)");
            data.Add("receivetext-hangup-line", version, "RECEIVE TEXT", "200 result=1 (a\nHANGUP\nb)");
        }

        return data;
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(SplitRepliesByVersion))]
    public async Task SendCommandAsync_ShouldReturnTheReplyWhole_WhenATypedCommandsReplyHoldsALineFeed(
        string kind, string version, string command, string rawLine)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync(kind, version, ct);

        var reply = await replay.Channel.SendCommandAsync(CommandOf(command), ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        reply.RawLine.Should().Be(rawLine);
        reply.StatusCode.Should().Be(200);
        next.Should().Be("alive", "no line of the reply was left for the next command");
        replay.Channel.HangupNoticeReceived.Should().BeFalse();
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            CommandOf(command).BuildCommand(), FenceSent, Control, FenceSent);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("GET DATA", "200 result=1\n2 (timeout)\n{FENCE}\n", "200 result=1\n2 (timeout)")]
    [InlineData("SPEECH RECOGNIZE", "200 result=1 (speech) endpos=0\ng1{FENCE}\n", "200 result=1 (speech) endpos=0\ng1")]
    [InlineData("SPEECH RECOGNIZE", "200 result=1 (speech) endpos=0\r\ng1\r\n{FENCE}\n", "200 result=1 (speech) endpos=0\r\ng1")] // the last CR ends the line
    [InlineData("SPEECH RECOGNIZE", "200 result=1 (speech) endpos=0\ng1\r{FENCE}\n", "200 result=1 (speech) endpos=0\ng1\r")] // before the echo it is text
    [InlineData("SPEECH RECOGNIZE", "200 result=1 (speech) endpos=0\nHANGUP\ng1{FENCE}\n", "200 result=1 (speech) endpos=0\nHANGUP\ng1")] // text follows HANGUP: no notice
    public async Task SendCommandAsync_ShouldReturnEveryLineWithoutThrowing_WhenATypedCommandsReplyIsSplitOrGluedToTheEcho(
        string command, string replies, string rawLine)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"{replies}200 result=1 (alive)\n{AgiExecCapture.Fence}\n", ct);

        var reply = await replay.Channel.SendCommandAsync(CommandOf(command), ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        reply.RawLine.Should().Be(rawLine);
        replay.Channel.HangupNoticeReceived.Should().BeFalse();
        next.Should().Be("alive");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            CommandOf(command).BuildCommand(), FenceSent, Control, FenceSent);
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task SendCommandAsync_ShouldReturnTheReplyAndRecordTheNotice_WhenTheChannelHangsUpDuringATypedTextCommand(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync("receivetext-hangup", version, ct);

        var reply = await replay.Channel.SendCommandAsync(new ReceiveTextCommand { Timeout = 5000 }, ct);

        reply.RawLine.Should().Be("200 result=-1", "the HANGUP line after the reply is a notice, not reply text");
        replay.Channel.HangupNoticeReceived.Should().BeTrue();
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task SendCommandAsync_ShouldReadMinusOneAndTheFence_WhenNoTextArrivesForATypedTextCommand(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync("receivetext-nothing-sent", version, ct);

        var reply = await replay.Channel.SendCommandAsync(new ReceiveTextCommand { Timeout = 1000 }, ct);

        reply.ResultAsInt.Should().Be(-1);
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("RECEIVE TEXT 1000", FenceSent);
    }

    [Fact(Timeout = 30_000)]
    public async Task SendCommandAsync_ShouldThrowAndLeaveTheChannelOutOfStep_WhenTheStreamEndsBeforeATypedSpeechCommandsEcho()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1 (speech) endpos=0\ng1\n", ct);

        var send = async () => await replay.Channel.SendCommandAsync(CommandOf("SPEECH RECOGNIZE"), ct);

        await send.Should().ThrowExactlyAsync<AgiException>();
        await ShouldBeOutOfStepAsync(replay.Channel, ct);
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("SPEECH RECOGNIZE \"beep\" 3", FenceSent);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("SPEECH RECOGNIZE", "200 result=1 (timeout) endpos=0")]
    [InlineData("GET DATA", "200 result=1 (timeout)")]
    public async Task SendCommandAsync_ShouldThrowHangup_WhenTheStreamEndsAfterATypedCommandsReplyAndANotice(string command, string reply)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"{reply}\nHANGUP\n", ct);

        var send = async () => await replay.Channel.SendCommandAsync(CommandOf(command), ct);

        await send.Should().ThrowExactlyAsync<AgiHangupException>("the reply is whole by its own command's form, and the notice followed it");
        replay.Channel.HangupNoticeReceived.Should().BeTrue();
        await ShouldBeOutOfStepAsync(replay.Channel, ct);
    }

    /// <summary>A digits reply is one line, whatever its last line ends in: a value reply of the same lines would be whole.</summary>
    [Fact(Timeout = 30_000)]
    public async Task SendCommandAsync_ShouldNotReadTheLastLineAsANotice_WhenTheStreamEndsAfterATypedDigitsCommandsSplitReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1 (timeout)\n2 (timeout)\nHANGUP\n", ct);

        var send = async () => await replay.Channel.SendCommandAsync(CommandOf("GET DATA"), ct);

        await send.Should().ThrowExactlyAsync<AgiException>("the reply is not one line, so it was not read whole");
        replay.Channel.HangupNoticeReceived.Should().BeFalse();
        await ShouldBeOutOfStepAsync(replay.Channel, ct);
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(FencedCommands))]
    public async Task SendCommandAsync_ShouldLeaveTheChannelOutOfStep_WhenATypedCommandIsCancelledWhileWaitingForItsReply(string command)
    {
        var ct = TestContext.Current.CancellationToken;
        var sentAfter = await CommandAfterACancelBeforeTheReplyAsync((channel, token) => channel.SendCommandAsync(CommandOf(command), token).AsTask(), ct);

        sentAfter.Should().BeNull("no fence, and nothing after it");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("SPEECH RECOGNIZE", "a speech read")]
    [InlineData("RECEIVE TEXT", "a text read")]
    [InlineData("GET DATA", "a digits read")]
    public async Task SendCommandAsync_ShouldNameTheReadThatStoppedTheChannel_WhenCalledAfterItWasCancelled(string command, string name)
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var sending = peer.Channel.SendCommandAsync(CommandOf(command), cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        await cts.CancelAsync();
        var cancelled = async () => await sending;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        var next = async () => await peer.Channel.SendCommandAsync("NOOP", ct).AsTask().WaitAsync(Limit, ct);

        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage($"*out of step*{name} was cancelled*");
    }

    /// <summary>A control: a refusal is answered without a fence, before and after.</summary>
    [Theory(Timeout = 30_000)]
    [MemberData(nameof(FencedCommands))]
    public async Task SendCommandAsync_ShouldSendNoFence_WhenAsteriskRefusesATypedCommand(string command)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("510 Invalid or unknown command\n", ct);

        var reply = await replay.Channel.SendCommandAsync(CommandOf(command), ct);

        reply.StatusCode.Should().Be(510);
        (await replay.SentCommandsAsync()).Should().Equal(CommandOf(command).BuildCommand());
    }

    /// <summary>A control: the value reads' command classes are not fenced through the typed overload.</summary>
    [Fact(Timeout = 30_000)]
    public async Task SendCommandAsync_ShouldSendNoFence_WhenTheTypedCommandIsAnother()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1 (abc)\n", ct);

        var reply = await replay.Channel.SendCommandAsync(new GetVariableCommand { Variable = "V" }, ct);

        reply.RawLine.Should().Be("200 result=1 (abc)");
        (await replay.SentCommandsAsync()).Should().Equal("GET VARIABLE \"V\"");
    }

    // ── The log ─────────────────────────────────────────────────────────────────────────────────────

    [Theory(Timeout = 30_000)]
    [InlineData("GET DATA", "200 result=73 (timeout)", "73")]
    [InlineData("RECEIVE TEXT", "200 result=1 (zeta)", "zeta")]
    [InlineData("SPEECH RECOGNIZE", "200 result=1 (speech) endpos=0 results=1 score0=900 text0=\"zeta\" grammar0=g1", "zeta")]
    public async Task SendCommandAsync_ShouldLogTheCommandAndTheStatusOnly_WhenATypedCommandIsAnswered(string command, string reply, string text)
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new KeepingLogger();
        var peer = new LivePeer(logger);

        var send = peer.Channel.SendCommandAsync(CommandOf(command), ct).AsTask();
        await AnswerWithTheEchoAsync(peer, reply, ct);
        await send;

        logger.RepliesTo(CommandOf(command).BuildCommand()).Should().ContainSingle();
        logger.Entries.Should().NotContain(e => e.Contains(text, StringComparison.Ordinal), "the log names the command and the status, not the reply");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetDataAsync_ShouldLogTheCommandAndTheStatusOnly_WhenAsteriskRepliesWithDigits()
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new KeepingLogger();
        var peer = new LivePeer(logger);

        var read = peer.Channel.GetDataAsync("beep", cancellationToken: ct).AsTask();
        await AnswerWithTheEchoAsync(peer, "200 result=73 (timeout)", ct);
        await read;

        logger.RepliesTo("GET DATA \"beep\"").Should().ContainSingle();
        logger.Entries.Should().NotContain(e => e.Contains("73", StringComparison.Ordinal), "the log names the command and the status, not the reply");
    }

    /// <summary>A control: the log of a command that is not one of the three is unchanged.</summary>
    [Fact(Timeout = 30_000)]
    public async Task SendCommandAsync_ShouldKeepTheReplyInTheLog_WhenTheTypedCommandIsAnother()
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new KeepingLogger();
        var peer = new LivePeer(logger);

        var send = peer.Channel.SendCommandAsync(new GetVariableCommand { Variable = "V" }, ct).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (abc)\n", ct);
        await send;

        logger.Entries.Should().ContainSingle(e => e.Contains("raw=200 result=1 (abc)", StringComparison.Ordinal));
    }

    // ── The free-text overload: controls, green before and after ────────────────────────────────────

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task SendCommandAsync_ShouldReadASplitReplyAsTwo_WhenTheSpeechCommandIsFreeText(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync("speech-text-line-feed", version, ct);

        var first = await replay.Channel.SendCommandAsync("SPEECH RECOGNIZE \"beep\" 3", ct);
        var second = await replay.Channel.SendCommandAsync("NOOP", ct);

        (first.RawLine, second.RawLine).Should().Be((SpeechStart + "text0=\"a", "b\" grammar0=g1"));
        (await replay.SentCommandsAsync()).Should().Equal("SPEECH RECOGNIZE \"beep\" 3", "NOOP");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task SendCommandAsync_ShouldThrowAndStopTheChannel_WhenAFreeTextCommandsTextIsSplit(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync("receivetext-line-feed", version, ct);

        var send = async () => await replay.Channel.SendCommandAsync("RECEIVE TEXT 3000", ct);

        await send.Should().ThrowExactlyAsync<AgiException>().WithMessage("*does not end on its line*");
        await ShouldBeOutOfStepAsync(replay.Channel, ct);
    }

    /// <summary>A control: a command read without the fence keeps its cancel; the next command is sent and reads the next reply.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData("SPEECH RECOGNIZE \"beep\" 3")]
    [InlineData("RECEIVE TEXT 3000")]
    [InlineData("GET DATA \"beep\" 3000 4")]
    [InlineData(null)] // a GetVariableCommand through the typed overload
    public async Task SendCommandAsync_ShouldSendTheNextCommand_WhenAnUnfencedCommandIsCancelledWhileWaitingForItsReply(string? freeText)
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var sending = freeText is null
            ? peer.Channel.SendCommandAsync(new GetVariableCommand { Variable = "V" }, cts.Token).AsTask()
            : peer.Channel.SendCommandAsync(freeText, cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        await cts.CancelAsync();
        var cancelled = async () => await sending;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        var next = peer.Channel.SendCommandAsync("NOOP", ct).AsTask();
        (await peer.CommandWithinAsync(Limit, ct)).Should().Be("NOOP", "no fence was owed and none is sent");
        await peer.SendAsync("200 result=7\n", ct);

        (await next).Result.Should().Be("7", "the next command reads the next reply, whichever command it answers");
    }

    [Fact(Timeout = 30_000)]
    public async Task SendCommandAsync_ShouldGiveTheWaitingCallerItsTurn_WhenAnUnfencedCommandIsCancelledWhileWaitingForItsReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var first = peer.Channel.SendCommandAsync("RECEIVE TEXT 3000", cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        var waiting = peer.Channel.SendCommandAsync("NOOP", ct).AsTask();
        (await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(100), ct)).Should().BeNull("the second caller waits its turn");
        await cts.CancelAsync();
        var cancelled = async () => await first;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        (await peer.CommandWithinAsync(Limit, ct)).Should().Be("NOOP");
        await peer.SendAsync("200 result=7\n", ct);
        (await waiting).Result.Should().Be("7");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────

    internal static async Task<string> ShouldSendTheFenceAsync(LivePeer peer, CancellationToken ct)
    {
        var command = await peer.CommandWithinAsync(Limit, ct) ?? "<no command>";
        return AgiExecCapture.FenceTextOf(command)
            ?? throw new Xunit.Sdk.XunitException($"The fence must follow the first line of the reply, but the channel sent: {command}");
    }

    /// <summary>Answers the channel's next command with <paramref name="reply"/>, then its fence with the echo.</summary>
    internal static async Task AnswerWithTheEchoAsync(LivePeer peer, string reply, CancellationToken ct)
    {
        await peer.NextCommandAsync(ct);
        await peer.SendAsync(reply + "\n", ct);
        var fence = await ShouldSendTheFenceAsync(peer, ct);
        await peer.SendAsync($"200 result=1 ({fence})\n", ct);
    }

    internal static async Task ShouldBeOutOfStepAsync(AgiChannel channel, CancellationToken ct)
    {
        var next = async () => await channel.GetVariableAsync("CELLMARK", ct).AsTask().WaitAsync(Limit, ct);
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
    }

    /// <summary>
    /// A cancel once the command was handed over: the reply is still owed, so the channel refuses every later call. Returns
    /// the command the peer received after it, or <see langword="null"/> when none came.
    /// </summary>
    internal static async Task<string?> CommandAfterACancelBeforeTheReplyAsync(Func<AgiChannel, CancellationToken, Task> send, CancellationToken ct)
    {
        var peer = new LivePeer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var sending = send(peer.Channel, cts.Token);
        await peer.NextCommandAsync(ct);
        await cts.CancelAsync();
        var cancelled = async () => await sending;

        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        await ShouldBeOutOfStepAsync(peer.Channel, ct);
        return await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(100), ct);
    }

    /// <summary>A logger that keeps the text of each entry, followed by its structured values.</summary>
    internal sealed class KeepingLogger : ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();

        public IReadOnlyCollection<string> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join('\n', pairs.Select(p => $"{p.Key}={p.Value}")) : "";
            _entries.Enqueue($"{formatter(state, exception)}\n{values}");
        }

        /// <summary>The entries that name <paramref name="command"/> and the status <c>200</c>.</summary>
        public IEnumerable<string> RepliesTo(string command) =>
            Entries.Where(e => e.Contains(command, StringComparison.Ordinal) && e.Contains("200", StringComparison.Ordinal));
    }
}
