using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// <see cref="AgiChannel.GetVariableAsync"/> on a value of exactly 1023 bytes, the most <c>GET VARIABLE</c> sends back:
/// the reply cannot tell a whole value of that length from a longer one cut to it, so for a plain variable name the
/// channel asks how many line-feed-separated fields the whole value has, marked with a leading <c>=</c>, and only on the
/// exact reply <c>200 result=1 (=1)</c> reads it again with
/// <c>GET FULL VARIABLE</c>, which returns it whole (Recordings/agi-exec-reply/README.md, "Reading a 1023-byte value
/// again" and "Counting a long value's line feeds first"). On any other answer it returns the 1023 bytes, as 2.11.x did,
/// and logs one warning. A function is never read twice.
/// </summary>
public sealed class AgiChannelGetVariableRereadTests
{
    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheWholeValue_WhenAPlainNamesValueIsLongerThan1023Bytes(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableWithProbeReplyAsync("reread-2000-bytes", "probe-one-field", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_2K", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().HaveLength(2000).And.Be(HexRun(2000), "GET VARIABLE sent the first 1023 bytes, the count one field and GET FULL VARIABLE the 2000");
        next.Should().Be("alive", "each command read its own reply");
        (await replay.SentCommandsAsync()).Should().Equal(
            ["GET VARIABLE \"V_2K\"", Probe("V_2K"), "GET FULL VARIABLE \"${V_2K}\"", "GET VARIABLE \"CELLMARK\""]);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheSameValue_WhenAPlainNamesValueIsExactly1023Bytes(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        // The count's reply is the one captured for V_2K; the capture of V_1023's count is byte-identical to it.
        var replay = await AgiExecCapture.OpenGetVariableWithProbeReplyAsync("reread-1023-bytes", "probe-one-field", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_1023", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(HexRun(1023), "both reads sent the same 1023 bytes");
        next.Should().Be("alive");
        (await replay.SentCommandsAsync()).Should().Equal(
            ["GET VARIABLE \"V_1023\"", Probe("V_1023"), "GET FULL VARIABLE \"${V_1023}\"", "GET VARIABLE \"CELLMARK\""]);
    }

    /// <summary>
    /// Names that are not a plain variable name: a function (it ends in <c>)</c>, and reading it runs it again) and
    /// names holding a character that <c>${…}</c> would read as syntax rather than as part of the name, or that would
    /// split (<c>,</c>), escape (<c>\</c>, <c>"</c>) or nest (<c>[</c>, <c>]</c>: Asterisk does not split at a comma that
    /// follows an unmatched <c>[</c>, so <c>FIELDQTY(V[2K,…)</c> counts one field) the name as <c>FIELDQTY</c>'s first
    /// argument, and names holding a space or a tab, which the count was not measured to keep. Each of <c>}</c>,
    /// <c>)</c>, <c>,</c>, <c>\</c> and <c>"</c> also appears alone: <c>${V}2K}</c> would expand <c>V</c> and append
    /// <c>2K}</c>, and <c>FIELDQTY(V,2K,…)</c> would count the fields of <c>V</c> split at <c>2K</c>.
    /// </summary>
    public static TheoryData<string> NamesNotReadTwice() =>
        new("CUT(V_2K,-,1)", "CHANNEL(state)", "V_2K:0:5", "${V_2K}", "V{2K}", "V$2K", "V(2K", "V}2K", "V)2K",
            "V,2K", "V\\2K", "V\"2K", "V[2K", "V]2K", "V 2K", "V\t2K");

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
        (await replay.SentCommandsAsync()).Should().Equal([$"GET VARIABLE {Quote(name)}"], "neither the count nor a second read is sent");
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
        await WriteAsync(replies, [.. first, .. OneField, .. Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(before)}ñ)\n")]);

        var value = await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(before) + "ñ", because);
        (await sent()).Should().Equal(["GET VARIABLE \"V\"", Probe("V"), "GET FULL VARIABLE \"${V}\""]);
    }

    [Fact]
    public async Task GetVariableAsync_ShouldReadAgain_WhenThe1023ByteReplyEndsInCarriageReturnLineFeed()
    {
        // Written for the test, not captured: the CR the reader drops before the line feed is not a byte of the value.
        var (channel, replies, sent) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(1023)})\r\n200 result=1 (=1)\r\n200 result=1 ({HexRun(1500)})\r\n"));

