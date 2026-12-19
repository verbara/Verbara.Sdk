using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// What <see cref="AgiChannel.GetVariableAsync"/> makes of the reply Asterisk sends to <c>GET VARIABLE</c>, replayed
/// from the replies a real Asterisk sent (Recordings/agi-exec-reply/README.md): no value, an empty value and the text
/// <c>0</c> are three different replies, and a value is returned whole, parentheses inside it included, as are spaces at
/// its edges and its UTF-8 text.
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

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheValueWithItsSpaces_WhenTheValueStartsAndEndsWithSpaces(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("space-edged", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_SP", ct);

        value.Should().Be("  a b  ", "Asterisk sends the value as set, two spaces on each side, as 200 result=1 (  a b  )");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheValueDecodedAsUtf8_WhenTheValueIsNotAscii(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("non-ascii", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_UTF8", ct);

        // The value was set to n-tilde, "and", u-acute; Asterisk sends its UTF-8 bytes C3 B1 61 6E 64 C3 BA.
        value.Should().Be("\u00f1and\u00fa");
    }

    /// <summary>
    /// The three captures whose value is longer than the 1023 bytes <c>GET VARIABLE</c> sends back, with the cut falling
    /// inside a UTF-8 character, each with how many bytes of the value come before that character, the variable's name
    /// and the character. The values are a run of <c>0123456789abcdef</c> followed by one character: a two-byte one after
    /// 1022 bytes (the cut leaves its first byte), and a three-byte one after 1021 bytes (the cut leaves two bytes) and
    /// after 1022 bytes (it leaves one).
    /// </summary>
    public static TheoryData<string, string, int, string, string> CutCharacterKindsByVersion()
    {
        var data = new TheoryData<string, string, int, string, string>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("cut-two-byte-character", version, 1022, "V_U2", "\u00f1");
            data.Add("cut-three-byte-character-after-two-bytes", version, 1021, "V_U3A", "\u20ac");
            data.Add("cut-three-byte-character-after-one-byte", version, 1022, "V_U3B", "\u20ac");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CutCharacterKindsByVersion))]
    public async Task GetVariableAsync_ShouldReadTheValueAgainWholeAndStayInStep_WhenThe1023ByteCutSplitsAUtf8Character(
        string kind, string version, int bytesBeforeTheCharacter, string name, string character)
    {
        // Captured: the GET VARIABLE reply, cut to its first 1023 bytes inside the character, and the reply to the
        // GET VARIABLE CELLMARK sent after it. Written for the test: the replies to the two commands the channel sends
        // because the cut reply is 1023 bytes long, which those capture runs did not send for these variables. The marked
        // line-feed field count reads =1, as it was measured reading for every value with no line feed; the second read holds the
        // value as the dialplan set it, whole, as GET FULL VARIABLE was measured returning values of 2000 to 65536 bytes
        // whole and UTF-8 text as its bytes (Recordings/agi-exec-reply/README.md).
        var ct = TestContext.Current.CancellationToken;
        // The run the dialplan built the value from: the hex digits 0 to f, repeated.
        var run = string.Concat(Enumerable.Range(0, 1024).Select(i => (i % 16).ToString("x", CultureInfo.InvariantCulture)));
        var whole = run[..bytesBeforeTheCharacter] + character;
        var replay = await AgiExecCapture.OpenGetVariableWithWrittenReplyAsync(kind, version, $"200 result=1 (=1)\n200 result=1 ({whole})", ct);

        var value = await replay.Channel.GetVariableAsync(name, ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(whole, "the cut reply is 1023 bytes, so the value is read again whole");
        next.Should().Be("alive", "each command read its own reply");
        (await replay.SentCommandsAsync()).Should().Equal(
            [$"GET VARIABLE \"{name}\"", $"GET FULL VARIABLE \"${{URIDECODE(%3D)}}${{FIELDQTY({name},${{URIDECODE(%0A)}})}}\"",
                $"GET FULL VARIABLE \"${{{name}}}\"", "GET VARIABLE \"CELLMARK\""]);
    }

    /// <summary>The same three captures, each with how many bytes of the value come before the cut character.</summary>
    public static TheoryData<string, string, int> CutKindsByVersion()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("cut-two-byte-character", version, 1022);
            data.Add("cut-three-byte-character-after-two-bytes", version, 1021);
            data.Add("cut-three-byte-character-after-one-byte", version, 1022);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CutKindsByVersion))]
    public async Task GetVariableAsync_ShouldReadTheCutCharacterAsOneReplacementCharacter_WhenTheNameIsAFunctionAndTheCutSplitsAUtf8Character(
        string kind, string version, int bytesBeforeTheCharacter)
    {
        // A documented limit, not a wanted outcome: a function is not read twice, so its value keeps the cut Asterisk
        // makes at 1023 bytes without regard to characters, and the one or two bytes of the character before the
        // closing parenthesis decode to U+FFFD. Every line is captured; the name the test passes is its own, since the
        // capture holds only Asterisk's reply.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync(kind, version, ct);
        var run = string.Concat(Enumerable.Range(0, 1024).Select(i => (i % 16).ToString("x", CultureInfo.InvariantCulture)));

        var value = await replay.Channel.GetVariableAsync("CUT(V,-,1)", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(run[..bytesBeforeTheCharacter] + "\ufffd", "the partial character reads as one replacement character");
        next.Should().Be("alive", "the cut value ends on its line, so the channel stays in step");
        (await replay.SentCommandsAsync()).Should().Equal(["GET VARIABLE \"CUT(V,-,1)\"", "GET VARIABLE \"CELLMARK\""]);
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
