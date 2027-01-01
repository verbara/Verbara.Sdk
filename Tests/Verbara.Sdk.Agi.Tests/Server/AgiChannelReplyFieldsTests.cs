using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// What the SDK makes of the replies Asterisk sends to <c>GET DATA</c>, <c>RECORD FILE</c>, <c>DATABASE GET</c> and
/// <c>RECEIVE TEXT</c>, replayed from the replies a real Asterisk sent (Recordings/agi-exec-reply/README.md, "Digits,
/// recordings, database reads and text"): the fields after the parenthesis reach the caller, a value holding <c>)</c> is
/// kept whole, and the command lines Asterisk refused or cut are sent whole.
/// </summary>
public sealed class AgiChannelReplyFieldsTests
{
    private const string Tone = "/var/lib/asterisk/sounds/celltone";

    /// <summary>The fence a read sends after its command, as <see cref="AgiExecCapture.MaskFences"/> writes it.</summary>
    private const string FenceSent = "GET FULL VARIABLE \"<N>\"";

    /// <summary>The reply to a <c>GET VARIABLE</c> sent next, and the echo of its fence.</summary>
    private const string Alive = $"200 result=1 (alive)\n{AgiExecCapture.Fence}\n";

    public static TheoryData<string> Versions() => [.. AgiExecCapture.Versions];

    // ── GET DATA ────────────────────────────────────────────────────

