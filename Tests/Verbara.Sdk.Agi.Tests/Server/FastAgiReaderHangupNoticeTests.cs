using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// Asterisk's <c>HANGUP</c> line is a notice that the channel hung up, not the reply to a command: after it, Asterisk
/// still answers every command (Recordings/agi-exec-reply/README.md, the <c>-then-commands</c> captures).
/// </summary>
public sealed class FastAgiReaderHangupNoticeTests
{
    [Fact]
    public async Task ReadReplyAsync_ShouldReturnTheReplyAfterTheNotice_WhenTheNoticeComesFirst()
    {
        var reader = await ReaderOverAsync("HANGUP\n200 result=1 (alive)\n");

        var reply = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);

        reply.Should().NotBeNull();
        reply!.RawLine.Should().Be("200 result=1 (alive)");
        reply.StatusCode.Should().Be(200);
        reader.HangupNoticeReceived.Should().BeTrue();
    }

    [Fact]
    public async Task HangupNoticeReceived_ShouldStayFalse_WhenOnlyRepliesWereRead()
    {
        var reader = await ReaderOverAsync("200 result=-1\n200 result=1 (ANSWER)\n");

        await reader.ReadReplyAsync(TestContext.Current.CancellationToken);
        await reader.ReadReplyAsync(TestContext.Current.CancellationToken);

        reader.HangupNoticeReceived.Should().BeFalse();
    }

    [Fact]
    public async Task ReadReplyAsync_ShouldReadEveryReply_WhenANoticeFallsBetweenThem()
    {
        var reader = await ReaderOverAsync("200 result=-1\nHANGUP\n200 result=1 (alive)\n");

        var first = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);
        var noticeBeforeSecond = reader.HangupNoticeReceived;
        var second = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);

        first!.RawLine.Should().Be("200 result=-1");
        noticeBeforeSecond.Should().BeFalse("the notice is read with the reply after it");
        second!.RawLine.Should().Be("200 result=1 (alive)");
        reader.HangupNoticeReceived.Should().BeTrue();
    }

    [Fact]
    public async Task ReadLineAsync_ShouldReturnTheNoticeLine_WhenReadLineByLine()
    {
        var reader = await ReaderOverAsync("HANGUP\n");

        var line = await reader.ReadLineAsync(TestContext.Current.CancellationToken);

        line.Should().Be("HANGUP", "only ReadReplyAsync sets the notice aside");
        reader.HangupNoticeReceived.Should().BeFalse();
    }

    [Fact]
    public async Task ReadReplyAsync_ShouldReturnNoReply_WhenOnlyTheNoticeArrivedBeforeTheStreamEnded()
    {
        var reader = await ReaderOverAsync("HANGUP\n");

        var reply = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);

        // The raw line, not the reply object: a reply's ResultAsChar of '\0' in a failure message is dropped by the
        // VSTest result writer, and the failure with it.
        (reply?.RawLine).Should().BeNull("a notice is not a reply, and nothing followed it");
    }

    private static async Task<FastAgiReader> ReaderOverAsync(string text)
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(text), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();
        return new FastAgiReader(pipe.Reader);
    }
}
