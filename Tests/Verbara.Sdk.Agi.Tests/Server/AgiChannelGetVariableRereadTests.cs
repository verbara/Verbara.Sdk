using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// <see cref="AgiChannel.GetVariableAsync"/> on a value of exactly 1023 bytes, the most <c>GET VARIABLE</c> sends back:
/// the reply cannot tell a whole value of that length from a longer one cut to it, so the channel reads a plain variable
/// name again with <c>GET FULL VARIABLE</c>, which returns the value whole (Recordings/agi-exec-reply/README.md,
/// "Reading a 1023-byte value again"). A function is never read twice.
/// </summary>
public sealed class AgiChannelGetVariableRereadTests
{
    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheWholeValue_WhenAPlainNamesValueIsLongerThan1023Bytes(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("reread-2000-bytes", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_2K", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().HaveLength(2000).And.Be(HexRun(2000), "GET VARIABLE sent the first 1023 bytes and GET FULL VARIABLE the 2000");
        next.Should().Be("alive", "each command read its own reply");
        (await replay.SentCommandsAsync()).Should().Equal(
            ["GET VARIABLE \"V_2K\"", "GET FULL VARIABLE \"${V_2K}\"", "GET VARIABLE \"CELLMARK\""]);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheSameValue_WhenAPlainNamesValueIsExactly1023Bytes(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("reread-1023-bytes", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_1023", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(HexRun(1023), "both reads sent the same 1023 bytes");
        next.Should().Be("alive");
        (await replay.SentCommandsAsync()).Should().Equal(
            ["GET VARIABLE \"V_1023\"", "GET FULL VARIABLE \"${V_1023}\"", "GET VARIABLE \"CELLMARK\""]);
    }

    /// <summary>
    /// Names that are not a plain variable name: a function (it ends in <c>)</c>, and reading it runs it again) and
    /// names holding a character that <c>${…}</c> would read as syntax rather than as part of the name. Each of
    /// <c>}</c> and <c>)</c> also appears alone: <c>${V}2K}</c> would expand <c>V</c> and append <c>2K}</c>.
    /// </summary>
    public static TheoryData<string> NamesNotReadTwice() =>
        new("CUT(V_2K,-,1)", "CHANNEL(state)", "V_2K:0:5", "${V_2K}", "V{2K}", "V$2K", "V(2K", "V}2K", "V)2K");

    [Theory]
    [MemberData(nameof(NamesNotReadTwice))]
    public async Task GetVariableAsync_ShouldReturnThe1023BytesAndSendOneCommand_WhenTheNameIsNotAPlainVariableName(string name)
    {
        // The captured GET VARIABLE reply of a 2000-byte value, cut to 1023 bytes; a function's value is cut the same way
        // (a CUT() of a 4096-byte value read 1023 bytes, 30 of 30).
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("reread-2000-bytes", "24.0.0", ct);

        var value = await replay.Channel.GetVariableAsync(name, ct);

        value.Should().Be(HexRun(1023), "the value is returned as GET VARIABLE sent it, with its documented cut");
        (await replay.SentCommandsAsync()).Should().Equal([$"GET VARIABLE {Quote(name)}"]);
    }

    public static TheoryData<int> LengthsNotReadTwice() => new(0, 1, 1022);

    [Theory]
    [MemberData(nameof(LengthsNotReadTwice))]
    public async Task GetVariableAsync_ShouldSendOneCommand_WhenTheValueIsShorterThan1023Bytes(int length)
    {
        // Written for the test, not captured: a reply line of that length.
        var (channel, replies, sent) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(length)})\n"));

        var value = await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(length));
        (await sent()).Should().Equal(["GET VARIABLE \"V\""]);
    }

    public static TheoryData<string, byte[], int> CutCharacters() => new()
    {
        { "a two-byte character cut after its first byte", [0xC3], 1022 },
        { "a three-byte character cut after two bytes", [0xE2, 0x82], 1021 },
        { "a three-byte character cut after one byte", [0xE2], 1022 },
        { "a four-byte character cut after three bytes", [0xF0, 0x9F, 0x98], 1020 },
    };