    /// <summary>
    /// Each captured <c>GET DATA</c> reply, the arguments the capture run sent and what it reads as: the keys typed,
    /// and whether the read ended on its timeout.
    /// </summary>
    public static TheoryData<string, string, int, int, string, bool> DigitReadsByVersion()
    {
        var data = new TheoryData<string, string, int, int, string, bool>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("getdata-timeout-no-digits", version, 300, 1, "", true);       // no key: 200 result= (timeout)
            data.Add("getdata-timeout-after-digits", version, 3000, 4, "12", true); // 1 2, then nothing: 200 result=12 (timeout)
            data.Add("getdata-max-digits", version, 3000, 4, "1234", false);        // 1 2 3 4: 200 result=1234
            data.Add("getdata-hash-after-digits", version, 3000, 4, "12", false);   // 1 2 #: 200 result=12
            data.Add("getdata-hash-alone", version, 3000, 4, "", false);            // # alone: 200 result=
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(DigitReadsByVersion))]
    public async Task GetDataAsync_ShouldReturnTheDigitsAndWhetherItTimedOut_WhenAsteriskRepliesWithDigits(
        string kind, string version, int timeout, int maxDigits, string digits, bool timedOut)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenReplyAsync(kind, version, ct);

        var result = await replay.Channel.GetDataAsync(Tone, timeout, maxDigits, ct);

        result.Should().Be(new AgiDigitsResult(digits, timedOut));
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal($"GET DATA \"{Tone}\" {timeout} {maxDigits}", FenceSent);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetDataAsync_ShouldSendTheMaximumWithTimeoutZero_WhenNoTimeoutIsGiven(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenReplyAsync("getdata-max-digits-no-timeout", version, ct);

        var result = await replay.Channel.GetDataAsync(Tone, timeout: 0, maxDigits: 2, ct);

        result.Should().Be(new AgiDigitsResult("12", false), "the keys 1 2 3 were sent and Asterisk stopped at the maximum of 2");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            [$"GET DATA \"{Tone}\" 0 2", FenceSent], "the maximum is honoured with timeout 0, so it is not dropped");
    }

    [Fact]
    public async Task GetDataAsync_ShouldSendTheFileAlone_WhenNeitherTimeoutNorMaximumIsGiven()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"200 result= (timeout)\n{AgiExecCapture.Fence}\n", ct);

        await replay.Channel.GetDataAsync("f", cancellationToken: ct);

        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("GET DATA \"f\"", FenceSent);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetDataAsync_ShouldThrowAgiException_WhenTheFileCannotBePlayed(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenReplyAsync("getdata-missing-file", version, ct);

        var act = async () => await replay.Channel.GetDataAsync("/var/lib/asterisk/sounds/nosuch", 300, 1, ct);

        (await act.Should().ThrowExactlyAsync<AgiException>("Asterisk replies 200 result=-1, which carries no digits"))
            .Which.Message.Should().Contain("200 result=-1").And.Contain("/var/lib/asterisk/sounds/nosuch")
            .And.Contain("could not play the file, or the channel hung up", "the message names what -1 means, not only that no digits came");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("GET DATA \"/var/lib/asterisk/sounds/nosuch\" 300 1", FenceSent);
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task GetDataAsync_ShouldThrowAndLeaveTheChannelInStep_WhenTheChannelHangsUpDuringTheRead(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        // 200 result=-1 and HANGUP in one write, as in 6 of 30 sessions, then the echo of the read's fence, then the reply
        // to GET VARIABLE CELLMARK and the echo of its own fence.
        var replay = await AgiExecCapture.OpenReplyAsync("getdata-hangup", version, ct);

        var act = async () => await replay.Channel.GetDataAsync(Tone, 5000, 4, ct);

        (await act.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain("200 result=-1");
        replay.Channel.HangupNoticeReceived.Should().BeTrue("the notice came before the echo, which the digits read read");
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive", "the notice is not read as the next reply");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("200 result=0 endpos=800")]
    [InlineData("200 result=12 (dtmf)")]
    [InlineData("200 result=12 (timeout) endpos=0")]
    [InlineData("200 result=-1 (timeout)")]
    [InlineData("200 result=1 2")]
    [InlineData("200 result")]
    [InlineData("510 Invalid or unknown command")]
    public async Task GetDataAsync_ShouldThrowAgiExceptionWithTheLine_WhenTheReplyHasAnotherShape(string line)
    {
        // Written for the test, not captured: shapes GET DATA was not measured sending. A 200 is followed by the echo.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            line.StartsWith("200 ", StringComparison.Ordinal) ? $"{line}\n{AgiExecCapture.Fence}\n{Alive}" : $"{line}\n{Alive}", ct);

        var act = async () => await replay.Channel.GetDataAsync("f", cancellationToken: ct);

        (await act.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain(line);
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive", "the reply was read whole: the channel is in step");
    }

    [Fact]
    public async Task GetDataAsync_ShouldReadTheDigitZero_WhenTheReplyIsResultZero()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"200 result=0\n{AgiExecCapture.Fence}\n", ct);

        (await replay.Channel.GetDataAsync("f", cancellationToken: ct)).Should().Be(new AgiDigitsResult("0", false));
    }

    [Theory]
    [InlineData("200 result=1*2", "1*2")]
    [InlineData("200 result=*#0 (timeout)", "*#0")]
    [InlineData("200 result=ABCD", "ABCD")]
    public async Task GetDataAsync_ShouldReturnStarAndLetterKeysAsDigits_WhenTheReplyCarriesThem(string line, string digits)
    {
        // Written for the test, not captured: the keys measured were 1 to 4 and #; * and A-D are DTMF keys too.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"{line}\n{AgiExecCapture.Fence}\n", ct);

        (await replay.Channel.GetDataAsync("f", cancellationToken: ct)).Digits.Should().Be(digits);
    }

    [Fact]
    public async Task GetDataAsync_ShouldThrowAgiHangupException_WhenAsteriskRepliesWithStatus511()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("511 Command Not Permitted on a dead channel or intercept routine\n", ct);

        var act = async () => await replay.Channel.GetDataAsync("f", cancellationToken: ct);

        await act.Should().ThrowExactlyAsync<AgiHangupException>();
    }

    [Theory]
    [InlineData(null, 2, "GET DATA \"f\" 0 2")]
    [InlineData(null, null, "GET DATA \"f\"")]
    [InlineData(null, 0, "GET DATA \"f\"")]
    [InlineData(null, -1, "GET DATA \"f\"")]
    [InlineData(3000L, null, "GET DATA \"f\" 3000")]
    [InlineData(3000L, 4, "GET DATA \"f\" 3000 4")]
    public void GetDataCommand_ShouldSendTheMaximumOnlyWhenPositive_WhenTimeoutAndMaximumVary(long? timeout, int? maxDigits, string expected)
    {
        new GetDataCommand { File = "f", Timeout = timeout, MaxDigits = maxDigits }.BuildCommand().Should().Be(expected);
    }

    // ── RECORD FILE ─────────────────────────────────────────────────

    /// <summary>
    /// Each captured <c>RECORD FILE</c> reply and the reason and end position read from it. The session each file was
    /// taken from fixes the values that varied between sessions: the <c>endpos</c> with a tone recorded until the
    /// timeout (8160 in 29 of 30 sessions, 8000 in one) and the <c>result=</c> of a <c>(timeout)</c>, which is not a
    /// code.
    /// </summary>
    public static TheoryData<string, string, string, string?, long?> RecordingsByVersion()
    {
        var data = new TheoryData<string, string, string, string?, long?>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("recordfile-no-sound", version, "0", "timeout", 0);
            data.Add("recordfile-sound-until-timeout", version, version == "22.12.0" ? "1" : "0", "timeout", version == "24.0.0" ? 8000 : 8160);
            data.Add("recordfile-dtmf", version, "35", "dtmf", 0);
            data.Add("recordfile-no-format", version, "-1", "writefile", null);
            data.Add("recordfile-silence", version, version == "24.0.0" ? "1990" : "1992", "timeout", 8160);
            data.Add("recordfile-key-during-beep", version, "35", "randomerror", 0);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RecordingsByVersion))]
    public async Task RecordFileReason_ShouldReadTheReasonAndEndPosition_WhenTheReplyCarriesThem(
        string kind, string version, string result, string? reason, long? endPosition)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenReplyAsync(kind, version, ct);

        var reply = await replay.Channel.SendCommandAsync(
            new RecordFileCommand { File = "/tmp/cellrec/r", Format = "ulaw", EscapeDigits = "#", Timeout = 3000 }, ct);

        reply.Result.Should().Be(result);
        reply.RecordFileReason.Should().Be(reason);
        reply.RecordFileEndPosition.Should().Be(endPosition);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task RecordFileReason_ShouldReadHangup_WhenTheChannelHangsUpDuringTheRecording(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenReplyAsync("recordfile-hangup", version, ct);

        var reply = await replay.Channel.SendCommandAsync(
            new RecordFileCommand { File = "/tmp/cellrec/r3", Format = "ulaw", EscapeDigits = "#", Timeout = 5000 }, ct);

        reply.RecordFileReason.Should().Be("hangup");
        reply.RecordFileEndPosition.Should().Be(0);
        reply.ResultAsInt.Should().Be(-1);
        (await replay.Channel.GetVariableAsync("CELLMARK", ct)).Should().Be("alive", "the HANGUP notice is not read as the next reply");
        replay.Channel.HangupNoticeReceived.Should().BeTrue();
    }

    [Theory]
    [InlineData("200 result=-1", null, null)]
    [InlineData("200 result=0 endpos=800", null, 800L)]
    [InlineData("200 result=0 (timeout)", "timeout", null)]
    [InlineData("200 result=0 (timeout) endpos=0\r", "timeout", 0L)]
    [InlineData("200 result=1 (a)b)", null, null)]
    [InlineData("200 result=1 (speech) endpos=0 results=1 score0=900 text0=\"hello world\" grammar0=g1", null, null)]
    [InlineData("200 result=x (timeout) endpos=0", null, null)]
    [InlineData("200 result= (timeout)", null, null)]
    [InlineData("200 result=0 (time out) endpos=0", null, null)]
    [InlineData("200 result=0 () endpos=0", null, null)]
    [InlineData("200 result=0 (timeout) endpos=", null, null)]
    [InlineData("200 result=0 (timeout) endpos=x", null, null)]
    [InlineData("200 result=0 (timeout)  endpos=0", null, null)]
    [InlineData("200 result=0 endpos=0 (timeout)", null, null)]
    [InlineData("200 result=0 (timeout) endpos=-1", "timeout", -1L)]
    [InlineData("510 Invalid or unknown command", null, null)]
    [InlineData("520 result=0 (timeout) endpos=0", null, null)]
    [InlineData("", null, null)]
    public void RecordFileReason_ShouldReadOnlyTheRecordFileShape_WhenTheLineHasAnyOtherShape(
        string line, string? reason, long? endPosition)
    {
        var reply = AgiReply.Parse(line);

        reply.RecordFileReason.Should().Be(reason);
        reply.RecordFileEndPosition.Should().Be(endPosition);
    }

    [Fact]
    public void Extra_ShouldKeepItsFirstParenthesisCut_WhenFieldsFollowTheParenthesis()
    {
        AgiReply.Parse("200 result=1 (timeout) endpos=5").Extra.Should().Be("timeout");
        AgiReply.Parse("200 result=1 (a)b)").Extra.Should().Be("a");
    }

    // ── DATABASE GET ────────────────────────────────────────────────

    public static TheoryData<string, string, string, string?> DatabaseReadsByVersion()
    {
        var data = new TheoryData<string, string, string, string?>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add("dbget-missing-key", version, "nokey", null);
            data.Add("dbget-empty", version, "e", string.Empty);
            data.Add("dbget-zero", version, "z", "0");
            data.Add("dbget-closing-parenthesis", version, "p", "a)b");
            data.Add("dbget-4096-bytes", version, "l", HexRun(4096));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(DatabaseReadsByVersion))]
    public async Task DatabaseGetAsync_ShouldReturnTheWholeValueOrNull_WhenAsteriskReplies(
        string kind, string version, string key, string? expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenReplyAsync(kind, version, ct);

        var value = await replay.Channel.DatabaseGetAsync("cellf", key, ct);

        value.Should().Be(expected);
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal($"DATABASE GET \"cellf\" \"{key}\"", "GET FULL VARIABLE \"<N>\"");
    }

    [Theory]
    [InlineData("200 result=-1")]
    [InlineData("200 result=2")]
    [InlineData("200 result=1")]
    [InlineData("200 result=0 (x)")]
    [InlineData("510 Invalid or unknown command")]
    public async Task DatabaseGetAsync_ShouldThrowAgiExceptionWithTheLine_WhenTheReplyIsNotAValueOrNoValue(string line)
    {
        // Written for the test, not captured: Asterisk sends result=-1 only when it cannot allocate the value's buffer.
        // A 200 is followed by the fence's echo.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            line.StartsWith("200 ", StringComparison.Ordinal) ? $"{line}\n{AgiExecCapture.Fence}\n" : line + "\n", ct);

        var act = async () => await replay.Channel.DatabaseGetAsync("f", "k", ct);

        (await act.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain(line);
    }

    [Fact]
    public async Task DatabaseGetAsync_ShouldReturnTheWholeValue_WhenTheValueHoldsALineFeedAfterAParenthesis()
    {
        // Written for the test from the documented shape: the value a)x LF b arrives as two reply lines, then the
        // fence's echo. Read one line per reply, b) would be the next command's reply.
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"200 result=1 (a)x\nb)\n{AgiExecCapture.Fence}\n200 result=0\n", ct);

        var value = await replay.Channel.DatabaseGetAsync("f", "k", ct);
        var next = await replay.Channel.SendCommandAsync("NOOP", ct);

        value.Should().Be("a)x\nb", "every line before the fence's echo is the value");
        next.RawLine.Should().Be("200 result=0", "the next command reads its own reply");
    }

    [Fact]
    public async Task DatabaseGetAsync_ShouldThrowAgiHangupException_WhenAsteriskRepliesWithStatus511()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("511 Command Not Permitted on a dead channel or intercept routine\n", ct);

        var act = async () => await replay.Channel.DatabaseGetAsync("f", "k", ct);

        await act.Should().ThrowExactlyAsync<AgiHangupException>("a 511 reply is a hang-up for every command");
        (await replay.SentCommandsAsync()).Should().Equal(["DATABASE GET \"f\" \"k\""], "no value follows a refusal, so no fence is sent");
    }

    [Fact]
    public async Task DatabaseGetAsync_ShouldSendFamilyAndKeyQuotedAndEscaped_WhenTheyHoldASpaceOrAQuote()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"200 result=0\n{AgiExecCapture.Fence}\n", ct);

        await replay.Channel.DatabaseGetAsync("vsdk fam", "k\"1\\x", ct);

        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("DATABASE GET \"vsdk fam\" \"k\\\"1\\\\x\"", "GET FULL VARIABLE \"<N>\"");
    }

    [Fact]
    public async Task DatabaseGetAsync_ShouldThrowArgumentNullException_WhenFamilyOrKeyIsNull()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=0\n", ct);

        var family = async () => await replay.Channel.DatabaseGetAsync(null!, "k", ct);
        var key = async () => await replay.Channel.DatabaseGetAsync("f", null!, ct);

        (await family.Should().ThrowExactlyAsync<ArgumentNullException>()).Which.ParamName.Should().Be("family");
        (await key.Should().ThrowExactlyAsync<ArgumentNullException>()).Which.ParamName.Should().Be("key");
        (await replay.SentCommandsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task DatabaseGetAsync_ShouldThrowNotSupportedException_WhenTheImplementationDoesNotDeclareIt()
    {
        IAgiChannel channel = new ChannelWithoutDatabaseRead();

        var act = async () => await channel.DatabaseGetAsync("f", "k", TestContext.Current.CancellationToken);

        (await act.Should().ThrowExactlyAsync<NotSupportedException>()).Which.Message.Should().Contain("DatabaseGetAsync");
    }

    // ── RECEIVE TEXT ────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task ReceiveTextCommand_ShouldBeRefusedWithAUsageBlock_WhenSentWithoutATimeout(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenReplyAsync("receivetext-no-timeout", version, ct);

        var reply = await replay.Channel.SendCommandAsync("RECEIVE TEXT", ct);

        reply.StatusCode.Should().Be(520, "Asterisk refuses RECEIVE TEXT without its timeout argument");
    }

    [Theory]
    [InlineData(null, "RECEIVE TEXT 0")]
    [InlineData(0, "RECEIVE TEXT 0")]
    [InlineData(3000, "RECEIVE TEXT 3000")]
    public void ReceiveTextCommand_ShouldAlwaysSendATimeout_WhenBuilt(int? timeout, string expected)
    {
        new ReceiveTextCommand { Timeout = timeout }.BuildCommand().Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task ReceiveTextCommand_ShouldReadMinusOne_WhenAsteriskReceivedATextMessageOverPjsip(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        // A SIP MESSAGE carrying a)b reached the AGI leg, answered 202, about 300 ms into a 3000 ms wait.
        var replay = await AgiExecCapture.OpenReplyAsync("receivetext-sip-message", version, ct);

        var reply = await replay.Channel.SendCommandAsync(new ReceiveTextCommand { Timeout = 3000 }, ct);

        reply.ResultAsInt.Should().Be(-1);
        reply.Extra.Should().BeNull();
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("RECEIVE TEXT 3000", FenceSent);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task ReceiveTextCommand_ShouldReadMinusOne_WhenNoTextArrivesBeforeTheTimeout(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        // Nothing was sent to the channel during a 1000 ms wait; the reply came when the wait ran out.
        var replay = await AgiExecCapture.OpenReplyAsync("receivetext-nothing-sent", version, ct);

        var reply = await replay.Channel.SendCommandAsync(new ReceiveTextCommand { Timeout = 1000 }, ct);

        reply.ResultAsInt.Should().Be(-1);
        reply.Extra.Should().BeNull();
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal("RECEIVE TEXT 1000", FenceSent);
    }

    private sealed class ChannelWithoutDatabaseRead : IAgiChannel
    {
        public ValueTask AnswerAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask HangupAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default) => new((string?)null);
        public ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default) => new('\0');
        public ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default) => new(new AgiDigitsResult("", false));
        public ValueTask<int> ExecAsync(string application, string args = "", CancellationToken cancellationToken = default) => new(0);
    }

    /// <summary>The hex digits 0 to f, repeated, as the dialplan built the captured values.</summary>
    private static string HexRun(int length) =>
        string.Create(length, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = (char)(i % 16 < 10 ? '0' + (i % 16) : 'a' + (i % 16) - 10);
        });
}
