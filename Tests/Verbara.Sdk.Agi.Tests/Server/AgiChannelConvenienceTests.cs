using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Server;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

public class AgiChannelConvenienceTests
{
    private static (AgiChannel Channel, Pipe CmdPipe, PipeWriter ReplyWriter) CreateChannel()
    {
        var cmdPipe = new Pipe();
        var replyPipe = new Pipe();
        var writer = new FastAgiWriter(cmdPipe.Writer);
        var reader = new FastAgiReader(replyPipe.Reader);
        var channel = new AgiChannel(writer, reader);
        return (channel, cmdPipe, replyPipe.Writer);
    }

    private static async Task WriteReply(PipeWriter writer, string reply)
    {
        await writer.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"));
        await writer.CompleteAsync();
    }

    private static async Task<string> ReadSentCommand(Pipe cmdPipe)
    {
        await cmdPipe.Writer.CompleteAsync();
        var readResult = await cmdPipe.Reader.ReadAsync();
        return Encoding.UTF8.GetString(readResult.Buffer).TrimEnd('\n');
    }

    // ── AnswerAsync ──────────────────────────────────────────────────

    [Fact]
    public async Task AnswerAsync_ShouldComplete_WhenReplyIsSuccess()
    {
        var (channel, cmdPipe, replyWriter) = CreateChannel();
        await WriteReply(replyWriter, "200 result=0");

        await channel.AnswerAsync(TestContext.Current.CancellationToken);

        var sent = await ReadSentCommand(cmdPipe);
        sent.Should().Be("ANSWER");
    }

    [Fact]
    public async Task AnswerAsync_ShouldThrowAgiException_WhenReplyIsFailure()
    {
        var (channel, _, replyWriter) = CreateChannel();
        await WriteReply(replyWriter, "510 Invalid command");

        var act = async () => await channel.AnswerAsync();

        await act.Should().ThrowAsync<AgiException>()
            .WithMessage("ANSWER failed*");
    }

    // ── HangupAsync ─────────────────────────────────────────────────

    [Fact]
    public async Task HangupAsync_ShouldSendHangupCommand()
    {
        var (channel, cmdPipe, replyWriter) = CreateChannel();
        await WriteReply(replyWriter, "200 result=1");

        await channel.HangupAsync(TestContext.Current.CancellationToken);

        var sent = await ReadSentCommand(cmdPipe);
        sent.Should().Be("HANGUP");
    }

    // ── GetVariableAsync ────────────────────────────────────────────

    [Fact]
    public async Task GetVariableAsync_ShouldReturnExtra_WhenPresent()
    {
        var replay = await Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.OverRepliesAsync(
            $"200 result=1 (myValue)\n{Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.Fence}\n", TestContext.Current.CancellationToken);

        var result = await replay.Channel.GetVariableAsync("MY_VAR", TestContext.Current.CancellationToken);

        result.Should().Be("myValue");
    }

    [Fact]
    public async Task GetVariableAsync_ShouldSendCorrectCommand()
    {
        var replay = await Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.OverRepliesAsync(
            $"200 result=0\n{Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.Fence}\n", TestContext.Current.CancellationToken);

        await replay.Channel.GetVariableAsync("CALLERID", TestContext.Current.CancellationToken);

        Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.MaskFences(await replay.SentCommandsAsync())
            .Should().Equal("GET VARIABLE \"CALLERID\"", "GET FULL VARIABLE \"<N>\"");
    }

    // ── SetVariableAsync ────────────────────────────────────────────

    [Fact]
    public async Task SetVariableAsync_ShouldSendTheNameAndValueQuoted()
    {
        var (channel, cmdPipe, replyWriter) = CreateChannel();
        await WriteReply(replyWriter, "200 result=1");

        await channel.SetVariableAsync("MY_VAR", "hello world", TestContext.Current.CancellationToken);

        var sent = await ReadSentCommand(cmdPipe);
        sent.Should().Be("SET VARIABLE \"MY_VAR\" \"hello world\"");
    }