        var value = await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(1500));
        (await sent()).Should().Equal(["GET VARIABLE \"V\"", Probe("V"), "GET FULL VARIABLE \"${V}\""]);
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
        await WriteAsync(replies, Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(1023)})\n200 result=1 (=1)\n200 result=0\n"));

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
            $"200 result=1 ({HexRun(1023)})\n200 result=1 (=1)\n511 Command Not Permitted on a dead channel or intercept routine\n"));

        var act = async () => await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiHangupException>();
    }

    [Fact]
    public async Task GetVariableAsync_ShouldThrowAgiHangupException_WhenTheCountIsRefusedWith511()
    {
        // Written for the test, not captured: a channel that hangs up between the first read and the count.
        var (channel, replies, sent) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes(
            $"200 result=1 ({HexRun(1023)})\n511 Command Not Permitted on a dead channel or intercept routine\n"));

        var act = async () => await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<AgiHangupException>("a 511 is thrown as for every command, not read as a missing count");
        (await sent()).Should().Equal(["GET VARIABLE \"V\"", Probe("V")]);
    }

    [Fact]
    public async Task GetVariableAsync_ShouldReadAgain_WhenThe1023ByteReplyLineSpansSeveralBufferSegments()
    {
        // Written for the test, not captured: on a socket the reply line can arrive across buffer segments, and its
        // length that counts is all of its bytes, not those of its first segment. 16-byte segments split it in many.
        var commands = new Pipe();
        var replies = new Pipe(new PipeOptions(minimumSegmentSize: 16));
        var channel = new AgiChannel(new FastAgiWriter(commands.Writer), new FastAgiReader(replies.Reader));
        await WriteAsync(replies.Writer, Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(1023)})\n200 result=1 (=1)\n200 result=1 ({HexRun(1500)})\n"));

        var value = await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(1500), "the split line is still a 1023-byte value, so it is read again");
        await commands.Writer.CompleteAsync();
        var sent = await commands.Reader.ReadAsync(TestContext.Current.CancellationToken);
        Encoding.UTF8.GetString(sent.Buffer).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Should().Equal(["GET VARIABLE \"V\"", Probe("V"), "GET FULL VARIABLE \"${V}\""]);
    }

    // A value longer than 1023 bytes whose line feed sits past its first 1023 bytes: GET VARIABLE cuts it before the line
    // feed, so its first read looks like a cut value with no line feed, and a second read, GET FULL VARIABLE, would send
    // the whole value split at the line feed (measured: two reply lines, 30 of 30, with and without func_uri). The count
    // finds two fields (=2), or, with func_uri not loaded, reads 1 with no marker, so no second read is sent, and the cut
    // is returned as 2.11.x returned it, with the channel in step. Each replay joins the captured GET VARIABLE reply of
    // the value (getvar-lf-past-cut) and the count and the GET VARIABLE CELLMARK reply captured after it in a later run.

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheCutAndStayInStep_WhenALineFeedSitsPastTheFirst1023Bytes(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableFirstReplyWithCountAsync("lf-past-cut", "lf-past-count", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_LFPAST", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(HexRun(1023), "the count read two fields, so the 1023 bytes GET VARIABLE sent are returned");
        next.Should().Be("alive", "no reply line of a second read is left on the connection");
        (await replay.SentCommandsAsync()).Should().Equal(
            ["GET VARIABLE \"V_LFPAST\"", Probe("V_LFPAST"), "GET VARIABLE \"CELLMARK\""], "no GET FULL VARIABLE of the value is sent");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReturnTheCutAndStayInStep_WhenTheTextBeforeALineFeedPastTheFirst1023BytesEndsInAParenthesis(string version)
    {
        // V_LFPAST_RP's first 1023 bytes are V_LFPAST's (both start with the same 1040 bytes), so the GET VARIABLE reply
        // is the one captured for V_LFPAST; the count is V_LFPAST_RP's own.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableFirstReplyWithCountAsync("lf-past-parenthesis-cut", "lf-past-parenthesis-count", version, ct);

        var value = await replay.Channel.GetVariableAsync("V_LFPAST_RP", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(HexRun(1023), "a second read would have closed on the value's own ')' and returned a wrong value");
        next.Should().Be("alive", "the tail a second read would have left is never asked for");
        (await replay.SentCommandsAsync()).Should().Equal(
            ["GET VARIABLE \"V_LFPAST_RP\"", Probe("V_LFPAST_RP"), "GET VARIABLE \"CELLMARK\""]);
    }

    public static TheoryData<string, string, string, string> LineFeedPastTheCutWithoutFuncUri()
    {
        var data = new TheoryData<string, string, string, string>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("V_LFPAST", "lf-past-cut", "lf-past-count-without-func-uri", version);
            data.Add("V_LFPAST_RP", "lf-past-parenthesis-cut", "lf-past-parenthesis-count-without-func-uri", version);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(LineFeedPastTheCutWithoutFuncUri))]
    public async Task GetVariableAsync_ShouldReturnTheCutAndStayInStep_WhenFuncUriIsNotLoaded(
        string name, string kind, string countKind, string version)
    {
        // Captured with func_uri not loaded: URIDECODE expands to nothing, so FIELDQTY gets an empty delimiter and counts
        // one field for a value holding a line feed, and the marker is missing too: the count reads 200 result=1 (1).
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableFirstReplyWithCountAsync(kind, countKind, version, ct);

        var value = await replay.Channel.GetVariableAsync(name, ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(HexRun(1023), "a count with no '=' is not the marked one field, so the cut is returned as in 2.11.x");
        next.Should().Be("alive", "no second read split the value across reply lines");
        (await replay.SentCommandsAsync()).Should().Equal(
            [$"GET VARIABLE \"{name}\"", Probe(name), "GET VARIABLE \"CELLMARK\""], "no GET FULL VARIABLE of the value is sent");
    }

    /// <summary>
    /// The captured replies to the count other than the marked one field: two fields (a line feed past byte 1023, and
    /// in a 65000-byte value at byte 64995), four, none (a variable set to nothing, and one never set), the reply of an
    /// Asterisk with <c>func_strings</c> unloaded (<c>200 result=1 (=)</c>), the replies of an Asterisk with
    /// <c>func_uri</c> not loaded (<c>200 result=1 (1)</c> for a value that is not empty, <c>200 result=1 (0)</c> for an
    /// empty one), and, from an earlier run, the <c>200 result=0</c> of an Asterisk with <c>func_strings</c> unloaded to
    /// the count sent as <c>GET VARIABLE "FIELDQTY(V_LFPAST,\\n)"</c>.
    /// </summary>
    public static TheoryData<string, string> CountsNotReadAgain()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in new[] { "probe-two-fields", "probe-65000-bytes", "probe-four-fields", "probe-empty", "probe-unset",
                     "probe-without-func-strings", "probe-without-func-uri", "probe-without-func-uri-empty",
                     "probe-get-variable-form-without-func-strings" })
        {
            foreach (var version in AgiExecCapture.Versions)
                data.Add(kind, version);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CountsNotReadAgain))]
    public async Task GetVariableAsync_ShouldReturnThe1023BytesAndSendNoSecondRead_WhenTheCountIsNotOneField(string probeKind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableWithProbeReplyAsync("reread-2000-bytes", probeKind, version, ct);

        var value = await replay.Channel.GetVariableAsync("V_2K", ct);

        value.Should().Be(HexRun(1023), "only a count of exactly one field is read again");
        (await replay.SentCommandsAsync()).Should().Equal(["GET VARIABLE \"V_2K\"", Probe("V_2K")]);
    }

    public static TheoryData<string> WrittenRepliesWithNoCount() => new(
        "200 result=1 (x)", "200 result=1 (1 )", "200 result=1 (-1)", "200 result=1", "510 Invalid or unknown command",
        "200 result=1 (=01)", "200 result=1 (=1 )", "200 result=1 (= 1)", "200 result=1 (=1) ", "200 result=1 (=1)(=1)");

    [Theory]
    [MemberData(nameof(WrittenRepliesWithNoCount))]
    public async Task GetVariableAsync_ShouldReturnThe1023Bytes_WhenTheCountsReplyCarriesNoCount(string countReply)
    {
        // Written for the test, not captured: replies Asterisk was not seen sending to the count, among them near
        // misses of the marked one field, which only the exact reply 200 result=1 (=1) is.
        var (channel, replies, sent) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(1023)})\n{countReply}\n"));

        var value = await channel.GetVariableAsync("V", TestContext.Current.CancellationToken);

        value.Should().Be(HexRun(1023));
        (await sent()).Should().Equal(["GET VARIABLE \"V\"", Probe("V")]);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldLogOneWarningWithTheNameAndNoValue_WhenItReturnsTheCut(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new CapturingLogger();
        var replay = await OpenWithLoggerAsync(
            await AgiExecCapture.GetVariableFirstReplyWithCountBytesAsync("lf-past-cut", "lf-past-count", version, ct), logger, ct);

        await replay.Channel.GetVariableAsync("V_LFPAST", ct);
        await replay.Channel.GetVariableAsync("CELLMARK", ct);

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToArray();
        warnings.Should().ContainSingle("one warning per cut returned, none for the short read after it")
            .Which.Should().Contain("V_LFPAST").And.Contain("line_feed_fields=2")
            .And.NotContain("0123456789", "the warning carries no part of the value");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldLogAWarningWithNoCount_WhenFuncUriIsNotLoaded(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new CapturingLogger();
        var replay = await OpenWithLoggerAsync(
            await AgiExecCapture.GetVariableFirstReplyWithCountBytesAsync("lf-past-cut", "lf-past-count-without-func-uri", version, ct),
            logger, ct);

        await replay.Channel.GetVariableAsync("V_LFPAST", ct);

        logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).Should().ContainSingle()
            .Which.Should().Contain("V_LFPAST").And.Contain("line_feed_fields=-1", "a count with no '=' is no marked count");
    }

    public static TheoryData<int, bool> NameLengthsAroundTheCountLine() => new() { { 8122, true }, { 8123, false } };

    [Theory]
    [MemberData(nameof(NameLengthsAroundTheCountLine))]
    public async Task GetVariableAsync_ShouldCountOnlyANameWhoseCountLineFits_WhenTheValueIs1023Bytes(int nameBytes, bool counted)
    {
        // Written for the test, not captured: the count's line is 69 bytes plus the name, and Asterisk reads at most 8191
        // bytes as one command, so a longer name is not counted and its cut is returned, as from 2.11.x, instead of the
        // writer refusing the count after the first read went out.
        var name = new string('V', nameBytes);
        var (channel, replies, sent) = Open();
        await WriteAsync(replies, Encoding.UTF8.GetBytes($"200 result=1 ({HexRun(1023)})\n200 result=1 (=1)\n200 result=1 ({HexRun(1500)})\n"));

        var value = await channel.GetVariableAsync(name, TestContext.Current.CancellationToken);

        value.Should().Be(counted ? HexRun(1500) : HexRun(1023));
        (await sent()).Should().Equal(counted
            ? [$"GET VARIABLE \"{name}\"", Probe(name), $"GET FULL VARIABLE \"${{{name}}}\""]
            : [$"GET VARIABLE \"{name}\""]);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldLogNoWarning_WhenTheLongValueIsReadAgainWhole(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new CapturingLogger();
        var replay = await AgiExecCapture.OpenGetVariableWithProbeReplyAsync("reread-2000-bytes", "probe-one-field", version, ct);
        var channel = new AgiChannel(new FastAgiWriter(new Pipe().Writer), replay.Reader, logger);

        var value = await channel.GetVariableAsync("V_2K", ct);

        value.Should().HaveLength(2000);
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    /// <summary>The marked line-feed field count the channel sends before reading a 1023-byte value again.</summary>
    private static string Probe(string name) => $"GET FULL VARIABLE \"${{URIDECODE(%3D)}}${{FIELDQTY({name},${{URIDECODE(%0A)}})}}\"";

    /// <summary>The reply to the count of a value with no line feed, as captured (Recordings, <c>getvar-probe-one-field</c>).</summary>
    private static readonly byte[] OneField = "200 result=1 (=1)\n"u8.ToArray();

    private static async Task<AgiExecCapture.Replay> OpenWithLoggerAsync(byte[] capture, ILogger logger, CancellationToken ct)
    {
        var commands = new Pipe();
        var replies = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await replies.Writer.WriteAsync(capture, ct);
        await replies.Writer.CompleteAsync();
        var reader = new FastAgiReader(replies.Reader);
        await reader.ReadRequestAsync(ct);
        return new AgiExecCapture.Replay(new AgiChannel(new FastAgiWriter(commands.Writer), reader, logger), reader, async () =>
        {
            await commands.Writer.CompleteAsync();
            var read = await commands.Reader.ReadAsync();
            return Encoding.UTF8.GetString(read.Buffer).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        });
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class CapturingLogger : ILogger
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyCollection<LogEntry> Entries => _entries.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue(new LogEntry(logLevel, formatter(state, exception)));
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
