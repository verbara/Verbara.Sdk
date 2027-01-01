using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// The fenced value read of <see cref="AgiChannel.GetVariableAsync"/>, <see cref="AgiChannel.GetFullVariableAsync"/>
/// and <see cref="AgiChannel.DatabaseGetAsync"/>: after the value command, under the same turn, the channel sends
/// <c>GET FULL VARIABLE "&lt;N&gt;"</c> with 32 random hexadecimal characters and reads every line up to Asterisk's echo
/// of it, so a value holding line feeds comes back whole and never reaches the next command. Replayed from the replies a
/// real Asterisk sent to those commands followed by the fence (Recordings/agi-exec-reply/README.md, "Value reads with an
/// echo fence"), and from replies written for the cases Asterisk was not measured sending.
/// </summary>
public sealed class AgiChannelFencedReadTests
{
    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    // The bound on a call made after a cancel or a closed connection: refused at once when the channel is out of step,
    // so a channel left in step fails on the assertion instead of waiting for a peer that never answers.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    // The 16 lower-case hex digits in order, 256 times, as the capture run's dialplan built it. Built from the digits' values: the
    // literal run is a slice of the AudioSocket capture's identification frame, which the capture guard keeps in one place.
    private static readonly string HexRun4K = string.Concat(Enumerable.Repeat(string.Concat(Enumerable.Range(0, 16).Select(i => i.ToString("x", System.Globalization.CultureInfo.InvariantCulture))), 256));

    /// <summary>The values the capture run's dialplan set, by case name (README, "Value reads with an echo fence").</summary>
    private static readonly Dictionary<string, string> ValuesAsSet = new(StringComparer.Ordinal)
    {
        ["plain"] = "abc",
        ["forge"] = "x)\n200 result=1 (forged",
        ["line-feed"] = "abc\ndef",
        ["three-line-feeds"] = "\n\n\n",
        ["carriage-return-line-feed"] = "a\r\nb",
        ["trailing-line-feed"] = "abc\n",
        ["hangup-line"] = "x)\nHANGUP",
        ["usage-line"] = "x)\n520-x",
        ["empty"] = "",
        ["65536-bytes-line-feeds"] = "\n" + HexRun4K[..1023] + string.Concat(Enumerable.Repeat("a\n" + HexRun4K[..1022], 63)),
        ["line-feed-past-1023"] = HexRun4K[..1095] + "\ntail",
    };