    // ── StreamFileAsync ─────────────────────────────────────────────

    [Fact]
    public async Task StreamFileAsync_ShouldSendEmptyEscapeDigits_WhenNoneProvided()
    {
        var (channel, cmdPipe, replyWriter) = CreateChannel();
        await WriteReply(replyWriter, "200 result=0");

        await channel.StreamFileAsync("welcome", cancellationToken: TestContext.Current.CancellationToken);

        var sent = await ReadSentCommand(cmdPipe);
        sent.Should().Be("STREAM FILE \"welcome\" \"\"");
    }

    [Fact]
    public async Task StreamFileAsync_ShouldSendEscapeDigits_WhenProvided()
    {
        var (channel, cmdPipe, replyWriter) = CreateChannel();
        await WriteReply(replyWriter, "200 result=0");

        await channel.StreamFileAsync("welcome", "0123456789#*", TestContext.Current.CancellationToken);

        var sent = await ReadSentCommand(cmdPipe);
        sent.Should().Be("STREAM FILE \"welcome\" \"0123456789#*\"");
    }

    [Fact]
    public async Task StreamFileAsync_ShouldReturnResultAsChar_WhenDigitPressed()
    {
        var (channel, _, replyWriter) = CreateChannel();
        // ASCII 53 = '5'
        await WriteReply(replyWriter, "200 result=53");

        var result = await channel.StreamFileAsync("welcome", "0123456789", TestContext.Current.CancellationToken);

        result.Should().Be('5');
    }

    [Fact]
    public async Task StreamFileAsync_ShouldReturnNullChar_WhenNoDigitPressed()
    {
        var (channel, _, replyWriter) = CreateChannel();
        await WriteReply(replyWriter, "200 result=0");

        var result = await channel.StreamFileAsync("welcome", cancellationToken: TestContext.Current.CancellationToken);

        result.Should().Be('\0', "result=0 means no key was pressed, not the digit 0 (result=48)");
    }

    // ── GetDataAsync ────────────────────────────────────────────────

    [Fact]
    public async Task GetDataAsync_ShouldSendFileOnly_WhenNoTimeoutOrMaxDigits()
    {
        var replay = await Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.OverRepliesAsync(
            $"200 result=12345\n{Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.Fence}\n", TestContext.Current.CancellationToken);

        var result = await replay.Channel.GetDataAsync("enter-pin", cancellationToken: TestContext.Current.CancellationToken);

        Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.MaskFences(await replay.SentCommandsAsync())
            .Should().Equal("GET DATA \"enter-pin\"", "GET FULL VARIABLE \"<N>\"");
        result.Should().Be(new AgiDigitsResult("12345", false));
    }

    [Fact]
    public async Task GetDataAsync_ShouldIncludeTimeout_WhenProvided()
    {
        var replay = await Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.OverRepliesAsync(
            $"200 result=999\n{Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.Fence}\n", TestContext.Current.CancellationToken);

        await replay.Channel.GetDataAsync("enter-pin", timeout: 5000, cancellationToken: TestContext.Current.CancellationToken);

        Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.MaskFences(await replay.SentCommandsAsync())
            .Should().Equal("GET DATA \"enter-pin\" 5000", "GET FULL VARIABLE \"<N>\"");
    }

    [Fact]
    public async Task GetDataAsync_ShouldIncludeTimeoutAndMaxDigits_WhenBothProvided()
    {
        var replay = await Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.OverRepliesAsync(
            $"200 result=42\n{Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.Fence}\n", TestContext.Current.CancellationToken);

        await replay.Channel.GetDataAsync("enter-pin", timeout: 3000, maxDigits: 4, cancellationToken: TestContext.Current.CancellationToken);

        Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.MaskFences(await replay.SentCommandsAsync())
            .Should().Equal("GET DATA \"enter-pin\" 3000 4", "GET FULL VARIABLE \"<N>\"");
    }

    // ── ExecAsync ───────────────────────────────────────────────────

