using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// <see cref="AgiChannel.GetVariableAsync"/> on a value of exactly 1023 bytes, the most <c>GET VARIABLE</c> sends back:
/// the reply cannot tell a whole value of that length from a longer one cut to it, so for a plain variable name the
/// channel reads it again with a fenced <c>GET FULL VARIABLE "${name}"</c>, which returns it whole whatever it holds
/// (Recordings/agi-exec-reply/README.md, "Reading a 1023-byte value again" and "Value reads with an echo fence"). Every
/// read is fenced, so a long read sends four commands. A function is never read twice.
/// </summary>
public sealed class AgiChannelGetVariableRereadTests
{
    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    private const string FenceSent = "GET FULL VARIABLE \"<N>\"";

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheWholeValue_WhenAPlainNamesValueIsLongerThan1023Bytes(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("reread-2000-bytes", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_2K", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().HaveLength(2000).And.Be(HexRun(2000), "GET VARIABLE sent the first 1023 bytes and GET FULL VARIABLE the 2000");
        next.Should().Be("alive", "each command read its own reply");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "GET VARIABLE \"V_2K\"", FenceSent, "GET FULL VARIABLE \"${V_2K}\"", FenceSent, "GET VARIABLE \"CELLMARK\"", FenceSent);
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheSameValue_WhenAPlainNamesValueIsExactly1023Bytes(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("reread-1023-bytes", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_1023", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(HexRun(1023), "both reads sent the same 1023 bytes");
        next.Should().Be("alive");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "GET VARIABLE \"V_1023\"", FenceSent, "GET FULL VARIABLE \"${V_1023}\"", FenceSent, "GET VARIABLE \"CELLMARK\"", FenceSent);
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheWholeValue_WhenALineFeedSitsPastTheFirst1023Bytes(string version)
    {
        // GET VARIABLE cuts the 1100-byte value before its line feed (byte 1096); the fenced second read sends it whole,
        // over two lines (both replies captured with the fence, each followed by its echo).
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFencesJoinedAsync("getvar-line-feed-past-1023", "fullvar-line-feed-past-1023", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_LFPAST", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(HexRun(1095) + "\ntail", "the second read returns the value whole, its line feed included");
        next.Should().Be("alive");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "GET VARIABLE \"V_LFPAST\"", FenceSent, "GET FULL VARIABLE \"${V_LFPAST}\"", FenceSent, "GET VARIABLE \"CELLMARK\"", FenceSent);
    }

    /// <summary>
    /// Names that are not a plain variable name: a function (it ends in <c>)</c>, and reading it runs it again) and
    /// names holding a character that <c>${…}</c> would read as syntax rather than as part of the name, a space or a tab.
    /// Each of <c>}</c>, <c>)</c>, <c>,</c>, <c>\</c> and <c>"</c> also appears alone.
    /// </summary>
    public static TheoryData<string> NamesNotReadTwice() =>
        new("CUT(V_2K,-,1)", "CHANNEL(state)", "V_2K:0:5", "${V_2K}", "V{2K}", "V$2K", "V(2K", "V}2K", "V)2K",
            "V,2K", "V\\2K", "V\"2K", "V[2K", "V]2K", "V 2K", "V\t2K");

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(NamesNotReadTwice))]
    public async Task GetVariableAsync_ShouldReturnThe1023BytesAndSendOneRead_WhenTheNameIsNotAPlainVariableName(string name)
    {
        // The captured GET VARIABLE reply of a 2000-byte value, cut to 1023 bytes; a function's value is cut the same way
        // (a CUT() of a 4096-byte value read 1023 bytes, 30 of 30).
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("reread-2000-bytes", "24.0.0", ct);

        var value = await replay.Channel.GetVariableAsync(name, ct);

        value.Should().Be(HexRun(1023), "the value is returned as GET VARIABLE sent it, with its documented cut");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            [$"GET VARIABLE {Quote(name)}", FenceSent], "no second read is sent");
    }

    public static TheoryData<int> LengthsNotReadTwice() => new(0, 1, 1022);

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(LengthsNotReadTwice))]
    public async Task GetVariableAsync_ShouldSendOneRead_WhenTheValueIsShorterThan1023Bytes(int length)
    {
        // Written for the test, not captured: a reply line of that length.
        var replay = await AgiExecCapture.OverRepliesAsync($"200 result=1 ({HexRun(length)})\n{AgiExecCapture.Fence}\n", TestContext.Current.CancellationToken);

        var value = await replay.Channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(length));
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("GET VARIABLE \"V\"", FenceSent);
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldReadAgain_WhenALineFeedInsideTheFirst1023BytesCountsTowardThem()
    {
        // Written for the test, not captured: 1022 bytes of text and one line feed are 1023 bytes, across two lines.
        var f = AgiExecCapture.Fence;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=1 ({HexRun(511)}\n{HexRun(511)})\n{f}\n200 result=1 ({HexRun(1500)})\n{f}\n", TestContext.Current.CancellationToken);

        var value = await replay.Channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(1500), "the line feed is one of the 1023 bytes Asterisk sent back");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "GET VARIABLE \"V\"", FenceSent, "GET FULL VARIABLE \"${V}\"", FenceSent);
    }

    public static TheoryData<string, byte[], int> CutCharacters() => new()
    {
        { "a two-byte character cut after its first byte", [0xC3], 1022 },
        { "a three-byte character cut after two bytes", [0xE2, 0x82], 1021 },
        { "a three-byte character cut after one byte", [0xE2], 1022 },
        { "a four-byte character cut after three bytes", [0xF0, 0x9F, 0x98], 1020 },
    };

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(CutCharacters))]
    public async Task GetVariableAsync_ShouldReadAgain_WhenThe1023BytesEndInsideAUtf8Character(string because, byte[] partial, int before)
    {
        // Written for the test, not captured: 1023 bytes whose last one to three bytes start a character, which the
        // reader decodes to one U+FFFD; the length that counts is the reply's bytes, not its characters.
        var fence = Encoding.UTF8.GetBytes(AgiExecCapture.Fence + "\n");
        byte[] replies =
        [
            .. "200 result=1 ("u8, .. Encoding.ASCII.GetBytes(HexRun(before)), .. partial, .. ")\n"u8, .. fence,
            .. Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(before)}ñ)\n"), .. fence,
        ];
        var replay = await AgiExecCapture.OverReplyBytesAsync(replies, TestContext.Current.CancellationToken);

        var value = await replay.Channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(before) + "ñ", because);
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "GET VARIABLE \"V\"", FenceSent, "GET FULL VARIABLE \"${V}\"", FenceSent);
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldReadAgain_WhenThe1023ByteReplyEndsInCarriageReturnLineFeed()
    {
        // Written for the test, not captured: the CR ending the line is a line ending, not a byte of the value.
        var f = AgiExecCapture.Fence;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=1 ({HexRun(1023)})\r\n{f}\r\n200 result=1 ({HexRun(1500)})\r\n{f}\r\n", TestContext.Current.CancellationToken);

        var value = await replay.Channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(1500));
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "GET VARIABLE \"V\"", FenceSent, "GET FULL VARIABLE \"${V}\"", FenceSent);
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldSendOneRead_WhenThe1023CharactersAreMoreThan1023Bytes()
    {
        // Written for the test, not captured: 1022 ASCII bytes and a whole two-byte character are 1024 bytes, which
        // GET VARIABLE never sends back, so the reply is not a cut one.
        var replay = await AgiExecCapture.OverRepliesAsync($"200 result=1 ({HexRun(1022)}ñ)\n{AgiExecCapture.Fence}\n", TestContext.Current.CancellationToken);

        var value = await replay.Channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(1022) + "ñ");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("GET VARIABLE \"V\"", FenceSent);
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldThrowAgiException_WhenTheSecondReadCarriesNoValue()
    {
        // Written for the test, not captured: GET FULL VARIABLE of the script's own channel was never seen replying
        // 200 result=0.
        var f = AgiExecCapture.Fence;
        var replay = await AgiExecCapture.OverRepliesAsync($"200 result=1 ({HexRun(1023)})\n{f}\n200 result=0\n{f}\n", TestContext.Current.CancellationToken);

        var act = async () => await replay.Channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiException>()
            .WithMessage("GET FULL VARIABLE ${V}: the reply carries no value form: 200 result=0");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldThrowAgiHangupException_WhenTheSecondReadIsRefusedWith511()
    {
        // Written for the test, not captured: a channel that hangs up between the first read and the second.
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=1 ({HexRun(1023)})\n{AgiExecCapture.Fence}\n511 Command Not Permitted on a dead channel or intercept routine\n",
            TestContext.Current.CancellationToken);

        var act = async () => await replay.Channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiHangupException>();
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            ["GET VARIABLE \"V\"", FenceSent, "GET FULL VARIABLE \"${V}\""], "a 511 to the second read is answered without its fence");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldReadAgain_WhenThe1023ByteReplyLineSpansSeveralBufferSegments()
    {
        // Written for the test, not captured: on a socket the reply line can arrive across buffer segments, and its
        // length that counts is all of its bytes, not those of its first segment. 16-byte segments split it in many.
        var f = AgiExecCapture.Fence;
        var replay = await AgiExecCapture.OverReplyBytesAsync(
            Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(1023)})\n{f}\n200 result=1 ({HexRun(1500)})\n{f}\n"),
            TestContext.Current.CancellationToken, new PipeOptions(minimumSegmentSize: 16, pauseWriterThreshold: 0));

        var value = await replay.Channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(1500), "the split line is still a 1023-byte value, so it is read again");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "GET VARIABLE \"V\"", FenceSent, "GET FULL VARIABLE \"${V}\"", FenceSent);
    }

    public static TheoryData<int, bool> NameLengthsAroundTheSecondReadsLine() => new() { { 8167, true }, { 8168, false } };

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(NameLengthsAroundTheSecondReadsLine))]
    public async Task GetVariableAsync_ShouldReadAgainOnlyANameWhoseSecondReadLineFits_WhenTheValueIs1023Bytes(int nameBytes, bool readAgain)
    {
        // Written for the test, not captured: GET FULL VARIABLE "${name}" and its line feed are 24 bytes plus the name,
        // and Asterisk reads at most 8191 bytes as one command, so a longer name is not read again and its cut is
        // returned, instead of the writer refusing the second read after the first went out.
        var name = new string('V', nameBytes);
        var f = AgiExecCapture.Fence;
        var replay = await AgiExecCapture.OverRepliesAsync(
            readAgain
                ? $"200 result=1 ({HexRun(1023)})\n{f}\n200 result=1 ({HexRun(1500)})\n{f}\n"
                : $"200 result=1 ({HexRun(1023)})\n{f}\n",
            TestContext.Current.CancellationToken);

        var value = await replay.Channel.GetVariableAsync(name, TestContext.Current.CancellationToken);

        value.Should().Be(readAgain ? HexRun(1500) : HexRun(1023));
        var sent = await replay.SentCommandsAsync();
        AgiExecCapture.MaskFences(sent).Should().Equal(readAgain
            ? [$"GET VARIABLE \"{name}\"", FenceSent, $"GET FULL VARIABLE \"${{{name}}}\"", FenceSent]
            : [$"GET VARIABLE \"{name}\"", FenceSent]);
        if (readAgain)
            Encoding.UTF8.GetByteCount(sent[2] + "\n").Should().Be(8191, "the longest line Asterisk reads as one command");
    }

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>The hex digits 0 to f, repeated, as the dialplan built the captured values.</summary>
    private static string HexRun(int length) =>
        string.Create(length, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = (char)(i % 16 < 10 ? '0' + (i % 16) : 'a' + (i % 16) - 10);
        });
}
