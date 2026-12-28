using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// The <see cref="AgiChannel"/> methods that send a caller's text send it in double quotes, with every <c>\</c>
/// written as <c>\\</c> and every <c>"</c> as <c>\"</c>. Asterisk 22.12.0, 23.6.0 and 24.0.0 read the variable named
/// <c>G V"x\y</c>, and played the file whose name holds a space or a quote, when sent in this form; unquoted, each got a
/// usage-error block (<c>GET DATA</c>: a file that does not exist). <c>EXEC</c> sends the application and the whole
/// argument string the same way, each as one argument: unquoted, a space cut the argument string and <c>"</c> and
/// <c>\</c> were dropped.
/// </summary>
public sealed class AgiChannelQuotingTests
{
    [Theory]
    [InlineData("CALLERID", "GET VARIABLE \"CALLERID\"")]
    [InlineData("G V\"x\\y", "GET VARIABLE \"G V\\\"x\\\\y\"")]
    [InlineData("VSDK W Q", "GET VARIABLE \"VSDK W Q\"")]
    [InlineData("ñandú", "GET VARIABLE \"ñandú\"")]
    public async Task GetVariableAsync_ShouldSendTheNameQuotedAndEscaped_WhenTheNameHoldsASpaceAQuoteOrABackslash(
        string name, string expected)
    {
        var replay = await Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.OverRepliesAsync(
            $"200 result=1 (gv)\n{Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.Fence}\n", TestContext.Current.CancellationToken);

        (await replay.Channel.GetVariableAsync(name, TestContext.Current.CancellationToken)).Should().Be("gv");

        var sent = await replay.SentCommandsAsync();
        sent.Should().HaveCount(2);
        Encoding.UTF8.GetBytes(sent[0] + "\n").Should().Equal(Encoding.UTF8.GetBytes(expected + "\n"));
        Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.FenceTextOf(sent[1]).Should().NotBeNull("the fence follows the read");
    }

    [Theory]
    [InlineData("welcome", "", "STREAM FILE \"welcome\" \"\"")]
    [InlineData("welcome", "0123456789#*", "STREAM FILE \"welcome\" \"0123456789#*\"")]
    [InlineData("/var/lib/asterisk/sounds/vsdk tone", "", "STREAM FILE \"/var/lib/asterisk/sounds/vsdk tone\" \"\"")]
    [InlineData("/var/lib/asterisk/sounds/vsdk\"q", "", "STREAM FILE \"/var/lib/asterisk/sounds/vsdk\\\"q\" \"\"")]
    [InlineData("a\\b", "\"#", "STREAM FILE \"a\\\\b\" \"\\\"#\"")]
    public async Task StreamFileAsync_ShouldSendTheFileAndEscapeDigitsQuotedAndEscaped_WhenTheyHoldASpaceAQuoteOrABackslash(
        string file, string escapeDigits, string expected)
    {
        var (channel, cmdPipe, replyWriter) = CreateChannel();
        await replyWriter.WriteAsync(Encoding.UTF8.GetBytes("200 result=0 endpos=800\n"), TestContext.Current.CancellationToken);

        await channel.StreamFileAsync(file, escapeDigits, TestContext.Current.CancellationToken);

        (await ReadSentBytes(cmdPipe)).Should().Equal(Encoding.UTF8.GetBytes(expected + "\n"));
    }

    [Theory]
    [InlineData("enter-pin", 0, 0, "GET DATA \"enter-pin\"")]
    [InlineData("enter-pin", 5000, 0, "GET DATA \"enter-pin\" 5000")]
    [InlineData("/var/lib/asterisk/sounds/vsdk tone", 300, 1, "GET DATA \"/var/lib/asterisk/sounds/vsdk tone\" 300 1")]
    [InlineData("/var/lib/asterisk/sounds/vsdk\"q", 300, 1, "GET DATA \"/var/lib/asterisk/sounds/vsdk\\\"q\" 300 1")]
    public async Task GetDataAsync_ShouldSendTheFileQuotedAndEscaped_WhenTheFileHoldsASpaceOrAQuote(
        string file, int timeout, int maxDigits, string expected)
    {
        var replay = await Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.OverRepliesAsync(
            $"200 result= (timeout)\n{Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.Fence}\n", TestContext.Current.CancellationToken);

        await replay.Channel.GetDataAsync(file, timeout, maxDigits, TestContext.Current.CancellationToken);

        Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.MaskFences(await replay.SentCommandsAsync())
            .Should().Equal(expected, "GET FULL VARIABLE \"<N>\"");
    }

    [Theory]
    [InlineData("Set", "X=a b", "EXEC \"Set\" \"X=a b\"")]
    [InlineData("Set", "XB=a b,c", "EXEC \"Set\" \"XB=a b,c\"")]
    [InlineData("Set", "XD=a\"b", "EXEC \"Set\" \"XD=a\\\"b\"")]
    [InlineData("Set", @"XE=a\b", "EXEC \"Set\" \"XE=a\\\\b\"")]
    [InlineData("Set", @"X=a\", "EXEC \"Set\" \"X=a\\\\\"")]
    [InlineData("Set", "\"XB=a b,c\"", "EXEC \"Set\" \"\\\"XB=a b,c\\\"\"")]
    [InlineData("MSet", "A=a b,B=\"c,d\",C=e\\,f", "EXEC \"MSet\" \"A=a b,B=\\\"c,d\\\",C=e\\\\,f\"")]
    [InlineData("Set X=1", "Y=2", "EXEC \"Set X=1\" \"Y=2\"")]
    [InlineData("Playback", "", "EXEC \"Playback\"")]
    [InlineData("Playback", null, "EXEC \"Playback\"")]
    [InlineData("", "", "EXEC \"\"")]
    public async Task ExecAsync_ShouldSendTheApplicationAndArgumentStringQuotedAndEscaped_WhenTheyHoldASpaceAQuoteOrABackslash(
        string application, string? args, string expected)
    {
        var (channel, cmdPipe, replyWriter) = CreateChannel();
        await replyWriter.WriteAsync(Encoding.UTF8.GetBytes("200 result=0\n"), TestContext.Current.CancellationToken);

        await channel.ExecAsync(application, args!, TestContext.Current.CancellationToken);

        (await ReadSentBytes(cmdPipe)).Should().Equal(Encoding.UTF8.GetBytes(expected + "\n"));
    }

    private static (AgiChannel Channel, Pipe CmdPipe, PipeWriter ReplyWriter) CreateChannel()
    {
        var cmdPipe = new Pipe();
        var replyPipe = new Pipe();
        var channel = new AgiChannel(new FastAgiWriter(cmdPipe.Writer), new FastAgiReader(replyPipe.Reader));
        return (channel, cmdPipe, replyPipe.Writer);
    }

    private static async Task<byte[]> ReadSentBytes(Pipe cmdPipe)
    {
        await cmdPipe.Writer.CompleteAsync();
        var readResult = await cmdPipe.Reader.ReadAsync();
        return readResult.Buffer.ToArray();
    }
}
