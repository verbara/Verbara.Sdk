using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// Asterisk answers a <c>GOSUB</c> that runs its subroutine with an interim <c>100 result=0 Trying...</c> line and, once
/// the subroutine returns, the final <c>200 result=0 Gosub complete</c>; a subroutine that hangs the channel up ends
/// with <c>200 result=0 Gosub complete (abnormal exit)</c> and a <c>HANGUP</c> notice right behind it, and a label that
/// does not exist gets <c>200 result=-1 Gosub label not found</c> alone. The interim line is not the reply, so the next
/// command reads its own reply. The captured cases replay the sessions a real Asterisk sent
/// (Recordings/agi-exec-reply/README.md); the rest are written for the test.
/// </summary>
public sealed class AgiChannelGosubReplyTests
{
    private const string InterimLine = "100 result=0 Trying...";
    private const string FinalLine = "200 result=0 Gosub complete";
    private const string AbnormalExitLine = "200 result=0 Gosub complete (abnormal exit)";
    private const string LabelNotFoundLine = "200 result=-1 Gosub label not found";
    private const string AliveLine = "200 result=1 (alive)";

    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    /// <summary>
    /// Each version, with the <c>200</c> line and the <c>HANGUP</c> notice in one read of the connection (14 of the 30
    /// captured sessions) and in two.
    /// </summary>
    public static TheoryData<string, bool> VersionsAndHangupReads()
    {
        var data = new TheoryData<string, bool>();
        foreach (var version in AgiExecCapture.Versions)
        {
            data.Add(version, true);
            data.Add(version, false);
        }

        return data;
    }

