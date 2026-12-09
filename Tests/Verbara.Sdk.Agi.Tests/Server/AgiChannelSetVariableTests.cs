using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// <c>SET VARIABLE</c> sends the name and the value each in double quotes, with every <c>\</c> written as <c>\\</c> and
/// every <c>"</c> as <c>\"</c>. Asterisk 22, 23 and 24 accepted each write in <see cref="WritesReadBackAsGiven"/> with
/// <c>200 result=1</c>, and <c>GET VARIABLE</c> read each value back as given. Unquoted, a value with a space or no
/// value got a usage-error block and nothing was written; a <c>"</c> or <c>\</c> left unescaped was dropped from the
/// stored value.
/// </summary>
public sealed class AgiChannelSetVariableTests
{
    private const string LastBlockLine = "520 End of proper usage.";

    /// <summary>A 1024-byte value: <c>ghijklmnopqrstuv</c> 64 times. GET VARIABLE read all 1024 bytes back.</summary>
    private static readonly string LongValue = string.Concat(Enumerable.Repeat("ghijklmnopqrstuv", 64));

    /// <summary>The name, the value, and the command text sent for it; each value was read back as given.</summary>
    public static TheoryData<string, string, string> WritesReadBackAsGiven() => new()
    {
        { "PLAIN", "abc", "SET VARIABLE \"PLAIN\" \"abc\"" },
        { "DQUOTE", "a\"b", "SET VARIABLE \"DQUOTE\" \"a\\\"b\"" },
        { "BACKSLASH", "a\\b", "SET VARIABLE \"BACKSLASH\" \"a\\\\b\"" },
        { "BOTH", "a\\\"b", "SET VARIABLE \"BOTH\" \"a\\\\\\\"b\"" },
        { "SPACE", "a b", "SET VARIABLE \"SPACE\" \"a b\"" },
        { "EMPTY", "", "SET VARIABLE \"EMPTY\" \"\"" },
        { "UTF8", "ñandú", "SET VARIABLE \"UTF8\" \"ñandú\"" },
        { "LONG", LongValue, "SET VARIABLE \"LONG\" \"" + LongValue + "\"" },
        { "WQ SP", "v", "SET VARIABLE \"WQ SP\" \"v\"" },
    };

    /// <summary>
    /// The name, the value, and the command text sent for it. These pin the bytes sent only; they were not run
    /// against Asterisk.
    /// </summary>
    public static TheoryData<string, string, string> WritesEncodedOnly() => new()
    {
        { "N\"Q", "v", "SET VARIABLE \"N\\\"Q\" \"v\"" },
        { "N\\B", "v", "SET VARIABLE \"N\\\\B\" \"v\"" },
        { "TRAILBS", "a\\", "SET VARIABLE \"TRAILBS\" \"a\\\\\"" },
    };

    [Theory]
    [MemberData(nameof(WritesReadBackAsGiven))]
    [MemberData(nameof(WritesEncodedOnly))]
    public async Task SetVariableAsync_ShouldSendTheNameAndValueQuotedAndEscaped_WhenTheyHoldQuotesBackslashesSpacesUtf8OrNothing(
        string name, string value, string expected)
    {
        var (channel, cmdPipe, replyWriter) = CreateChannel();
        await replyWriter.WriteAsync(Encoding.UTF8.GetBytes("200 result=1\n"), TestContext.Current.CancellationToken);

        await channel.SetVariableAsync(name, value, TestContext.Current.CancellationToken);

        (await ReadSentBytes(cmdPipe)).Should().Equal(Encoding.UTF8.GetBytes(expected + "\n"));
    }

    [Theory]
    [MemberData(nameof(WritesReadBackAsGiven))]
    [MemberData(nameof(WritesEncodedOnly))]
    public void BuildCommand_ShouldQuoteAndEscapeTheNameAndValue_WhenTheyHoldQuotesBackslashesSpacesUtf8OrNothing(
        string name, string value, string expected)
    {
        var command = new SetVariableCommand { Variable = name, Value = value };

        command.BuildCommand().Should().Be(expected);
    }

    [Fact]
    public void BuildCommand_ShouldSendEmptyQuotes_WhenNameAndValueAreNull()
    {
        new SetVariableCommand().BuildCommand().Should().Be("SET VARIABLE \"\" \"\"");
        new SetVariableCommand { Variable = "MYVAR" }.BuildCommand().Should().Be("SET VARIABLE \"MYVAR\" \"\"");
    }

    [Fact]
    public void BuildCommand_ShouldSendTheValueWithItsSpace_WhenTheValueHoldsASpace()
    {
        new SetVariableCommand { Variable = "MYVAR", Value = "a b" }.BuildCommand()
            .Should().Be("SET VARIABLE \"MYVAR\" \"a b\"");
    }

    [Fact]
    public async Task SetVariableAsync_ShouldComplete_WhenAsteriskRepliesResultOne()
    {
        var (channel, _, replyWriter) = CreateChannel();
        await replyWriter.WriteAsync(Encoding.UTF8.GetBytes("200 result=1\n"), TestContext.Current.CancellationToken);

        var act = async () => await channel.SetVariableAsync("MYVAR", "abc", TestContext.Current.CancellationToken);

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("200 result=0")]
    [InlineData("200 result=1 (x)")]
    [InlineData("200 result=-1")]
    [InlineData("510 Invalid or unknown command")]
    public async Task SetVariableAsync_ShouldThrowAgiExceptionCarryingTheReply_WhenTheReplyIsNotResultOne(string replyLine)
    {
        var (channel, _, replyWriter) = CreateChannel();
        await replyWriter.WriteAsync(Encoding.UTF8.GetBytes(replyLine + "\n"), TestContext.Current.CancellationToken);

        var act = async () => await channel.SetVariableAsync("MYVAR", "abc", TestContext.Current.CancellationToken);

        var thrown = await act.Should().ThrowExactlyAsync<AgiException>();
        thrown.Which.Message.Should().Be("SET VARIABLE MYVAR failed: " + replyLine);
    }

    [Fact]
    public async Task SetVariableAsync_ShouldThrowAgiHangupException_WhenAsteriskReplies511()
    {
        var (channel, _, replyWriter) = CreateChannel();
        await replyWriter.WriteAsync(
            Encoding.UTF8.GetBytes("511 Command Not Permitted on a dead channel or intercept routine\n"),
            TestContext.Current.CancellationToken);

        var act = async () => await channel.SetVariableAsync("MYVAR", "abc", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiHangupException>();
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task SetVariableAsync_ShouldThrowCarryingTheWholeBlockAndStayInStep_WhenAsteriskRefusesTheWrite(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = await AgiExecCapture.UsageErrorLinesAsync("set-variable-unquoted-space", version, ct);
        var replay = await AgiExecCapture.OpenUsageErrorAsync("set-variable-unquoted-space", version, ct);

        var act = async () => await replay.Channel.SetVariableAsync("W4B", "a b", ct);

        var thrown = await act.Should().ThrowExactlyAsync<AgiException>();
        thrown.Which.Message.Should().Be("SET VARIABLE W4B failed: " + string.Join('\n', lines[..^1]))
            .And.EndWith("\n" + LastBlockLine);
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive",
            "the refused write's block is one reply, so the next command reads its own");
    }

    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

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