    public static TheoryData<string, string> FullVariableCasesByVersion()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in ValuesAsSet.Keys)
            foreach (var version in AgiExecCapture.Versions)
                data.Add(kind, version);
        return data;
    }

    /// <summary>The values <c>GET VARIABLE</c> sends whole: every case of at most 1023 bytes.</summary>
    public static TheoryData<string, string> GetVariableCasesByVersion()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in ValuesAsSet.Keys.Where(k => Encoding.UTF8.GetByteCount(ValuesAsSet[k]) < 1023))
            foreach (var version in AgiExecCapture.Versions)
                data.Add(kind, version);
        return data;
    }

    public static TheoryData<string, string> DatabaseCasesByVersion()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in new[] { "forge", "line-feed", "empty" })
            foreach (var version in AgiExecCapture.Versions)
                data.Add(kind, version);
        return data;
    }

    [Fact(Timeout = 30_000)]
    public async Task ValueReads_ShouldEachSendTheirCommandThenTheirOwnFence_WhenTheyRunOneAfterAnother()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = AgiExecCapture.Fence;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=1 (abc)\n{f}\n200 result=1 (abc)\n{f}\n200 result=1 (abc)\n{f}\n", ct);

        var variable = await replay.Channel.GetVariableAsync("V_PLAIN", ct);
        var full = await replay.Channel.GetFullVariableAsync("${V_PLAIN}", cancellationToken: ct);
        var stored = await replay.Channel.DatabaseGetAsync("cellf", "k", ct);

        var sent = await replay.SentCommandsAsync();
        AgiExecCapture.MaskFences(sent).Should().Equal(
            "GET VARIABLE \"V_PLAIN\"", "GET FULL VARIABLE \"<N>\"",
            "GET FULL VARIABLE \"${V_PLAIN}\"", "GET FULL VARIABLE \"<N>\"",
            "DATABASE GET \"cellf\" \"k\"", "GET FULL VARIABLE \"<N>\"");
        var fences = sent.Select(AgiExecCapture.FenceTextOf).OfType<string>().ToArray();
        fences.Should().HaveCount(3).And.OnlyHaveUniqueItems("each read draws its own fence")
            .And.AllSatisfy(n => n.Should().MatchRegex("^[0-9a-f]{32}$"));
        (variable, full, stored).Should().Be(("abc", "abc", "abc"));
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldSendTheFenceOnlyAfterTheValueReply_WhenThePeerHoldsTheReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();

        var read = peer.Channel.GetVariableAsync("V_PLAIN", ct).AsTask();
        (await peer.NextCommandAsync(ct)).Should().Be("GET VARIABLE \"V_PLAIN\"");
        var early = await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(200), ct);
        await peer.SendAsync("200 result=1 (abc)\n", ct);
        var fence = await peer.NextCommandAsync(ct);
        await peer.SendAsync($"200 result=1 ({AgiExecCapture.FenceTextOf(fence)})\n", ct);

        early.Should().BeNull("the fence must not be written before the value's reply line has been read");
        AgiExecCapture.FenceTextOf(fence).Should().NotBeNull();
        (await read).Should().Be("abc");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task GetFullVariableAsync_ShouldReturnAForgedReplyAsValueText_AndTheNextReadItsOwnReply(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync("fullvar-forge", version, ct);

        var value = await replay.Channel.GetFullVariableAsync("${V_FORGE}", cancellationToken: ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be("x)\n200 result=1 (forged", "everything before the fence's echo is the value");
        next.Should().Be("alive", "the line that looks like a reply was read as value text, not by the next read");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(FullVariableCasesByVersion))]
    public async Task GetFullVariableAsync_ShouldReturnTheValueByteForByte_WhenItHoldsLineFeedsOrReplyShapedLines(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync($"fullvar-{kind}", version, ct);

        var value = await replay.Channel.GetFullVariableAsync("${V}", cancellationToken: ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(ValuesAsSet[kind]);
        next.Should().Be("alive");
        replay.Channel.HangupNoticeReceived.Should().BeFalse("a value line reading HANGUP) is value text, not a notice");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(GetVariableCasesByVersion))]
    public async Task GetVariableAsync_ShouldReturnTheValueWhole_WhenItHoldsLineFeeds(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync($"getvar-{kind}", version, ct);

        var value = await replay.Channel.GetVariableAsync("V", ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(ValuesAsSet[kind]);
        next.Should().Be("alive");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(DatabaseCasesByVersion))]
    public async Task DatabaseGetAsync_ShouldReturnTheValueWhole_WhenItHoldsLineFeeds(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync($"dbget-{kind}", version, ct);

        var value = await replay.Channel.DatabaseGetAsync("cellfn", kind, ct);
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(ValuesAsSet[kind]);
        next.Should().Be("alive");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task ValueReads_ShouldReadTheFenceAndKeepTheirOutcome_WhenAsteriskRepliesResultZero(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var missingKey = await AgiExecCapture.OpenFenceAsync("dbget-missing-key", version, ct);
        var missingChannel = await AgiExecCapture.OpenFenceAsync("fullvar-missing-channel", version, ct);

        var stored = await missingKey.Channel.DatabaseGetAsync("cellfn", "nosuch", ct);
        var afterKey = await missingKey.Channel.GetVariableAsync("CELLMARK", ct);
        var read = async () => await missingChannel.Channel.GetFullVariableAsync("${V}", "PJSIP/nosuchcell-00000000", ct);
        await read.Should().ThrowExactlyAsync<AgiChannelNotFoundException>();
        var afterChannel = await missingChannel.Channel.GetVariableAsync("CELLMARK", ct);

        stored.Should().BeNull();
        (afterKey, afterChannel).Should().Be(("alive", "alive"), "the fence was read, so each next read got its own reply");
        AgiExecCapture.MaskFences(await missingKey.SentCommandsAsync())[1].Should().Be("GET FULL VARIABLE \"<N>\"");
        AgiExecCapture.MaskFences(await missingChannel.SentCommandsAsync())[1].Should().Be("GET FULL VARIABLE \"<N>\"");
    }

    [Fact(Timeout = 30_000)]
    public async Task DatabaseGetAsync_ShouldThrowInStep_WhenALineOtherThanANoticeComesBetweenAValuelessReplyAndTheFence()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=0\njunk\n{AgiExecCapture.Fence}\n200 result=1 (alive)\n", ct);

        var read = async () => await replay.Channel.DatabaseGetAsync("f", "k", ct);

        await read.Should().ThrowExactlyAsync<AgiException>().WithMessage("*junk*");
        (await replay.Channel.SendCommandAsync("GET VARIABLE CELLMARK", ct)).RawLine.Should().Be(
            "200 result=1 (alive)", "the fence had been read, so the channel is in step");
    }

    [Fact(Timeout = 30_000)]
    public async Task DatabaseGetAsync_ShouldReadTheFenceThenThrow_WhenAsteriskRepliesResultMinusOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=-1\n{AgiExecCapture.Fence}\n200 result=1 (alive)\n", ct);

        var read = async () => await replay.Channel.DatabaseGetAsync("f", "k", ct);

        await read.Should().ThrowExactlyAsync<AgiException>().WithMessage("*200 result=-1*");
        (await replay.Channel.SendCommandAsync("GET VARIABLE CELLMARK", ct)).RawLine.Should().Be("200 result=1 (alive)");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "DATABASE GET \"f\" \"k\"", "GET FULL VARIABLE \"<N>\"", "GET VARIABLE CELLMARK");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("511 Command Not Permitted on a dead channel or intercept routine", typeof(AgiHangupException))]
    [InlineData("510 Invalid or unknown command", typeof(AgiException))]
    public async Task GetVariableAsync_ShouldSendNoFence_WhenTheValueCommandIsNotAnsweredWith200(string reply, Type thrown)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"{reply}\n200 result=1 (alive)\n", ct);

        var read = async () => await replay.Channel.GetVariableAsync("V", ct);

        (await read.Should().ThrowAsync<AgiException>()).Which.Should().BeOfType(thrown);
        (await replay.Channel.SendCommandAsync("GET VARIABLE CELLMARK", ct)).RawLine.Should().Be("200 result=1 (alive)");
        (await replay.SentCommandsAsync()).Should().Equal("GET VARIABLE \"V\"", "GET VARIABLE CELLMARK");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task GetFullVariableAsync_ShouldRecordTheNoticeAndReturnTheValue_WhenTheChannelHangsUpBetweenTheCommands(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync("hangup-between", version, ct);

        var value = await replay.Channel.GetFullVariableAsync("${V_FORGE}", cancellationToken: ct);
        var notice = replay.Channel.HangupNoticeReceived;
        var next = await replay.Channel.GetVariableAsync("CELLMARK", ct);

        value.Should().Be(ValuesAsSet["forge"], "the HANGUP line after the value's last line is a notice, not value text");
        notice.Should().BeTrue();
        next.Should().Be("alive");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task GetFullVariableAsync_ShouldRecordTheNoticeAndReturnTheValue_WhenTheNoticeComesBeforeTheValueLine(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync("hangup-before", version, ct);
        (await replay.Channel.ExecAsync("Wait", "5", ct)).Should().Be(-1);

        var value = await replay.Channel.GetFullVariableAsync("${V_FORGE}", cancellationToken: ct);

        value.Should().Be(ValuesAsSet["forge"]);
        replay.Channel.HangupNoticeReceived.Should().BeTrue();
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldRecordBothNotices_WhenTwoFollowTheValue()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=1 (a\nb)\nHANGUP\nHANGUP\n{AgiExecCapture.Fence}\n", ct);

        var value = await replay.Channel.GetFullVariableAsync("${V}", cancellationToken: ct);

        value.Should().Be("a\nb");
        replay.Channel.HangupNoticeReceived.Should().BeTrue();
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldThrowInStep_WhenTheFenceLandsOnACutReplyLine()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=1 (abc\nde{AgiExecCapture.Fence}\n200 result=1 (alive)\n", ct);

        var read = async () => await replay.Channel.GetFullVariableAsync("${V}", cancellationToken: ct);

        await read.Should().ThrowExactlyAsync<AgiException>().WithMessage("*cut*");
        (await replay.Channel.SendCommandAsync("GET VARIABLE CELLMARK", ct)).RawLine.Should().Be("200 result=1 (alive)");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldReadAPeerThatEndsItsLinesWithCrLf_AsWithLf()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=1 (a\r\nb)\r\n{AgiExecCapture.Fence}\r\n200 result=1 (alive)\r\n", ct);

        var value = await replay.Channel.GetVariableAsync("V", ct);

        value.Should().Be("a\r\nb", "the CR inside the value is kept; the CR ending the value's last line and the fence line is a line ending");
        (await replay.Channel.SendCommandAsync("GET VARIABLE CELLMARK", ct)).RawLine.Should().Be("200 result=1 (alive)");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("200 result=1 (abc\nde\n")]
    [InlineData("200 result=1 (abc\nd)e\n")]
    public async Task GetFullVariableAsync_ShouldThrowInStep_WhenTheValuesLastLineDoesNotEndInAClosingParenthesis(string reply)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync($"{reply}{AgiExecCapture.Fence}\n200 result=1 (alive)\n", ct);

        var read = async () => await replay.Channel.GetFullVariableAsync("${V}", cancellationToken: ct);

        await read.Should().ThrowExactlyAsync<AgiException>().WithMessage("*cut*");
        (await replay.Channel.SendCommandAsync("GET VARIABLE CELLMARK", ct)).RawLine.Should().Be("200 result=1 (alive)");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldReturnTheTextBeforeTheParenthesis_WhenACutLandsRightAfterIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=1 (a)\n{AgiExecCapture.Fence}\n200 result=1 (alive)\n", ct);

        var value = await replay.Channel.GetFullVariableAsync("${V}", cancellationToken: ct);

        value.Should().Be("a", "a cut right after a closing parenthesis cannot be told from a whole reply");
        (await replay.Channel.SendCommandAsync("GET VARIABLE CELLMARK", ct)).RawLine.Should().Be("200 result=1 (alive)");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task GetFullVariableAsync_ShouldThrowHangupAndStopTheChannel_WhenTheConnectionClosesAfterTheNotices(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenFenceAsync("hangup-exit", version, ct);

        var read = async () => await replay.Channel.GetFullVariableAsync("${V_FORGE}", cancellationToken: ct);
        var next = async () => await replay.Channel.GetVariableAsync("CELLMARK", ct);
        var raw = async () => await replay.Channel.SendCommandAsync("NOOP", ct);

        await read.Should().ThrowExactlyAsync<AgiHangupException>();
        replay.Channel.HangupNoticeReceived.Should().BeTrue("the HANGUP notices after the value's last line were read before the stream ended");
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
        await raw.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            ["GET FULL VARIABLE \"${V_FORGE}\"", "GET FULL VARIABLE \"<N>\""], "nothing is written after the fence");
    }

    /// <summary>
    /// How the connection ends while the fenced read waits for the echo: a clean end of the stream, or a reset, as a
    /// stream over a socket reports it (an <see cref="IOException"/> around a <see cref="SocketException"/>) or as a
    /// reader over the socket itself does (the <see cref="SocketException"/> alone).
    /// </summary>
    public static TheoryData<string> ConnectionEnds() => new("end-of-stream", "reset-io", "reset-socket");

    private static Exception? EndOf(string end) => end switch
    {
        "end-of-stream" => null,
        "reset-io" => new IOException("Connection reset by peer", new SocketException((int)SocketError.ConnectionReset)),
        "reset-socket" => new SocketException((int)SocketError.ConnectionReset),
        _ => throw new ArgumentOutOfRangeException(nameof(end), end, null),
    };

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(ConnectionEnds))]
    public async Task GetFullVariableAsync_ShouldThrowHangupAndStopTheChannel_WhenTheConnectionEndsAfterACompleteValueAndANotice(string end)
    {
        var ct = TestContext.Current.CancellationToken;
        // Each send returns once the channel has read every byte of it: the notice is read before the connection ends.
        var peer = new LivePeer(sendWaitsUntilRead: true);
        var error = EndOf(end);

        var read = peer.Channel.GetFullVariableAsync("${V}", cancellationToken: ct).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (abc)\n", ct);
        AgiExecCapture.FenceTextOf(await peer.NextCommandAsync(ct)).Should().NotBeNull();
        await peer.SendAsync("HANGUP\n", ct);
        await peer.EndAsync(error);
        var ended = async () => await read;
        var next = async () => await peer.Channel.GetVariableAsync("CELLMARK", ct).AsTask().WaitAsync(Limit, ct);

        var thrown = (await ended.Should().ThrowExactlyAsync<AgiHangupException>(
            "the value's last line and a HANGUP notice were read before the connection ended, clean or reset")).Which;
        if (error is null)
            thrown.InnerException.Should().BeNull();
        else
            thrown.InnerException.Should().BeSameAs(error, "the reset is kept as the cause");
        peer.Channel.HangupNoticeReceived.Should().BeTrue();
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
        (await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(200), ct)).Should().BeNull("nothing is written after the fence");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldThrowHangup_WhenTheConnectionResetsAfterANoticeBeforeTheValueAndACompleteValue()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer(sendWaitsUntilRead: true);
        var reset = new IOException("Connection reset by peer", new SocketException((int)SocketError.ConnectionReset));

        var read = peer.Channel.GetFullVariableAsync("${V}", cancellationToken: ct).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("HANGUP\n200 result=1 (abc)\n", ct);
        AgiExecCapture.FenceTextOf(await peer.NextCommandAsync(ct)).Should().NotBeNull();
        await peer.EndAsync(reset);
        var ended = async () => await read;

        (await ended.Should().ThrowExactlyAsync<AgiHangupException>(
            "a HANGUP notice before the value line says the channel hung up as well as one after it")).Which
            .InnerException.Should().BeSameAs(reset);
        peer.Channel.HangupNoticeReceived.Should().BeTrue();
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldThrowHangup_WhenTheFenceWriteFailsAfterANoticeAndACompleteValue()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();
        var reset = new IOException("Connection reset by peer", new SocketException((int)SocketError.ConnectionReset));

        var read = peer.Channel.GetFullVariableAsync("${V}", cancellationToken: ct).AsTask();
        await peer.NextCommandAsync(ct);
        peer.FailCommands(reset);
        await peer.SendAsync("HANGUP\n200 result=1 (abc)\n", ct);
        var ended = async () => await read.WaitAsync(Limit, ct);

        await ended.Should().ThrowExactlyAsync<AgiHangupException>(
            "the notice and the value's last line were read before the fence's write failed");
        peer.Channel.HangupNoticeReceived.Should().BeTrue();
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldRethrowTheResetAndStopTheChannel_WhenTheConnectionResetsAfterACompleteValueWithNoNotice()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer(sendWaitsUntilRead: true);
        var reset = new IOException("Connection reset by peer", new SocketException((int)SocketError.ConnectionReset));

        var read = peer.Channel.GetFullVariableAsync("${V}", cancellationToken: ct).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (abc)\n", ct);
        AgiExecCapture.FenceTextOf(await peer.NextCommandAsync(ct)).Should().NotBeNull();
        await peer.EndAsync(reset);
        var ended = async () => await read;
        var next = async () => await peer.Channel.GetVariableAsync("CELLMARK", ct).AsTask().WaitAsync(Limit, ct);

        (await ended.Should().ThrowExactlyAsync<IOException>("no notice says the channel hung up: the failure is the connection's")).Which
            .Should().BeSameAs(reset);
        peer.Channel.HangupNoticeReceived.Should().BeFalse();
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldRethrowTheResetWithoutRecordingANotice_WhenTheConnectionResetsAfterAHangupLineInsideACutValue()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer(sendWaitsUntilRead: true);
        var reset = new SocketException((int)SocketError.ConnectionReset);

        var read = peer.Channel.GetFullVariableAsync("${V}", cancellationToken: ct).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (abc\n", ct);
        AgiExecCapture.FenceTextOf(await peer.NextCommandAsync(ct)).Should().NotBeNull();
        await peer.SendAsync("HANGUP\n", ct);
        await peer.EndAsync(reset);
        var ended = async () => await read;

        (await ended.Should().ThrowExactlyAsync<SocketException>()).Which.Should().BeSameAs(reset);
        peer.Channel.HangupNoticeReceived.Should().BeFalse("before the value's last line a HANGUP line is value text");
        var next = async () => await peer.Channel.GetVariableAsync("CELLMARK", ct).AsTask().WaitAsync(Limit, ct);
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldNotRecordANotice_WhenTheStreamEndsAfterAHangupLineInsideACutValue()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1 (abc\nHANGUP\n", ct);

        var read = async () => await replay.Channel.GetFullVariableAsync("${V}", cancellationToken: ct);

        (await read.Should().ThrowAsync<AgiException>()).Which.Should().NotBeOfType<AgiHangupException>();
        replay.Channel.HangupNoticeReceived.Should().BeFalse("before the value's last line a HANGUP line is value text");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldNotRecordANotice_WhenTheEchoFollowsAHangupLineInsideACutValue()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=1 (abc\nHANGUP\n{AgiExecCapture.Fence}\n200 result=1 (alive)\n", ct);

        var read = async () => await replay.Channel.GetFullVariableAsync("${V}", cancellationToken: ct);

        await read.Should().ThrowExactlyAsync<AgiException>().WithMessage("*cut*");
        replay.Channel.HangupNoticeReceived.Should().BeFalse(
            "before the value's last line a HANGUP line is value text, as when the stream ends there instead of the echo");
        (await replay.Channel.SendCommandAsync("GET VARIABLE CELLMARK", ct)).RawLine.Should().Be("200 result=1 (alive)");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldNotRecordANotice_WhenTheEchoArrivesGluedToTextAfterAHangupLineThatFollowsAParenthesis()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=1 (abc)\nHANGUP\nxyz{AgiExecCapture.Fence}\n200 result=1 (alive)\n", ct);

        var read = async () => await replay.Channel.GetFullVariableAsync("${V}", cancellationToken: ct);

        await read.Should().ThrowExactlyAsync<AgiException>().WithMessage("*cut*");
        replay.Channel.HangupNoticeReceived.Should().BeFalse(
            "the text glued to the echo is the value's last line, so the HANGUP line before it is value text even though the line before that ends in ')'");
        (await replay.Channel.SendCommandAsync("GET VARIABLE CELLMARK", ct)).RawLine.Should().Be("200 result=1 (alive)");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldRecordTheNotice_WhenCancelledAfterTheNoticeWhileWaitingForTheEcho()
    {
        var ct = TestContext.Current.CancellationToken;
        // Each send returns once the channel has read every byte of it: the notice is read before the cancel.
        var peer = new LivePeer(sendWaitsUntilRead: true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var read = peer.Channel.GetFullVariableAsync("${V}", cancellationToken: cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (a\nb)\n", ct);
        AgiExecCapture.FenceTextOf(await peer.NextCommandAsync(ct)).Should().NotBeNull();
        await peer.SendAsync("HANGUP\n", ct);
        await cts.CancelAsync();
        var cancelled = async () => await read;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        var next = async () => await peer.Channel.GetVariableAsync("CELLMARK", ct).AsTask().WaitAsync(Limit, ct);

        peer.Channel.HangupNoticeReceived.Should().BeTrue("the notice after the value's last line was read before the cancel");
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
    }

    [Fact(Timeout = 30_000)]
    public async Task DatabaseGetAsync_ShouldNameTheStrayLineAndRecordTheNotice_WhenANoticeAndAnotherLineFollowAValuelessReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync(
            $"200 result=0\nHANGUP\njunk\n{AgiExecCapture.Fence}\n200 result=1 (alive)\n", ct);

        var read = async () => await replay.Channel.DatabaseGetAsync("f", "k", ct);

        (await read.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().EndWith("echo: junk");
        replay.Channel.HangupNoticeReceived.Should().BeTrue();
        (await replay.Channel.SendCommandAsync("GET VARIABLE CELLMARK", ct)).RawLine.Should().Be("200 result=1 (alive)", "the echo was read: the channel is in step");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldThrowAndStopTheChannel_WhenTheStreamEndsInsideAValue()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OverRepliesAsync("200 result=1 (abc\nde", ct);

        var read = async () => await replay.Channel.GetFullVariableAsync("${V}", cancellationToken: ct);
        var next = async () => await replay.Channel.SendCommandAsync("NOOP", ct);

        (await read.Should().ThrowAsync<AgiException>()).Which.Should().NotBeOfType<AgiHangupException>();
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "GET FULL VARIABLE \"${V}\"", "GET FULL VARIABLE \"<N>\"");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldLeaveTheChannelOutOfStep_WhenCancelledWhileWaitingForTheFence()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var read = peer.Channel.GetVariableAsync("V", cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (abc)\n", ct);
        AgiExecCapture.FenceTextOf(await peer.NextCommandAsync(ct)).Should().NotBeNull();
        await cts.CancelAsync();
        var cancelled = async () => await read;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        var next = async () => await peer.Channel.GetVariableAsync("CELLMARK", ct).AsTask().WaitAsync(Limit, ct);

        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
        (await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(100), ct)).Should().BeNull("nothing is sent after the fence");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldSendNoFenceAndLeaveTheChannelOutOfStep_WhenCancelledWhileWaitingForTheValueReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var read = peer.Channel.GetVariableAsync("V", cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        await cts.CancelAsync();
        var cancelled = async () => await read;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        var next = async () => await peer.Channel.GetVariableAsync("CELLMARK", ct).AsTask().WaitAsync(Limit, ct);

        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
        (await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(100), ct)).Should().BeNull("no fence, and nothing after it");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldWaitUntilCancelled_WhenTheValueLineNeverEnds()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var read = peer.Channel.GetFullVariableAsync("${V}", cancellationToken: cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (abc", ct);
        var early = await Task.WhenAny(read, Task.Delay(200, ct)) == read; // fence-allow: GUARD-TIMEOUT — a read that never ends shows only as not ending in a bounded wait
        await cts.CancelAsync();
        var cancelled = async () => await read;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        var next = async () => await peer.Channel.GetVariableAsync("CELLMARK", ct).AsTask().WaitAsync(Limit, ct);

        early.Should().BeFalse("a reply line that never ends yields no line");
        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
        (await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(100), ct)).Should().BeNull("no fence was sent");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldLeaveTheChannelOutOfStep_WhenCancelledDuringTheValueCommandsFlush()
    {
        var ct = TestContext.Current.CancellationToken;
        // Nothing reads the commands, and the writer pauses past one byte: the flush of the first command waits.
        var commands = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var replies = new Pipe();
        var channel = new AgiChannel(new FastAgiWriter(commands.Writer), new FastAgiReader(replies.Reader));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var read = channel.GetVariableAsync("V", cts.Token).AsTask();
        await Task.Delay(50, ct); // fence-allow: SETTLE — the flush has nothing to signal; the assertion below fails if it did not wait
        read.IsCompleted.Should().BeFalse("the flush waits for a reader");
        await cts.CancelAsync();
        var cancelled = async () => await read;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        var next = async () => await channel.GetVariableAsync("CELLMARK", ct).AsTask().WaitAsync(Limit, ct);
        var raw = async () => await channel.SendCommandAsync("NOOP", ct).AsTask().WaitAsync(Limit, ct);

        await next.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
        await raw.Should().ThrowExactlyAsync<AgiException>().WithMessage("*out of step*");
        commands.Reader.TryRead(out var written).Should().BeTrue();
        Encoding.UTF8.GetString(written.Buffer).Should().Be("GET VARIABLE \"V\"\n", "nothing more was written");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldStayInStep_WhenCancelledAfterItsTurnAndBeforeAnyByteIsHandedOver()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The channel logs the command right after it takes its turn and before it writes: the log cancels the token.
        var logger = new CancellingLogger(cts);
        var peer = new LivePeer(logger);

        var first = async () => await peer.Channel.GetVariableAsync("V", cts.Token);
        await first.Should().ThrowAsync<OperationCanceledException>();
        logger.Armed = false;
        var second = peer.Channel.GetVariableAsync("W", ct).AsTask();
        var command = await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=1 (abc)\n", ct);
        var fence = await peer.NextCommandAsync(ct);
        await peer.SendAsync($"200 result=1 ({AgiExecCapture.FenceTextOf(fence)})\n", ct);

        command.Should().Be("GET VARIABLE \"W\"", "the cancelled read handed no byte over");
        (await second).Should().Be("abc", "the channel stayed in step");
    }

    [Fact(Timeout = 30_000)]
    public async Task GetVariableAsync_ShouldWriteNoOtherCommandBetweenAValueCommandAndItsFence_WhenTwoCallersReadAtOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();

        var a = peer.Channel.GetVariableAsync("V_A", ct).AsTask();
        var b = peer.Channel.GetVariableAsync("V_B", ct).AsTask();
        var order = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var command = await peer.NextCommandAsync(ct);
            order.Add(command);
            // The reply to the first value command is held: the other caller must not slip a command in meanwhile.
            (await peer.CommandWithinAsync(TimeSpan.FromMilliseconds(100), ct)).Should().BeNull();
            var name = command[(command.IndexOf('"') + 1)..^1];
            await peer.SendAsync($"200 result=1 ({name}-value)\n", ct);
            var fence = await peer.NextCommandAsync(ct);
            order.Add(fence);
            AgiExecCapture.MaskFences([fence]).Should().Equal(["GET FULL VARIABLE \"<N>\""],
                $"the command after {command}'s reply is its own fence, before any command of the other read");
            await peer.SendAsync($"200 result=1 ({AgiExecCapture.FenceTextOf(fence)})\n", ct);
        }

        (await a).Should().Be("V_A-value");
        (await b).Should().Be("V_B-value");
        AgiExecCapture.MaskFences(order).Where((_, i) => i % 2 == 1).Should().AllBe("GET FULL VARIABLE \"<N>\"",
            "each value command is followed by its own fence before any command of the other read");
    }

    [Fact(Timeout = 30_000)]
    public async Task SendCommandAsync_ShouldKeepReadingAValueSplitAfterAParenthesisAsTwoReplies_AndSendNoFence()
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGetVariableAsync("parenthesis-line-feed-then-reply-line", "22.12.0", ct);

        var first = await replay.Channel.SendCommandAsync("GET VARIABLE V", ct);
        var second = await replay.Channel.SendCommandAsync("GET VARIABLE V", ct);

        (first.RawLine, second.RawLine).Should().Be(("200 result=1 (a)", "200 result=1 (x)"));
        (await replay.SentCommandsAsync()).Should().Equal("GET VARIABLE V", "GET VARIABLE V");
    }

    /// <summary>A logger that cancels <c>cts</c> when the channel logs, while <see cref="Armed"/>.</summary>
    private sealed class CancellingLogger(CancellationTokenSource cts) : ILogger
    {
        public bool Armed { get; set; } = true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Armed)
                cts.Cancel();
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task GetFullVariableAsync_ShouldSendANewFenceForEachRead_WhenOneChannelReadsManyTimes()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer();
        var fences = new List<string>();

        // 40 reads: past two draws of the random source, which serves sixteen fences at a time.
        for (var i = 0; i < 40; i++)
        {
            var read = peer.Channel.GetFullVariableAsync("${V}", cancellationToken: ct).AsTask();
            await peer.NextCommandAsync(ct);
            await peer.SendAsync("200 result=1 (v)\n", ct);
            var fence = AgiExecCapture.FenceTextOf(await peer.NextCommandAsync(ct));
            fence.Should().NotBeNull("every value read is followed by a fence of 32 lower-case hex characters");
            fences.Add(fence!);
            await peer.SendAsync($"200 result=1 ({fence})\n", ct);
            (await read).Should().Be("v");
        }

        fences.Should().OnlyHaveUniqueItems("a value cannot know the fence that follows it");
    }

    /// <summary>A peer the test drives line by line: it reads the channel's commands and writes its replies.</summary>
    internal sealed class LivePeer
    {
        private readonly Pipe _commands = new();
        private readonly Pipe _replies;

        /// <summary>A channel over two pipes: one the test reads the commands from, one it writes the replies to.</summary>
        /// <param name="logger">The channel's logger.</param>
        /// <param name="sendWaitsUntilRead">
        /// Whether <see cref="SendAsync"/> returns only once the channel has read every byte sent: the replies' writer
        /// pauses while any byte is unread.
        /// </param>
        /// <param name="time">The channel's clock; the system's when <see langword="null"/>.</param>
        /// <param name="wrapWriter">What stands between the channel and the pipe it writes the commands to, if anything.</param>
        public LivePeer(ILogger? logger = null, bool sendWaitsUntilRead = false, TimeProvider? time = null, Func<PipeWriter, PipeWriter>? wrapWriter = null)
        {
            _replies = sendWaitsUntilRead ? new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1)) : new Pipe();
            var writer = wrapWriter is null ? _commands.Writer : wrapWriter(_commands.Writer);
            Channel = new AgiChannel(new FastAgiWriter(writer), new FastAgiReader(_replies.Reader), logger) { TimeProvider = time ?? TimeProvider.System };
        }

        public AgiChannel Channel { get; }

        public async Task<string> NextCommandAsync(CancellationToken ct) =>
            await CommandWithinAsync(TimeSpan.FromSeconds(10), ct)
            ?? throw new TimeoutException("The channel sent no command.");

        /// <summary>The next command line, or <see langword="null"/> when none arrives within <paramref name="window"/>.</summary>
        public async Task<string?> CommandWithinAsync(TimeSpan window, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(window);
            while (true)
            {
                ReadResult read;
                try
                {
                    read = await _commands.Reader.ReadAsync(timeout.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return null;
                }

                if (read.Buffer.PositionOf((byte)'\n') is { } eol)
                {
                    var line = Encoding.UTF8.GetString(read.Buffer.Slice(0, eol));
                    _commands.Reader.AdvanceTo(read.Buffer.GetPosition(1, eol));
                    return line;
                }

                _commands.Reader.AdvanceTo(read.Buffer.Start, read.Buffer.End);
                if (read.IsCompleted)
                    return null;
            }
        }

        public async Task SendAsync(string text, CancellationToken ct) =>
            await _replies.Writer.WriteAsync(Encoding.UTF8.GetBytes(text), ct);

        /// <summary>Stops reading commands with <paramref name="error"/>: the channel's next command write fails.</summary>
        public void FailCommands(Exception error) => _commands.Reader.Complete(error);

        /// <summary>Ends the replies: a clean end of the stream when <paramref name="error"/> is null, else that failure.</summary>
        public async Task EndAsync(Exception? error) => await _replies.Writer.CompleteAsync(error);
    }
}
