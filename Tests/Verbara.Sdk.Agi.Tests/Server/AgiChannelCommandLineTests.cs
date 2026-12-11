using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Server;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// Every command a channel sends goes through the writer, which refuses a line Asterisk would not read as one
/// command (longer than 8191 bytes with its line feed, or holding a NUL). The refusal reaches the caller of each
/// channel method as an <see cref="ArgumentException"/>, nothing is sent, no reply is awaited, and the channel
/// stays usable.
/// </summary>
public class AgiChannelCommandLineTests
{
    // Run fragments the message template does not contain: one in a message means it carries the command.
    private const string Head = "7qz9xw";
    private const string Tail = "3jkvb5";

    [Fact]
    public async Task SendCommandAsync_ShouldSendTheWholeLine_WhenRawCommandIs8191BytesWithItsLineFeed()
    {
        var (channel, cmdPipe, replyPipe) = CreateChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var command = "SAY ALPHA " + Head + new string('x', 8190 - 10 - Head.Length - Tail.Length) + Tail;

        await replyPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("200 result=0\n"), cts.Token);
        var reply = await channel.SendCommandAsync(command, cts.Token);

        reply.IsSuccess.Should().BeTrue();
        var sent = await ReadSentBytesAsync(cmdPipe);
        sent.Length.Should().Be(8191);
        sent.Should().Equal(Encoding.UTF8.GetBytes(command + "\n"));
    }

    [Fact]
    public async Task SendCommandAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenRawCommandIs8192BytesWithItsLineFeed()
    {
        var (channel, cmdPipe, replyPipe) = CreateChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var command = "SAY ALPHA " + Head + new string('x', 8191 - 10 - Head.Length - Tail.Length) + Tail;

        var act = async () => await channel.SendCommandAsync(command, cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameNoTextSendNothingAndStayUsableAsync(thrown, channel, cmdPipe, replyPipe, cts.Token);
    }

    [Fact]
    public async Task SendCommandAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenCommandPropertyMakesTheLineTooLong()
    {
        var (channel, cmdPipe, replyPipe) = CreateChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var text = Head + new string('x', 8192) + Tail;

        var act = async () => await channel.SendCommandAsync(new SayAlphaCommand { Text = text, EscapeDigits = "#" }, cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameNoTextSendNothingAndStayUsableAsync(thrown, channel, cmdPipe, replyPipe, cts.Token);
    }

    [Fact]
    public async Task SetVariableAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenValueContainsNul()
    {
        var (channel, cmdPipe, replyPipe) = CreateChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var act = async () => await channel.SetVariableAsync("GREETING", Head + "\0" + Tail, cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameNoTextSendNothingAndStayUsableAsync(thrown, channel, cmdPipe, replyPipe, cts.Token);
    }

    [Fact]
    public async Task SetVariableAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenValueMakesTheLineTooLong()
    {
        var (channel, cmdPipe, replyPipe) = CreateChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var act = async () => await channel.SetVariableAsync("GREETING", Head + new string('x', 8192) + Tail, cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameNoTextSendNothingAndStayUsableAsync(thrown, channel, cmdPipe, replyPipe, cts.Token);
    }

    // SET VARIABLE sends its value quoted, with every \ and " doubled, so the bound applies to the escaped bytes, not
    // to the value as given. Six \" pairs take 12 characters as given and 24 once escaped. Measured on Asterisk 22,
    // 23 and 24: a value that fits hand-quoted (8185 bytes with the LF) but crosses 8191 once escaped (8197 with the
    // name unquoted; 8199 here, where the name is quoted too) was cut inside the escape, stored without its last \",
    // and the rest ran as another command.
    private static readonly string SixEscapedQuotes = string.Concat(Enumerable.Repeat("\\\"", 6));

    private static string ValueWithSixEscapedQuotes(int plainChars) =>
        Head + new string('x', plainChars - Head.Length - Tail.Length) + Tail + SixEscapedQuotes;

    [Fact]
    public async Task SetVariableAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenValueFitsAsGivenButNotOnceEscaped()
    {
        var (channel, cmdPipe, replyPipe) = CreateChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var value = ValueWithSixEscapedQuotes(8153);
        Encoding.UTF8.GetByteCount("SET VARIABLE L4B \"" + value + "\"\n").Should().Be(8185, "the value fits as given");
        Encoding.UTF8.GetByteCount("SET VARIABLE \"L4B\" \"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"\n")
            .Should().Be(8199, "the escaped line crosses the bound");

        var act = async () => await channel.SetVariableAsync("L4B", value, cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameNoTextSendNothingAndStayUsableAsync(thrown, channel, cmdPipe, replyPipe, cts.Token);
    }

    [Fact]
    public async Task SendCommandAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenSetVariableCommandValueCrossesTheBoundOnceEscaped()
    {
        var (channel, cmdPipe, replyPipe) = CreateChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var command = new SetVariableCommand { Variable = "L4B", Value = ValueWithSixEscapedQuotes(8153) };

        var act = async () => await channel.SendCommandAsync(command, cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameNoTextSendNothingAndStayUsableAsync(thrown, channel, cmdPipe, replyPipe, cts.Token);
    }

    [Theory]
    [InlineData(8191, true)]
    [InlineData(8192, false)]
    public async Task SetVariableAsync_ShouldMeasureTheEscapedLine_WhenValueHoldsQuotesAndBackslashes(int escapedLineBytes, bool sent)
    {
        var (channel, cmdPipe, replyPipe) = CreateChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // SET VARIABLE "L4B" "<escaped>"\n is 22 bytes plus the escaped value; the six pairs add 24 bytes.
        var value = ValueWithSixEscapedQuotes(escapedLineBytes - 22 - 24);
        var line = "SET VARIABLE \"L4B\" \"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"\n";
        Encoding.UTF8.GetByteCount(line).Should().Be(escapedLineBytes);

        if (sent)
        {
            await replyPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("200 result=1\n"), cts.Token);
            await channel.SetVariableAsync("L4B", value, cts.Token);
            (await ReadSentBytesAsync(cmdPipe)).Should().Equal(Encoding.UTF8.GetBytes(line));
            return;
        }

        var act = async () => await channel.SetVariableAsync("L4B", value, cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameNoTextSendNothingAndStayUsableAsync(thrown, channel, cmdPipe, replyPipe, cts.Token);
    }

    [Fact]
    public async Task ExecAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenArgumentsContainNul()
    {
        var (channel, cmdPipe, replyPipe) = CreateChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var act = async () => await channel.ExecAsync("Set", "V=" + Head + "\0" + Tail, cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameNoTextSendNothingAndStayUsableAsync(thrown, channel, cmdPipe, replyPipe, cts.Token);
    }

    [Theory]
    [InlineData(8191, true)]
    [InlineData(8192, false)]
    public async Task ExecAsync_ShouldMeasureTheQuotedEscapedLine_WhenArgumentsHoldAQuoteAndABackslash(int escapedLineBytes, bool sent)
    {
        var (channel, cmdPipe, replyPipe) = CreateChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // EXEC "Set" "<escaped>"\n is 14 bytes plus the escaped arguments; the quote and the backslash add 2 bytes. The
        // same arguments sent unquoted would make a line 6 bytes shorter than the bound in both rows.
        var args = "V=" + Head + "\"\\" + new string('x', escapedLineBytes - 32) + Tail;
        var line = "EXEC \"Set\" \"" + args.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"\n";
        Encoding.UTF8.GetByteCount(line).Should().Be(escapedLineBytes);

        if (sent)
        {
            await replyPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("200 result=0\n"), cts.Token);
            await channel.ExecAsync("Set", args, cts.Token);
            (await ReadSentBytesAsync(cmdPipe)).Should().Equal(Encoding.UTF8.GetBytes(line));
            return;
        }

        var act = async () => await channel.ExecAsync("Set", args, cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameNoTextSendNothingAndStayUsableAsync(thrown, channel, cmdPipe, replyPipe, cts.Token);
    }

    // Were a refused command sent, the channel would wait for a reply that never comes: each test's token turns that
    // wait into a failure instead of a hang.
    private static async Task ShouldNameNoTextSendNothingAndStayUsableAsync(
        ArgumentException thrown, AgiChannel channel, Pipe cmdPipe, Pipe replyPipe, CancellationToken ct)
    {
        thrown.ParamName.Should().Be("command");
        thrown.Message.Should().NotContain(Head).And.NotContain(Tail);
        cmdPipe.Writer.UnflushedBytes.Should().Be(0, "no byte of a refused command may reach the wire");
        cmdPipe.Reader.TryRead(out _).Should().BeFalse("no byte of a refused command may become readable");

        await replyPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("200 result=0\n"), ct);
        await channel.AnswerAsync(ct);

        Encoding.UTF8.GetString(await ReadSentBytesAsync(cmdPipe)).Should().Be("ANSWER\n",
            "the channel must stay usable after a refused command, and send only the next one");
        await replyPipe.Writer.CompleteAsync();
    }

    private static (AgiChannel Channel, Pipe CmdPipe, Pipe ReplyPipe) CreateChannel()
    {
        var cmdPipe = new Pipe();
        var replyPipe = new Pipe();
        var channel = new AgiChannel(new FastAgiWriter(cmdPipe.Writer), new FastAgiReader(replyPipe.Reader));
        return (channel, cmdPipe, replyPipe);
    }

    private static async Task<byte[]> ReadSentBytesAsync(Pipe cmdPipe)
    {
        await cmdPipe.Writer.CompleteAsync();
        using var buffer = new MemoryStream();
        while (true)
        {
            var result = await cmdPipe.Reader.ReadAsync();
            foreach (var segment in result.Buffer)
                buffer.Write(segment.Span);
            cmdPipe.Reader.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
                return buffer.ToArray();
        }
    }
}
