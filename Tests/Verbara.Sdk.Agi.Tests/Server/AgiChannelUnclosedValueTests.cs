using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// What <see cref="AgiChannel"/> does with a reply whose value in parentheses does not end on its line. Asterisk does not
/// escape a line feed in a value, so <c>a</c> LF <c>b</c> arrives as <c>200 result=1 (a</c> and <c>b)</c>: the first line
/// opens the value and never closes it, and the rest of the value is still on the connection, ahead of the reply to the
/// next command. Replayed from the replies a real Asterisk sent (Recordings/agi-exec-reply/README.md). A raw
/// <see cref="AgiChannel.SendCommandAsync(string, CancellationToken)"/> reads one line per reply and refuses such a reply;
/// the value reads send a fence after the command and read every line up to its echo, so they return the value whole.
/// </summary>
public sealed class AgiChannelUnclosedValueTests
{
    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    /// <summary>The captures whose first reply line opens a value and never closes it.</summary>
    public static TheoryData<string, string> UnclosedKindsByVersion()
    {
        var data = new TheoryData<string, string>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("line-feed", version);
            data.Add("carriage-return-line-feed", version);
            data.Add("line-feed-then-reply-line", version);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UnclosedKindsByVersion))]
    public async Task SendCommandAsync_ShouldThrowAgiExceptionSayingTheValueDidNotEnd_WhenALineFeedSplitsTheValue(
        string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync(kind, version, ct);

        var act = async () => await replay.Channel.SendCommandAsync("GET VARIABLE \"V\"", ct);

        var thrown = await act.Should().ThrowExactlyAsync<AgiException>();
        thrown.Which.Message.Should()
            .Contain("does not end on its line", "the value holds a line feed, so its reply line never closes")
            .And.Contain("200 result=1 (a", "the message carries the reply line as Asterisk sent it")
            .And.Contain("out of step");
    }

    /// <summary>The same captures, each with the value the dialplan set.</summary>
    public static TheoryData<string, string, string> UnclosedValuesByVersion()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("line-feed", version, "a\nb");
            data.Add("carriage-return-line-feed", version, "a\r\nb");
            data.Add("line-feed-then-reply-line", version, "a\n200 result=1 (x)");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UnclosedValuesByVersion))]
    public async Task GetVariableAsync_ShouldReturnTheValueWhole_WhenALineFeedSplitsTheValue(string kind, string version, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync(kind, version, ct);

        var value = await replay.Channel.GetVariableAsync("V", ct);

        value.Should().Be(expected, "every line before the fence's echo is the value");
        replay.Channel.HangupNoticeReceived.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task SendCommandAsync_ShouldThrowInsteadOfReturningACutValue_WhenAGetFullVariableReplyDoesNotClose(string version)
    {
        // GET FULL VARIABLE of the same value got the same bytes in every session.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("line-feed", version, ct);

        var act = async () => await replay.Channel.SendCommandAsync(new GetFullVariableCommand { Variable = "${V_NL}" }, ct);

        var thrown = await act.Should().ThrowExactlyAsync<AgiException>("a reply whose value is cut at its line feed is not returned");
        thrown.Which.Message.Should().Contain("GET FULL VARIABLE \"${V_NL}\"").And.Contain("does not end on its line");
    }

    [Theory]
    [MemberData(nameof(UnclosedKindsByVersion))]
    public async Task GetVariableAsync_ShouldRefuseWithoutSendingAnything_WhenAnEarlierRawReplysValueDidNotEndOnItsLine(
        string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync(kind, version, ct);
        var first = async () => await replay.Channel.SendCommandAsync("GET VARIABLE \"V\"", ct);
        await first.Should().ThrowExactlyAsync<AgiException>();

        var next = async () => await replay.Channel.GetVariableAsync("MARK", ct);

        var thrown = await next.Should().ThrowExactlyAsync<AgiException>(
            "the rest of the value is still on the connection and would be read as this command's reply");
        thrown.Which.Message.Should().Contain("out of step").And.Contain("200 result=1 (a");
        (await replay.SentCommandsAsync()).Should().Equal(["GET VARIABLE \"V\""], "nothing is sent once the channel is out of step");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnALineThatLooksLikeAReplyAsValueText_WhenItFollowsALineFeed(string version)
    {
        // The value a LF 200 result=1 (x) arrives as 200 result=1 (a, then 200 result=1 (x)): read one line per
        // reply, the second would be taken as the next command's reply; read up to the fence, it is value text.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("line-feed-then-reply-line", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_FORGE1", ct);
        var next = await replay.Channel.GetVariableAsync("MARK", ct);

        value.Should().Be("a\n200 result=1 (x)");
        next.Should().Be("alive", "the next read gets its own reply, not the line inside the value");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnBothLines_WhenTheTextBeforeTheLineFeedEndsInAParenthesis(string version)
    {
        // The value a) LF 200 result=1 (x arrives as two lines that are each a well-formed reply, 200 result=1 (a) and
        // 200 result=1 (x). No rule over one line tells the second from the next command's reply; the fence's echo does.
        // The capture's lines, with the echo after the value's second line, where the captures with a fence show it for
        // the same shape (fence-getvar-forge-*).
        var ct = TestContext.Current.CancellationToken;
        var lines = (await AgiExecCapture.GetVariableReplyLinesAsync("parenthesis-line-feed-then-reply-line", version, ct));
        var f = AgiExecCapture.Fence;
        var replay = await AgiExecCapture.OverRepliesAsync($"{lines[0]}\n{lines[1]}\n{f}\n{lines[2]}\n{f}\n", ct);

        var value = await replay.Channel.GetVariableAsync("V_FORGE2", ct);
        var next = await replay.Channel.GetVariableAsync("MARK", ct);

        value.Should().Be("a)\n200 result=1 (x");
        next.Should().Be("alive", "the value's second line is value text, not the reply to the next command");
    }

    [Fact]
    public async Task GetVariableAsync_ShouldReturnACarriageReturnInsideTheValue_WhenNoLineFeedFollowsIt()
    {
        // Written for the test from the measured shape: a CR on its own is not a line break, so a CR b arrives as one
        // line, 200 result=1 (a CR b), and is read whole.
        var ct = TestContext.Current.CancellationToken;
        var f = AgiExecCapture.Fence;
        var replay = await AgiExecCapture.OverRepliesAsync($"200 result=1 (a\rb)\n{f}\n200 result=1 (alive)\n{f}\n", ct);

        var value = await replay.Channel.GetVariableAsync("V_CR", ct);
        var next = await replay.Channel.GetVariableAsync("MARK", ct);

        value.Should().Be("a\rb");
        next.Should().Be("alive");
    }

    [Fact]
    public async Task SendCommandAsync_ShouldRefuseEveryLaterCommandOfEitherForm_WhenAnEarlierValueDidNotEndOnItsLine()
    {
        // Written for the test from the measured shape: the refusal holds for every command and both overloads.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1 (a\nb)\n200 result=1 (alive)\n", ct);
        var channel = replay.Channel;
        var first = async () => await channel.SendCommandAsync("GET VARIABLE V", ct);
        await first.Should().ThrowExactlyAsync<AgiException>();

        var raw = async () => await channel.SendCommandAsync("NOOP", ct);
        var typed = async () => await channel.SendCommandAsync(new NoopCommand(), ct);
        var answer = async () => await channel.AnswerAsync(ct);

        (await raw.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain("out of step");
        (await typed.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain("out of step");
        (await answer.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain("out of step");
        (await replay.SentCommandsAsync()).Should().Equal(["GET VARIABLE V"]);
    }

    [Fact]
    public async Task SendCommandAsync_ShouldRefuseBeforeBuildingTheCommand_WhenAnEarlierValueDidNotEndOnItsLine()
    {
        // A caller's command whose builder throws must still get the out-of-step refusal, not the builder's exception.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1 (a\nb)\n200 result=1 (alive)\n", ct);
        var channel = replay.Channel;
        var first = async () => await channel.SendCommandAsync("GET VARIABLE V", ct);
        await first.Should().ThrowExactlyAsync<AgiException>();

        var command = new ThrowingBuildCommand();
        var typed = async () => await channel.SendCommandAsync(command, ct);

        (await typed.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain("out of step");
        command.Builds.Should().Be(0, "a stopped channel refuses before it asks the command for its text");
        (await replay.SentCommandsAsync()).Should().Equal(["GET VARIABLE V"]);
    }

    [Fact(Timeout = 30_000)]
    public async Task GetDataAsync_ShouldThrowAgiException_WhenItsParenthesisedFieldDoesNotClose()
    {
        // Written for the test, not captured: a fenced read reads to the echo, so a cut GET DATA reply is refused as one
        // that carries no digits, and leaves nothing on the connection for the next command.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=12 (timeout\n{AgiExecCapture.Fence}\n200 result=1 (alive)\n{AgiExecCapture.Fence}\n", ct);

        var act = async () => await replay.Channel.GetDataAsync("beep", cancellationToken: ct);

        (await act.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain("carries no digits");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive", "the channel is in step");
    }

    /// <summary>
    /// Reply lines Asterisk sends whose parentheses close on the line, or that carry no value form: each is returned as
    /// it is, and the channel stays in step.
    /// </summary>
    public static TheoryData<string> ClosedOrValuelessReplies() => new(
        "200 result=1 (a)b)",
        "200 result=1 ()",
        "200 result=0",
        "200 result=1 (timeout) endpos=5",
        "200 result=0 Gosub complete (abnormal exit)",
        "200 result=-1 Gosub label not found",
        "200 result=1 x (y",
        "510 Invalid or unknown command (x");

    [Theory]
    [MemberData(nameof(ClosedOrValuelessReplies))]
    public async Task SendCommandAsync_ShouldReturnTheReplyAndStayInStep_WhenTheReplyCarriesNoUnclosedValue(string line)
    {
        var ct = TestContext.Current.CancellationToken;
        var channel = (await AgiExecCapture.OverRepliesAsync($"{line}\n200 result=1 (alive)\n{AgiExecCapture.Fence}\n", ct)).Channel;

        var reply = await channel.SendCommandAsync("ANY", ct);
        var next = await channel.GetVariableAsync("MARK", ct);

        reply.RawLine.Should().Be(line);
        next.Should().Be("alive");
    }

    [Fact]
    public async Task SendCommandAsync_ShouldReadAUsageBlockAsUsual_WhenALineInsideItHoldsAnOpenParenthesis()
    {
        // Written for the test: a line inside a 520 block is text, never a value reply.
        var ct = TestContext.Current.CancellationToken;
        var channel = (await AgiExecCapture.OverRepliesAsync(
            $"520-Invalid command syntax.  Proper usage follows:\nExample (unclosed\n520 End of proper usage.\n200 result=1 (alive)\n{AgiExecCapture.Fence}\n", ct)).Channel;

        var reply = await channel.SendCommandAsync("ANY", ct);
        var next = await channel.GetVariableAsync("MARK", ct);

        reply.StatusCode.Should().Be(520);
        next.Should().Be("alive");
    }

    private sealed class ThrowingBuildCommand : AgiCommandBase
    {
        public int Builds { get; private set; }

        public override string BuildCommand()
        {
            Builds++;
            throw new InvalidOperationException("the builder ran");
        }
    }
}
