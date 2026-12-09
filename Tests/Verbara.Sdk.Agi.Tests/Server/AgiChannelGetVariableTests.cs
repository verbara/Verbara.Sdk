using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// What <see cref="AgiChannel.GetVariableAsync"/> makes of the reply Asterisk sends to <c>GET VARIABLE</c>, replayed
/// from the replies a real Asterisk sent (Recordings/agi-exec-reply/README.md): no value, an empty value and the text
/// <c>0</c> are three different replies, and a value is returned whole, parentheses inside it included.
/// </summary>
public sealed class AgiChannelGetVariableTests
{
    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnNull_WhenAsteriskReportsNoValue(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("unset", version, ct);

        var value = await replay.Channel.GetVariableAsync("NEVER_SET", ct);

        value.Should().BeNull("Asterisk replies 200 result=0 to a variable that was never set");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheWholeValue_WhenItHoldsAClosingParenthesis(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("closing-parenthesis", version, ct);

        var value = await replay.Channel.GetVariableAsync("WITH_PAREN", ct);

        value.Should().Be("a)b", "Asterisk sends the value unescaped, as 200 result=1 (a)b)");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheWholeValue_WhenItIsParenthesised(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("parenthesised", version, ct);

        var value = await replay.Channel.GetVariableAsync("IN_PARENS", ct);

        value.Should().Be("(x)", "Asterisk sends the value unescaped, as 200 result=1 ((x))");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnZeroText_WhenTheValueIsZero(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("zero", version, ct);

        var value = await replay.Channel.GetVariableAsync("SET_TO_ZERO", ct);

        value.Should().Be("0");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnEmpty_WhenTheValueIsEmpty(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("empty", version, ct);

        var value = await replay.Channel.GetVariableAsync("SET_TO_NOTHING", ct);

        value.Should().NotBeNull().And.BeEmpty();
    }

    /// <summary>
    /// A function read follows the same rule as a variable: a function that ran and found nothing replies <c>()</c>, one
    /// that does not exist or failed replies <c>200 result=0</c>.
    /// </summary>
    public static TheoryData<string, string, string?> FunctionReadsByVersion()
    {
        var data = new TheoryData<string, string, string?>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("function-channel-state", version, "Up");
            data.Add("function-shared-without-store", version, null);
            data.Add("function-db-missing-key", version, string.Empty);
            data.Add("function-unknown", version, null);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FunctionReadsByVersion))]
    public async Task GetVariableAsync_ShouldReadAFunctionByTheSameRule_WhenTheNameIsAFunction(
        string kind, string version, string? expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync(kind, version, ct);

        var value = await replay.Channel.GetVariableAsync("FUNC(x)", ct);

        value.Should().Be(expected);
    }

    [Fact]
    public async Task GetVariableAsync_ShouldThrowAgiException_WhenTheReplyIsNotASuccess()
    {
        // Written for the test, not captured: a status other than 200 is refused, whatever Asterisk sends with it.
        var (channel, replies) = Open();
        await WriteAsync(replies, "510 Invalid or unknown command");

        var act = async () => await channel.GetVariableAsync("ANY", TestContext.Current.CancellationToken);

        var thrown = await act.Should().ThrowExactlyAsync<AgiException>();
        thrown.Which.Message.Should().Contain("510 Invalid or unknown command", "the message carries the raw reply line");
    }

    [Fact]
    public async Task GetVariableAsync_ShouldReportAFailedCommand_WhenTheReplyIs510()
    {
        // Written for the test, not captured: a 510 is a refused command, not a 200 whose value form is unreadable.
        var (channel, replies) = Open();
        await WriteAsync(replies, "510 Invalid or unknown command");

        var act = async () => await channel.GetVariableAsync("ANY", TestContext.Current.CancellationToken);

        var thrown = await act.Should().ThrowExactlyAsync<AgiException>();
        thrown.Which.Message.Should().StartWith("GET VARIABLE ANY failed: ")
            .And.NotContain("no value form", "only a 200 reply is read for its value form");
    }

    [Fact]
    public async Task GetVariableAsync_ShouldLeaveTheSecondLine_WhenALineFeedSplitsTheValue()
    {
        // Written for the test from the measured shape: Asterisk does not escape a line feed, so the value a LF b
        // arrives as two lines. Only the first is read for the value; the second is the next command's reply.
        var (channel, replies) = Open();
        await WriteAsync(replies, "200 result=1 (a\nb)");
        var ct = TestContext.Current.CancellationToken;

        var act = async () => await channel.GetVariableAsync("WITH_LF", ct);
        await act.Should().ThrowExactlyAsync<AgiException>();

        var next = await channel.SendCommandAsync("NOOP", ct);
        next.RawLine.Should().Be("b)");
    }

    [Fact]
    public async Task GetVariableAsync_ShouldThrowAgiException_WhenASuccessCarriesNoValueForm()
    {
        // Written for the test, not captured: a 200 that is neither result=0 nor result=1 (...), never seen from Asterisk.
        var (channel, replies) = Open();
        await WriteAsync(replies, "200 result=1");

        var act = async () => await channel.GetVariableAsync("ANY", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiException>()
            .WithMessage("GET VARIABLE ANY: the reply carries no value form: 200 result=1");
    }

    [Fact]
    public async Task GetVariableAsync_ShouldThrowAgiHangupException_WhenTheReplyIs511()
    {
        // Written for the test, not captured.
        var (channel, replies) = Open();
        await WriteAsync(replies, "511 Command Not Permitted on a dead channel or intercept routine");

        var act = async () => await channel.GetVariableAsync("ANY", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiHangupException>();
    }

    private static (AgiChannel Channel, PipeWriter Replies) Open()
    {
        var commands = new Pipe();
        var replies = new Pipe();
        return (new AgiChannel(new FastAgiWriter(commands.Writer), new FastAgiReader(replies.Reader)), replies.Writer);
    }

    private static async Task WriteAsync(PipeWriter replies, string line)
    {
        await replies.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        await replies.CompleteAsync();
    }
}