    // The unquoted form the capture's session sent, as GosubCommand builds it.
    private static GosubCommand CapturedGosub() =>
        new() { Context = "vsdk-sub", Extension = "s", Priority = "1", OptionalArg = @"x\y,z" };

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task SendCommandAsync_ShouldReturnTheFinal200Reply_WhenAsteriskSendsAnInterim100First(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = await AgiExecCapture.GosubLinesAsync(AgiExecCapture.GosubReturns, version, ct);
        var replay = await AgiExecCapture.OpenGosubAsync(AgiExecCapture.GosubReturns, version, ct);

        var reply = await replay.Channel.SendCommandAsync(CapturedGosub(), ct);

        lines.Should().Equal([InterimLine, FinalLine, AliveLine], "the capture holds the two GOSUB lines and the next command's reply");
        reply.StatusCode.Should().Be(200);
        reply.IsSuccess.Should().BeTrue();
        reply.Result.Should().Be("0");
        reply.RawLine.Should().Be(FinalLine);
        (await replay.SentCommandsAsync()).Should().Equal(@"GOSUB ""vsdk-sub"" ""s"" ""1"" ""x\\y,z""");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldReadItsOwnReply_WhenTheCommandBeforeItWasAGosub(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var replay = await AgiExecCapture.OpenGosubAsync(AgiExecCapture.GosubReturns, version, ct);

        await replay.Channel.SendCommandAsync(CapturedGosub(), ct);
        var value = await replay.Channel.GetVariableAsync("MARK", ct);

        value.Should().Be("alive", "the interim line is not a reply, so the next command reads the reply Asterisk sent it");
        replay.Channel.HangupNoticeReceived.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task SendCommandAsync_ShouldThrowConnectionClosed_WhenTheStreamEndsAfterTheInterim100(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = await AgiExecCapture.GosubLinesAsync(AgiExecCapture.GosubReturns, version, ct);
        var replay = await AgiExecCapture.OverRepliesAsync(lines[0] + "\n", ct);

        var act = async () => await replay.Channel.SendCommandAsync(CapturedGosub(), ct);

        lines[0].Should().Be(InterimLine);
        await act.Should().ThrowExactlyAsync<AgiException>().WithMessage("Connection closed while waiting for reply");
    }

    [Theory]
    [MemberData(nameof(VersionsAndHangupReads))]
    public async Task SendCommandAsync_ShouldReturnTheAbnormalExitReplyAndKeepTheHangupNotice_WhenTheSubroutineHangsUp(
        string version, bool hangupInTheSameRead)
    {
        var ct = TestContext.Current.CancellationToken;
        var live = await AgiExecCapture.OpenGosubLiveAsync(AgiExecCapture.GosubHangsUp, version, ct);
        var channel = live.Replay.Channel;
        live.Lines.Should().Equal([InterimLine, AbnormalExitLine, "HANGUP", AliveLine], "the capture holds the three GOSUB lines and the next command's reply");

        // As captured: the interim line in a read of its own, then the 200 line with or without the notice behind it.
        await live.DeliverAsync(0..1, ct);
        await live.DeliverAsync(hangupInTheSameRead ? 1..3 : 1..2, ct);
        var reply = await channel.SendCommandAsync(new GosubCommand { Context = "vsdk-hang", Extension = "s", Priority = "1" }, ct);

        reply.StatusCode.Should().Be(200);
        reply.Result.Should().Be("0");
        reply.Extra.Should().Be("abnormal exit");
        reply.RawLine.Should().Be(AbnormalExitLine);
        channel.HangupNoticeReceived.Should().BeFalse("the notice follows the reply, so the read that returns the reply stops before it");

        if (!hangupInTheSameRead)
            await live.DeliverAsync(2..3, ct);
        await live.DeliverAsync(3..4, ct);
        await live.CloseAsync();
        // Sent raw: the live replay delivers only the captured lines, and a value read would wait for its fence's echo.
        var next = await channel.SendCommandAsync("GET VARIABLE \"MARK\"", ct);

        next.RawLine.Should().Be(AliveLine, "the notice is not a reply, so the next command still reads its own");
        channel.HangupNoticeReceived.Should().BeTrue("the notice that came with or after the reply is read by the next read, not lost");
        (await live.Replay.SentCommandsAsync()).Should().Equal("GOSUB \"vsdk-hang\" \"s\" \"1\"", "GET VARIABLE \"MARK\"");
    }

    [Theory]
    [MemberData(nameof(VersionsAndHangupReads))]
    public async Task ReadReplyAsync_ShouldRecordTheHangupNotice_WhenTheStreamEndsAfterTheAbnormalExitReply(
        string version, bool hangupInTheSameRead)
    {
        var ct = TestContext.Current.CancellationToken;
        var live = await AgiExecCapture.OpenGosubLiveAsync(AgiExecCapture.GosubHangsUp, version, ct);
        var reader = live.Replay.Reader;

        await live.DeliverAsync(hangupInTheSameRead ? 0..3 : 0..2, ct);
        var reply = await reader.ReadReplyAsync(ct);
        if (!hangupInTheSameRead)
            await live.DeliverAsync(2..3, ct);
        await live.CloseAsync();
        var next = await reader.ReadReplyAsync(ct);

        reply!.RawLine.Should().Be(AbnormalExitLine);
        next.Should().BeNull("the connection ends after the notice, and the notice is not a reply");
        reader.HangupNoticeReceived.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task SendCommandAsync_ShouldReturnTheLabelNotFoundReply_WhenTheLabelDoesNotExist(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = await AgiExecCapture.GosubLinesAsync(AgiExecCapture.GosubLabelNotFound, version, ct);
        var replay = await AgiExecCapture.OpenGosubAsync(AgiExecCapture.GosubLabelNotFound, version, ct);

        var reply = await replay.Channel.SendCommandAsync(
            new GosubCommand { Context = "vsdk-sub", Extension = "s", Priority = "nolabel" }, ct);
        var value = await replay.Channel.GetVariableAsync("MARK", ct);

        lines.Should().Equal([LabelNotFoundLine, AliveLine], "a label that does not exist gets one 200 line and no interim line");
        reply.StatusCode.Should().Be(200);
        reply.Result.Should().Be("-1");
        reply.RawLine.Should().Be(LabelNotFoundLine);
        value.Should().Be("alive");
        replay.Channel.HangupNoticeReceived.Should().BeFalse();
        AgiExecCapture.MaskFences(await replay.SentCommandsAsync()).Should().Equal(
            "GOSUB \"vsdk-sub\" \"s\" \"nolabel\"", "GET VARIABLE \"MARK\"", "GET FULL VARIABLE \"<N>\"");
    }

    [Fact]
    public async Task ReadReplyAsync_ShouldKeepA100LineAsText_WhenItIsInsideAUsageBlock()
    {
        const string block = "520-Invalid command syntax.  Proper usage follows:\n" + InterimLine + "\n520 End of proper usage.";
        var reader = await ReaderOverAsync(block + "\n200 result=1 (alive)\n");

        var first = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);
        var second = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);

        first!.StatusCode.Should().Be(520);
        first.RawLine.Should().Be(block, "every line inside a usage block is text, a 100 line included");
        second!.RawLine.Should().Be("200 result=1 (alive)");
    }

    private static async Task<FastAgiReader> ReaderOverAsync(string text)
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(text));
        await pipe.Writer.CompleteAsync();
        return new FastAgiReader(pipe.Reader);
    }
}