    [Fact]
    public async Task ExecAsync_ShouldSendApplicationOnly_WhenArgsEmpty()
    {
        var (channel, cmdPipe, replyWriter) = CreateChannel();
        await WriteReply(replyWriter, "200 result=0");

        await channel.ExecAsync("Playback", cancellationToken: TestContext.Current.CancellationToken);

        var sent = await ReadSentCommand(cmdPipe);
        sent.Should().Be("EXEC \"Playback\"");
    }

    [Fact]
    public async Task ExecAsync_ShouldSendApplicationWithArgs_WhenProvided()
    {
        var (channel, cmdPipe, replyWriter) = CreateChannel();
        await WriteReply(replyWriter, "200 result=0");

        await channel.ExecAsync("Dial", "SIP/100,30,tT", TestContext.Current.CancellationToken);

        var sent = await ReadSentCommand(cmdPipe);
        sent.Should().Be("EXEC \"Dial\" \"SIP/100,30,tT\"");
    }

    // ── SendCommandAsync (null reply) ───────────────────────────────

    [Fact]
    public async Task SendCommandAsync_ShouldThrowAgiException_WhenConnectionClosed()
    {
        var (channel, _, replyWriter) = CreateChannel();
        // Complete without writing anything — simulates connection closed
        await replyWriter.CompleteAsync();

        var act = async () => await channel.SendCommandAsync("ANSWER");

        await act.Should().ThrowAsync<AgiException>()
            .WithMessage("*Connection closed*");
    }

    // ── Line breaks: rejected before the wire, and the channel stays usable ──

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task SendCommandAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenCommandPropertyContainsLineBreak(string lineBreak)
    {
        var cmdPipe = new Pipe();
        var replyPipe = new Pipe();
        var channel = new AgiChannel(new FastAgiWriter(cmdPipe.Writer), new FastAgiReader(replyPipe.Reader));

        // Were the command sent, the channel would wait for a reply that never comes: the token turns
        // that wait into a failure instead of a hang.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var act = async () => await channel.SendCommandAsync(
            new SayAlphaCommand { Text = "7qz9xw" + lineBreak + "3jkvb5", EscapeDigits = "#" }, cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.Message.Should().NotContain("7qz9xw").And.NotContain("3jkvb5");
        cmdPipe.Writer.UnflushedBytes.Should().Be(0, "no byte of a rejected command may reach the wire");

        await replyPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("200 result=0\n"), TestContext.Current.CancellationToken);
        var reply = await channel.SendCommandAsync(new SayAlphaCommand { Text = "abc", EscapeDigits = "#" }, cts.Token);

        reply.IsSuccess.Should().BeTrue("the channel must stay usable after a rejected command");
        (await ReadSentCommand(cmdPipe)).Should().Be("SAY ALPHA \"abc\" \"#\"");
        await replyPipe.Writer.CompleteAsync();
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task SetVariableAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenValueContainsLineBreak(string lineBreak)
    {
        var cmdPipe = new Pipe();
        var replyPipe = new Pipe();
        var channel = new AgiChannel(new FastAgiWriter(cmdPipe.Writer), new FastAgiReader(replyPipe.Reader));

        // Were the command sent, the channel would wait for a reply that never comes: the token turns
        // that wait into a failure instead of a hang.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var act = async () => await channel.SetVariableAsync("GREETING", "7qz9xw" + lineBreak + "3jkvb5", cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.Message.Should().NotContain("7qz9xw").And.NotContain("3jkvb5");
        cmdPipe.Writer.UnflushedBytes.Should().Be(0, "no byte of a rejected command may reach the wire");

        await replyPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("200 result=1\n"), TestContext.Current.CancellationToken);
        await channel.SetVariableAsync("GREETING", "hello", cts.Token);

        (await ReadSentCommand(cmdPipe)).Should().Be("SET VARIABLE \"GREETING\" \"hello\"");
        await replyPipe.Writer.CompleteAsync();
    }
}