    [Theory]
    [MemberData(nameof(CutCharacters))]
    public async Task GetVariableAsync_ShouldReadAgain_WhenThe1023BytesEndInsideAUtf8Character(string because, byte[] partial, int before)
    {
        // Written for the test, not captured: 1023 bytes whose last one to three bytes start a character, which the
        // reader decodes to one U+FFFD; the length that counts is the reply's bytes, not its characters.
        var (channel, replies, sent) = Open();
        byte[] first = [.. "200 result=1 ("u8, .. Encoding.ASCII.GetBytes(HexRun(before)), .. partial, .. ")\n"u8];
        await WriteAsync(replies, [.. first, .. Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(before)}ñ)\n")]);

        var value = await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(before) + "ñ", because);
        (await sent()).Should().Equal(["GET VARIABLE \"V\"", "GET FULL VARIABLE \"${V}\""]);
    }

    [Fact]
    public async Task GetVariableAsync_ShouldReadAgain_WhenThe1023ByteReplyEndsInCarriageReturnLineFeed()
    {
        // Written for the test, not captured: the CR the reader drops before the line feed is not a byte of the value.
        var (channel, replies, sent) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(1023)})\r\n200 result=1 ({HexRun(1500)})\r\n"));

        var value = await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(1500));
        (await sent()).Should().Equal(["GET VARIABLE \"V\"", "GET FULL VARIABLE \"${V}\""]);
    }

    [Fact]
    public async Task GetVariableAsync_ShouldSendOneCommand_WhenThe1023CharactersAreMoreThan1023Bytes()
    {
        // Written for the test, not captured: 1022 ASCII bytes and a whole two-byte character are 1024 bytes, which
        // GET VARIABLE never sends back, so the reply is not a cut one.
        var (channel, replies, sent) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(1022)}ñ)\n"));

        var value = await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(1022) + "ñ");
        (await sent()).Should().Equal(["GET VARIABLE \"V\""]);
    }

    [Fact]
    public async Task GetVariableAsync_ShouldThrowAgiException_WhenTheSecondReadCarriesNoValue()
    {
        // Written for the test, not captured: GET FULL VARIABLE of the script's own channel was never seen replying
        // 200 result=0.
        var (channel, replies, _) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(1023)})\n200 result=0\n"));

        var act = async () => await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiException>()
            .WithMessage("GET FULL VARIABLE ${V}: the reply carries no value form: 200 result=0");
    }

    [Fact]
    public async Task GetVariableAsync_ShouldThrowAgiHangupException_WhenTheSecondReadIsRefusedWith511()
    {
        // Written for the test, not captured.
        var (channel, replies, _) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes(
            $"200 result=1 ({HexRun(1023)})\n511 Command Not Permitted on a dead channel or intercept routine\n"));

        var act = async () => await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiHangupException>();
    }

    [Fact]
    public async Task GetVariableAsync_ShouldReadAgain_WhenThe1023ByteReplyLineSpansSeveralBufferSegments()
    {
        // Written for the test, not captured: on a socket the reply line can arrive across buffer segments, and its
        // length that counts is all of its bytes, not those of its first segment. 16-byte segments split it in many.
        var commands = new Pipe();
        var replies = new Pipe(new PipeOptions(minimumSegmentSize: 16));
        var channel = new AgiChannel(new FastAgiWriter(commands.Writer), new FastAgiReader(replies.Reader));
        await WriteAsync(replies.Writer, Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(1023)})\n200 result=1 ({HexRun(1500)})\n"));

        var value = await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(1500), "the split line is still a 1023-byte value, so it is read again");
        await commands.Writer.CompleteAsync();
        var sent = await commands.Reader.ReadAsync(TestContext.Current.CancellationToken);
        Encoding.UTF8.GetString(sent.Buffer).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Should().Equal(["GET VARIABLE \"V\"", "GET FULL VARIABLE \"${V}\""]);
    }

    // Pinned as the behaviour today, pending a decision that may change it: a value longer than 1023 bytes whose line
    // feed sits past its first 1023 bytes is cut before the line feed by GET VARIABLE, so its first read looks like a
    // cut value with no line feed; the second read, GET FULL VARIABLE, sends the whole value and splits it at the line
    // feed, which the line-feed rule then handles. A release that returned the value cut never sent the second read.
    // Written for the test, not captured: the split of a value past 1023 bytes is assumed from the measured split of a
    // short value holding a line feed.

    [Fact]
    public async Task GetVariableAsync_ShouldThrowAndRefuseLaterCommands_WhenALineFeedPastTheFirst1023BytesSplitsTheSecondRead()
    {
        var (channel, replies, sent) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes(
            $"200 result=1 ({HexRun(1023)})\n200 result=1 ({HexRun(1100)}\ntail)\n200 result=1 (alive)\n"));
        var ct = TestContext.Current.CancellationToken;

        var first = async () => await channel.GetVariableAsync("V", ct);
        var next = async () => await channel.GetVariableAsync("CELLMARK", ct);

        await first.Should().ThrowExactlyAsync<AgiException>()
            .WithMessage("GET FULL VARIABLE \"${V}\": the reply's value does not end on its line*");
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("The AGI channel is out of step*");
        (await sent()).Should().Equal(["GET VARIABLE \"V\"", "GET FULL VARIABLE \"${V}\""], "the later command is refused before it is sent");
    }

    [Fact]
    public async Task GetVariableAsync_ShouldReturnTheTextBeforeTheLineFeed_WhenItEndsInAParenthesisPastTheFirst1023Bytes()
    {
        var (channel, replies, sent) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes(
            $"200 result=1 ({HexRun(1023)})\n200 result=1 ({HexRun(1100)})\ntail)\n200 result=1 (alive)\n"));
        var ct = TestContext.Current.CancellationToken;

        var value = await channel.GetVariableAsync("V", ct);
        var next = async () => await channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(HexRun(1100), "the first line of the second read closes on the value's own ')'");
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("GET VARIABLE CELLMARK failed: tail)");
        (await sent()).Should().Equal(["GET VARIABLE \"V\"", "GET FULL VARIABLE \"${V}\"", "GET VARIABLE \"CELLMARK\""]);
    }

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>The hex digits 0 to f, repeated, as the dialplan built the captured values.</summary>
    private static string HexRun(int length) =>
        string.Create(length, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = (char)(i % 16 < 10 ? '0' + (i % 16) : 'a' + (i % 16) - 10);
        });

    private static (AgiChannel Channel, PipeWriter Replies, Func<Task<string[]>> Sent) Open()
    {
        var commands = new Pipe();
        var replies = new Pipe();
        var channel = new AgiChannel(new FastAgiWriter(commands.Writer), new FastAgiReader(replies.Reader));
        return (channel, replies.Writer, async () =>
        {
            await commands.Writer.CompleteAsync();
            var read = await commands.Reader.ReadAsync();
            return Encoding.UTF8.GetString(read.Buffer).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        });
    }

    private static async Task WriteAsync(PipeWriter replies, byte[] bytes)
    {
        await replies.WriteAsync(bytes);
        await replies.CompleteAsync();
    }
}
