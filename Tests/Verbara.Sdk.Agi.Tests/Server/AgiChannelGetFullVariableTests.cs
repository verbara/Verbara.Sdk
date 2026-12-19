using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// What <see cref="AgiChannel.GetFullVariableAsync"/> sends and makes of the reply Asterisk sends to
/// <c>GET FULL VARIABLE</c>, replayed from the replies a real Asterisk sent (Recordings/agi-exec-reply/README.md): the
/// argument is an expression Asterisk expands, no value and an empty value read the same, a value is returned whole
/// however long, and a channel that does not exist is the only <c>200 result=0</c>.
/// </summary>
public sealed class AgiChannelGetFullVariableTests
{
    /// <summary>
    /// Each capture, the expression the server sent and the value it carries. <c>unset</c> and <c>empty</c> are the same
    /// reply, <c>200 result=1 ()</c>: the read cannot tell a variable never set from one set to nothing.
    /// </summary>
    public static TheoryData<string, string, string, string> ExpressionsByVersion()
    {
        var data = new TheoryData<string, string, string, string>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("unset", version, "${V_UNSET}", string.Empty);
            data.Add("empty", version, "${V_EMPTY}", string.Empty);
            data.Add("zero", version, "${V_ZERO}", "0");
            data.Add("closing-parenthesis", version, "${V_RPAREN}", "a)b");
            data.Add("function-channel-state", version, "${CHANNEL(state)}", "Up");
            data.Add("literal", version, "V_ZERO", "V_ZERO");
            data.Add("space", version, "${V_A} ${V_B}", "x y");
            data.Add("comma", version, "${IF($[1=1]?a,b:c)}", "a,b");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ExpressionsByVersion))]
    public async Task GetFullVariableAsync_ShouldReturnTheExpandedValue_WhenTheReplyCarriesOne(
        string kind, string version, string expression, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFullVariableAsync(kind, version, ct);

        var value = await replay.Channel.GetFullVariableAsync(expression, cancellationToken: ct);

        value.Should().Be(expected);
        (await replay.SentCommandsAsync()).Should().Equal([$"GET FULL VARIABLE \"{expression}\""], "the expression is sent as one argument in double quotes");
    }

    public static TheoryData<string, string, int> LongValuesByVersion()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("16384-bytes", version, 16384);
            data.Add("65536-bytes", version, 65536);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(LongValuesByVersion))]
    public async Task GetFullVariableAsync_ShouldReturnTheWholeValue_WhenItIsFarLongerThan1023Bytes(
        string kind, string version, int length)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFullVariableAsync(kind, version, ct);

        // The captured command: as many copies of the 4096-byte variable as make up the value's length.
        var expression = string.Concat(Enumerable.Repeat("${V_4K}", length / 4096));

        var value = await replay.Channel.GetFullVariableAsync(expression, cancellationToken: ct);

        // The dialplan built the value from the hex digits 0 to f, repeated.
        value.Should().HaveLength(length).And.Be(HexRun(length));
        (await replay.SentCommandsAsync()).Should().Equal([$"GET FULL VARIABLE \"{expression}\""]);
    }

    public static TheoryData<string, string, string> OtherChannelsByVersion()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("other-channel-by-name", version, "PJSIP/loop-00000000");
            data.Add("other-channel-by-uniqueid", version, "agib-01-97001-o");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(OtherChannelsByVersion))]
    public async Task GetFullVariableAsync_ShouldReturnTheOtherChannelsValue_WhenAChannelIsNamed(
        string kind, string version, string channel)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFullVariableAsync(kind, version, ct);

        var value = await replay.Channel.GetFullVariableAsync("${CELLMARK}", channel, ct);

        value.Should().Be("peer", "the variable was set to peer on the far leg and to alive on the AGI leg");
        (await replay.SentCommandsAsync()).Should().Equal([$"GET FULL VARIABLE \"${{CELLMARK}}\" \"{channel}\""]);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetFullVariableAsync_ShouldThrowAgiChannelNotFoundException_WhenTheNamedChannelDoesNotExist(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFullVariableAsync("missing-channel", version, ct);

        var act = async () => await replay.Channel.GetFullVariableAsync("${CELLMARK}", "PJSIP/nosuchcell-00000000", ct);

        var thrown = await act.Should().ThrowExactlyAsync<AgiChannelNotFoundException>(
            "Asterisk replies 200 result=0 only when the channel named does not exist");
        thrown.Which.Channel.Should().Be("PJSIP/nosuchcell-00000000");
        thrown.Which.Should().BeAssignableTo<AgiException>();
        thrown.Which.Message.Should().Contain("PJSIP/nosuchcell-00000000").And.Contain("200 result=0");
    }

    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    public static TheoryData<string> BlankChannels() => new(string.Empty, " ", "\t");

    [Theory]
    [MemberData(nameof(BlankChannels))]
    public async Task GetFullVariableAsync_ShouldThrowArgumentExceptionAndSendNothing_WhenTheChannelIsEmptyOrBlank(string channel)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFullVariableAsync("other-channel-by-name", "24.0.0", ct);

        var act = async () => await replay.Channel.GetFullVariableAsync("${CELLMARK}", channel, ct);

        (await act.Should().ThrowExactlyAsync<ArgumentException>()).Which.ParamName.Should().Be("channel");
        (await replay.SentCommandsAsync()).Should().BeEmpty("the argument is refused before anything is written");
    }

    [Fact]
    public async Task GetFullVariableAsync_ShouldThrowArgumentNullException_WhenTheExpressionIsNull()
    {
        var replay = await AgiExecCapture.OverRepliesAsync(string.Empty, TestContext.Current.CancellationToken);

        var act = async () => await replay.Channel.GetFullVariableAsync(null!, cancellationToken: TestContext.Current.CancellationToken);

        (await act.Should().ThrowExactlyAsync<ArgumentNullException>()).Which.ParamName.Should().Be("expression");
        (await replay.SentCommandsAsync()).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetFullVariableAsync_ShouldThrowAndLeaveTheChannelOutOfStep_WhenTheValueHoldsALineFeed(string version)
    {
        // The GET VARIABLE capture of a variable set to a LF b: GET FULL VARIABLE of the same value got the same two
        // reply lines in every session (README, "Values holding a line break").
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("line-feed", version, ct);

        var act = async () => await replay.Channel.GetFullVariableAsync("${V_NL}", cancellationToken: ct);
        var next = async () => await replay.Channel.GetFullVariableAsync("${CELLMARK}", cancellationToken: ct);

        await act.Should().ThrowExactlyAsync<AgiException>().WithMessage("*does not end on its line*");
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
        (await replay.SentCommandsAsync()).Should().Equal(["GET FULL VARIABLE \"${V_NL}\""]);
    }

    [Fact]
    public async Task GetFullVariableAsync_ShouldThrowAgiException_WhenTheReplyIsNotASuccess()
    {
        // Written for the test, not captured: no capture shows Asterisk refusing GET FULL VARIABLE.
        var (channel, replies) = Open();
        await WriteAsync(replies, "510 Invalid or unknown command");

        var act = async () => await channel.GetFullVariableAsync("${X}", cancellationToken: TestContext.Current.CancellationToken);

        (await act.Should().ThrowExactlyAsync<AgiException>()).Which.Message
            .Should().Be("GET FULL VARIABLE ${X} failed: 510 Invalid or unknown command");
    }

    [Fact]
    public async Task GetFullVariableAsync_ShouldThrowAgiException_WhenASuccessCarriesNoValueForm()
    {
        // Written for the test, not captured: a 200 that is neither result=0 nor result=1 (...).
        var (channel, replies) = Open();
        await WriteAsync(replies, "200 result=1");

        var act = async () => await channel.GetFullVariableAsync("${X}", cancellationToken: TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiException>()
            .WithMessage("GET FULL VARIABLE ${X}: the reply carries no value form: 200 result=1");
    }

    [Fact]
    public async Task GetFullVariableAsync_ShouldThrowAgiExceptionNotChannelNotFound_WhenNoChannelWasNamedAndTheReplyIsResultZero()
    {
        // Written for the test, not captured: Asterisk reads the script's own channel when none is named, which always
        // exists, so a 200 result=0 then is not a channel that does not exist.
        var (channel, replies) = Open();
        await WriteAsync(replies, "200 result=0");

        var act = async () => await channel.GetFullVariableAsync("${X}", cancellationToken: TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiException>()
            .WithMessage("GET FULL VARIABLE ${X}: the reply carries no value form: 200 result=0");
    }

    [Fact]
    public async Task GetFullVariableAsync_ShouldThrowAgiHangupException_WhenTheReplyIs511()
    {
        // Written for the test, not captured.
        var (channel, replies) = Open();
        await WriteAsync(replies, "511 Command Not Permitted on a dead channel or intercept routine");

        var act = async () => await channel.GetFullVariableAsync("${X}", "PJSIP/a-1", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiHangupException>();
    }

    [Fact]
    public async Task GetFullVariableAsync_ShouldThrowNotSupportedException_WhenTheImplementationDoesNotOverrideIt()
    {
        IAgiChannel channel = new ChannelWrittenBeforeTheMember();

        var act = async () => await channel.GetFullVariableAsync("${X}", cancellationToken: TestContext.Current.CancellationToken);

        (await act.Should().ThrowExactlyAsync<NotSupportedException>()).Which.Message.Should().Contain("GetFullVariableAsync");
    }

    private sealed class ChannelWrittenBeforeTheMember : IAgiChannel
    {
        public ValueTask AnswerAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask HangupAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default) => new((string?)null);
        public ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default) => new('\0');
        public ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default) => new(new AgiDigitsResult(string.Empty, false));
        public ValueTask<int> ExecAsync(string application, string args = "", CancellationToken cancellationToken = default) => new(0);
    }

    /// <summary>The hex digits 0 to f, repeated, as the dialplan built the captured values.</summary>
    private static string HexRun(int length) =>
        string.Create(length, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = (char)(i % 16 < 10 ? '0' + (i % 16) : 'a' + (i % 16) - 10);
        });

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
