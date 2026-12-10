using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// A command whose syntax Asterisk rejects gets a usage-error block: a <c>520-</c> line, the usage text, and the line
/// <c>520 End of proper usage.</c>. The block is one reply, so the next command reads its own reply. The captured cases
/// replay the sessions a real Asterisk sent (Recordings/agi-exec-reply/README.md); the rest are written for the test.
/// </summary>
public sealed class AgiChannelUsageErrorTests
{
    private const string FirstBlockLine = "520-Invalid command syntax.  Proper usage follows:";
    private const string LastBlockLine = "520 End of proper usage.";

    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    /// <summary>The two captures whose command after the block was <c>GET VARIABLE CELLMARK</c>, with the command rejected and the block's line count.</summary>
    public static TheoryData<string, string, string, int> CellmarkFollowsByVersion()
    {
        var data = new TheoryData<string, string, string, int>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("exec-without-application", version, "EXEC", 5);
            data.Add("set-variable-unquoted-space", version, "SET VARIABLE W4B a b", 3);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CellmarkFollowsByVersion))]
    public async Task SendCommandAsync_ShouldReturnTheWholeBlockAsOne520Reply_WhenAsteriskRejectsTheSyntax(
        string kind, string version, string command, int blockLines)
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = await AgiExecCapture.UsageErrorLinesAsync(kind, version, ct);
        var replay = await AgiExecCapture.OpenUsageErrorAsync(kind, version, ct);

        var reply = await replay.Channel.SendCommandAsync(command, ct);

        lines.Should().HaveCount(blockLines + 1, "the capture holds the block and the next command's reply");
        reply.StatusCode.Should().Be(520);
        reply.IsSuccess.Should().BeFalse();
        reply.RawLine.Should().Be(string.Join('\n', lines[..blockLines]));
        reply.RawLine.Should().StartWith(FirstBlockLine).And.EndWith("\n" + LastBlockLine);
        reply.Result.Should().BeEmpty();
        reply.Extra.Should().BeNull();
    }

    public static TheoryData<string, string, string> RejectedCommandsByVersion()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("exec-without-application", version, "EXEC");
            data.Add("set-variable-unquoted-space", version, "SET VARIABLE W4B a b");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RejectedCommandsByVersion))]
    public async Task GetVariableAsync_ShouldReadItsOwnReply_WhenTheCommandBeforeItGotAUsageBlock(
        string kind, string version, string command)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenUsageErrorAsync(kind, version, ct);

        await replay.Channel.SendCommandAsync(command, ct);
        var value = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be("alive", "the usage block is one reply, so the next command reads the reply Asterisk sent it");
        replay.Channel.HangupNoticeReceived.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldThrowCarryingTheWholeBlock_WhenTheBlockHoldsAnExampleSuccessReply(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenUsageErrorAsync("get-variable-name-with-space", version, ct);

        var act = async () => await replay.Channel.GetVariableAsync("V SPACE", ct);

        var thrown = await act.Should().ThrowExactlyAsync<AgiException>();
        thrown.Which.Message.Should().Contain(FirstBlockLine)
            .And.Contain("\nExample return code: 200 result=1 (testvariable)\n")
            .And.EndWith("\n" + LastBlockLine);
        var next = await replay.Channel.SendCommandAsync("GET VARIABLE V_SP", ct);
        next.RawLine.Should().Be("200 result=1 (  a b  )", "a success reply inside the block does not end it");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task SendCommandAsync_ShouldThrowConnectionClosed_WhenTheStreamEndsInsideTheBlock(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = await AgiExecCapture.UsageErrorLinesAsync("exec-without-application", version, ct);
        var replay = await AgiExecCapture.OverRepliesAsync(lines[0] + "\n" + lines[1] + "\n", ct);

        var act = async () => await replay.Channel.SendCommandAsync("EXEC", ct);

        await act.Should().ThrowExactlyAsync<AgiException>().WithMessage("Connection closed while waiting for reply");
    }

    [Fact]
    public async Task ReadReplyAsync_ShouldKeepAOneLine520ReplyAsOneReply_WhenNoBlockFollows()
    {
        var ct = TestContext.Current.CancellationToken;
        var reader = await ReaderOverAsync("520 Invalid command syntax.  Proper usage follows:\n200 result=1 (alive)\n");

        var first = await reader.ReadReplyAsync(ct);
        var second = await reader.ReadReplyAsync(ct);

        first!.StatusCode.Should().Be(520);
        first.RawLine.Should().Be("520 Invalid command syntax.  Proper usage follows:");
        second!.RawLine.Should().Be("200 result=1 (alive)");
    }

    [Fact]
    public async Task ReadReplyAsync_ShouldReturnNull_WhenTheStreamEndsInsideTheBlock()
    {
        var reader = await ReaderOverAsync(FirstBlockLine + "\nSets a variable to the current channel.\n");

        var reply = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);

        reply.Should().BeNull("an incomplete block is not a reply");
    }

    [Fact]
    public async Task ReadReplyAsync_ShouldSkipAndRecordTheNotice_WhenHangupArrivesInsideTheBlock()
    {
        var reader = await ReaderOverAsync(FirstBlockLine + "\nHANGUP\nSets a variable to the current channel.\n" + LastBlockLine + "\n");

        var reply = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);

        reply!.StatusCode.Should().Be(520);
        reply.RawLine.Should().Be(FirstBlockLine + "\nSets a variable to the current channel.\n" + LastBlockLine);
        reader.HangupNoticeReceived.Should().BeTrue();
    }

    [Fact]
    public async Task ReadReplyAsync_ShouldEndTheBlockAtTheFirst520SpaceLine_WhenTheStreamCarriesMore()
    {
        var reader = await ReaderOverAsync(FirstBlockLine + "\nusage\n" + LastBlockLine + "\n520 Another reply\n");

        var first = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);
        var second = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);

        first!.RawLine.Should().Be(FirstBlockLine + "\nusage\n" + LastBlockLine);
        second!.RawLine.Should().Be("520 Another reply");
    }

    private static async Task<FastAgiReader> ReaderOverAsync(string text)
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(text));
        await pipe.Writer.CompleteAsync();
        return new FastAgiReader(pipe.Reader);
    }
}
