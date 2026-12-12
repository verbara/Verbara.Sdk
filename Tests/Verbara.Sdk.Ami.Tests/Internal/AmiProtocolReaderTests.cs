using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Ami.Internal;
using FluentAssertions;

namespace Verbara.Sdk.Ami.Tests.Internal;

public class AmiProtocolReaderTests
{
    private static async Task<AmiMessage?> WriteAndRead(string data)
    {
        var pipe = new Pipe();
        var reader = new AmiProtocolReader(pipe.Reader);

        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(data));
        await pipe.Writer.CompleteAsync();

        return await reader.ReadMessageAsync();
    }

    [Fact]
    public async Task ReadMessageAsync_ShouldParseSimpleResponse()
    {
        var msg = await WriteAndRead("Response: Success\r\nActionID: 1\r\nMessage: Pong\r\n\r\n");

        msg.Should().NotBeNull();
        msg!.IsResponse.Should().BeTrue();
        msg.ResponseStatus.Should().Be("Success");
        msg.ActionId.Should().Be("1");
        msg["Message"].Should().Be("Pong");
    }

    [Fact]
    public async Task ReadMessageAsync_ShouldParseEvent()
    {
        var msg = await WriteAndRead(
            "Event: Newchannel\r\nChannel: SIP/2000-00000001\r\nUniqueid: 123.1\r\nPrivilege: call,all\r\n\r\n");

        msg.Should().NotBeNull();
        msg!.IsEvent.Should().BeTrue();
        msg.EventType.Should().Be("Newchannel");
        msg["Channel"].Should().Be("SIP/2000-00000001");
        msg["Uniqueid"].Should().Be("123.1");
    }

    [Fact]
    public async Task ReadMessageAsync_ShouldParseProtocolIdentifier()
    {
        var msg = await WriteAndRead("Asterisk Call Manager/6.0.0\r\n");

        msg.Should().NotBeNull();
        msg!.IsProtocolIdentifier.Should().BeTrue();
        msg.ProtocolIdentifier.Should().Be("Asterisk Call Manager/6.0.0");
    }

    [Fact]
    public async Task ReadMessageAsync_ShouldHandleCommandResponseFollows()
    {
        var msg = await WriteAndRead(
            "Response: Follows\r\nActionID: 2\r\nPrivilege: Command\r\n"
            + "Asterisk 18.0.0 on Linux x86_64\r\n"
            + "Built on 2021-01-01\r\n"
            + "--END COMMAND--\r\n\r\n");

        msg.Should().NotBeNull();
        msg!.IsResponse.Should().BeTrue();
        msg.ResponseStatus.Should().Be("Follows");
        msg.CommandOutput.Should().Contain("Asterisk 18.0.0");
        msg.CommandOutput.Should().Contain("Built on 2021-01-01");
    }

    [Fact]
    public async Task ReadMessageAsync_ShouldParseMultipleMessages()
    {
        var pipe = new Pipe();
        var reader = new AmiProtocolReader(pipe.Reader);

        var data = "Response: Success\r\nActionID: 1\r\n\r\n"
            + "Event: FullyBooted\r\nStatus: Fully Booted\r\n\r\n";
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(data), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        var msg1 = await reader.ReadMessageAsync(TestContext.Current.CancellationToken);
        msg1.Should().NotBeNull();
        msg1!.IsResponse.Should().BeTrue();

        var msg2 = await reader.ReadMessageAsync(TestContext.Current.CancellationToken);
        msg2.Should().NotBeNull();
        msg2!.IsEvent.Should().BeTrue();
        msg2.EventType.Should().Be("FullyBooted");
    }

    [Fact]
    public async Task ReadMessageAsync_ShouldReturnNull_WhenPipeCompleted()
    {
        var pipe = new Pipe();
        var reader = new AmiProtocolReader(pipe.Reader);
        await pipe.Writer.CompleteAsync();

        var msg = await reader.ReadMessageAsync(TestContext.Current.CancellationToken);
        msg.Should().BeNull();
    }

    [Fact]
    public async Task ReadMessageAsync_ShouldBeCaseInsensitive()
    {
        var msg = await WriteAndRead("response: success\r\nactionid: ABC\r\nmessage: OK\r\n\r\n");

        msg.Should().NotBeNull();
        msg!.IsResponse.Should().BeTrue();
        msg.ActionId.Should().Be("ABC");
    }

    [Fact]
    public async Task ReadMessageAsync_DuplicateKeys_LastValueWins()
    {
        var msg = await WriteAndRead("Event: Test\r\nVar: first\r\nVar: second\r\n\r\n");

        msg.Should().NotBeNull();
        msg!["Var"].Should().Be("second");
    }

    // ── PipeReader buffer regression tests (Bug 1: AdvanceTo examined) ──────────
    // These tests keep the pipe writer open (no CompleteAsync) to simulate a live
    // TCP stream. Without the fix, the second ReadMessageAsync blocks because the
    // PipeReader considers remaining bytes "already examined".

    [Fact]
    public async Task ReadMessageAsync_ShouldParseSecondMessage_WhenTwoMessagesInSingleWrite()
    {
        var pipe = new Pipe();
        var reader = new AmiProtocolReader(pipe.Reader);

        var data = "Response: Success\r\nActionID: 1\r\n\r\n"
            + "Event: FullyBooted\r\nStatus: Fully Booted\r\n\r\n";
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(data), TestContext.Current.CancellationToken);
        // Writer NOT completed — simulates live TCP stream

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var msg1 = await reader.ReadMessageAsync(cts.Token);
        msg1.Should().NotBeNull();
        msg1!.IsResponse.Should().BeTrue();
        msg1.ActionId.Should().Be("1");

        var msg2 = await reader.ReadMessageAsync(cts.Token);
        msg2.Should().NotBeNull();
        msg2!.IsEvent.Should().BeTrue();
        msg2.EventType.Should().Be("FullyBooted");

        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task ReadMessageAsync_ShouldParseThreeMessages_WhenAllInSingleWrite()
    {
        var pipe = new Pipe();
        var reader = new AmiProtocolReader(pipe.Reader);

        var data = "Response: Success\r\nActionID: 1\r\n\r\n"
            + "Event: Newchannel\r\nChannel: SIP/2000\r\n\r\n"
            + "Event: Hangup\r\nChannel: SIP/2000\r\nCause: 16\r\n\r\n";
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(data), TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var msg1 = await reader.ReadMessageAsync(cts.Token);
        msg1.Should().NotBeNull();
        msg1!.IsResponse.Should().BeTrue();

        var msg2 = await reader.ReadMessageAsync(cts.Token);
        msg2.Should().NotBeNull();
        msg2!.IsEvent.Should().BeTrue();
        msg2.EventType.Should().Be("Newchannel");

        var msg3 = await reader.ReadMessageAsync(cts.Token);
        msg3.Should().NotBeNull();
        msg3!.IsEvent.Should().BeTrue();
        msg3.EventType.Should().Be("Hangup");
        msg3["Cause"].Should().Be("16");

        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task ReadMessageAsync_ShouldParseResponseAfterProtocolIdentifier_WhenBothInSingleWrite()
    {
        var pipe = new Pipe();
        var reader = new AmiProtocolReader(pipe.Reader);

        var data = "Asterisk Call Manager/6.0.0\r\n"
            + "Response: Success\r\nActionID: 1\r\nMessage: OK\r\n\r\n";
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(data), TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var msg1 = await reader.ReadMessageAsync(cts.Token);
        msg1.Should().NotBeNull();
        msg1!.IsProtocolIdentifier.Should().BeTrue();
        msg1.ProtocolIdentifier.Should().Be("Asterisk Call Manager/6.0.0");

        var msg2 = await reader.ReadMessageAsync(cts.Token);
        msg2.Should().NotBeNull();
        msg2!.IsResponse.Should().BeTrue();
        msg2["Message"].Should().Be("OK");

        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task ReadMessageAsync_ShouldWaitForMoreData_WhenMessageIsFragmented()
    {
        var pipe = new Pipe();
        var reader = new AmiProtocolReader(pipe.Reader);

        // Write only the first half of a message (no terminating \r\n\r\n)
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("Event: Newchannel\r\nChannel: SIP/2000\r\n"), TestContext.Current.CancellationToken);

        // Read should NOT complete yet — message is incomplete.
        // Use a generous delay for slow CI runners.
        var readTask = reader.ReadMessageAsync(CancellationToken.None).AsTask();
        var delayTask = Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var winner = await Task.WhenAny(readTask, delayTask);
        winner.Should().Be(delayTask, "reader should block waiting for more data");

        // Now write the terminating blank line
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("\r\n"), TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var msg = await readTask.WaitAsync(cts.Token);
        msg.Should().NotBeNull();
        msg!.IsEvent.Should().BeTrue();
        msg.EventType.Should().Be("Newchannel");

        await pipe.Writer.CompleteAsync();
    }

    // ── The first line of a new socket ──────────────────────────────────

    private static async Task<(AmiFirstLine First, AmiProtocolReader Reader)> ReadFirstLineOf(string data, bool complete = true)
    {
        var pipe = new Pipe();
        var reader = new AmiProtocolReader(pipe.Reader);
        await pipe.Writer.WriteAsync(Encoding.ASCII.GetBytes(data), TestContext.Current.CancellationToken);
        if (complete)
            await pipe.Writer.CompleteAsync();

        var first = await reader.ReadFirstLineAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        return (first, reader);
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldSkipBlankLines_WhenTheyComeBeforeTheIdentifier()
    {
        var (first, _) = await ReadFirstLineOf("\r\n\n\r\nAsterisk Call Manager/11.0.0\r\n");

        first.Should().Be(new AmiFirstLine(IsIdentifier: true, Length: 28, Ended: true, StreamEnded: false));
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldEndTheLineAtLf_WhenNoCrPrecedesIt()
    {
        var (first, _) = await ReadFirstLineOf("Asterisk Call Manager/11.0.0\n");

        first.Should().Be(new AmiFirstLine(IsIdentifier: true, Length: 28, Ended: true, StreamEnded: false));
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldReadOneLine_WhenItIsSplitAcrossReads()
    {
        // Inline schedulers: each write's flush runs the pending read before the next piece is written, so the reader
        // really sees "Asterisk Call" alone and must keep it for the next read. With the default pool scheduler the
        // read may resume only after every piece is in, and a reader that drops a partial line would still pass.
        var pipe = new Pipe(new PipeOptions(readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.Inline));
        var reader = new AmiProtocolReader(pipe.Reader);
        var read = reader.ReadFirstLineAsync(TestContext.Current.CancellationToken).AsTask();

        foreach (var piece in new[] { "Asterisk Call", " Manager/9.0.0\r", "\n" })
        {
            read.IsCompleted.Should().BeFalse("no line has ended before the piece that ends it");
            await pipe.Writer.WriteAsync(Encoding.ASCII.GetBytes(piece), TestContext.Current.CancellationToken);
        }

        var first = await read.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        first.Should().Be(new AmiFirstLine(IsIdentifier: true, Length: 27, Ended: true, StreamEnded: false));
        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldLeaveTheBytesAfterTheLine_WhenAMessageFollowsInTheSameWrite()
    {
        var (first, reader) = await ReadFirstLineOf(
            "Asterisk Call Manager/9.0.0\r\nEvent: FullyBooted\r\nStatus: Fully Booted\r\n\r\n");

        first.IsIdentifier.Should().BeTrue();
        var next = await reader.ReadMessageAsync(TestContext.Current.CancellationToken);
        next.Should().NotBeNull("the event after the banner's line stays in the pipe for the session");
        next!.EventType.Should().Be("FullyBooted");
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldSayNotTheIdentifier_WhenTheFirstLineIsAnotherProtocols()
    {
        var (first, _) = await ReadFirstLineOf("SSH-2.0-OpenSSH_9.6p1 Debian-5\r\n", complete: false);

        first.Should().Be(new AmiFirstLine(IsIdentifier: false, Length: 30, Ended: true, StreamEnded: false));
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldStopAtTheBound_WhenMoreThanTheLongestLineArrivesWithNoEnding()
    {
        var (first, _) = await ReadFirstLineOf(new string('A', AmiHeaderLine.MaxHeaderLineBytes + 1), complete: false);

        first.Should().Be(new AmiFirstLine(IsIdentifier: false, Length: AmiHeaderLine.MaxHeaderLineBytes + 1, Ended: false,
            StreamEnded: false));
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldWaitForTheEnding_WhenTheLongestLineEndsInAHalfEnding()
    {
        // The longest line Asterisk writes, then the CR of its ending: the LF may still be on its way.
        var pipe = new Pipe();
        var reader = new AmiProtocolReader(pipe.Reader);
        var line = "Asterisk Call Manager/9.0.0" + new string(' ', AmiHeaderLine.MaxHeaderLineBytes - 27);
        await pipe.Writer.WriteAsync(Encoding.ASCII.GetBytes(line + "\r"), TestContext.Current.CancellationToken);
        var read = reader.ReadFirstLineAsync(TestContext.Current.CancellationToken).AsTask();

        read.IsCompleted.Should().BeFalse("a CR alone does not count against the bound");
        await pipe.Writer.WriteAsync("\n"u8.ToArray(), TestContext.Current.CancellationToken);

        var first = await read.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        first.Should().Be(new AmiFirstLine(IsIdentifier: true, Length: AmiHeaderLine.MaxHeaderLineBytes, Ended: true,
            StreamEnded: false));
        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldSayNotTheIdentifier_WhenAnEndedLineIsLongerThanTheLongestLine()
    {
        var line = "Asterisk Call Manager/9.0.0" + new string(' ', AmiHeaderLine.MaxHeaderLineBytes - 26);

        var (first, _) = await ReadFirstLineOf(line + "\r\n", complete: false);

        first.Should().Be(new AmiFirstLine(IsIdentifier: false, Length: AmiHeaderLine.MaxHeaderLineBytes + 1, Ended: true,
            StreamEnded: false));
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldSayTheStreamEnded_WhenThePeerClosesBeforeALineEnds()
    {
        var (first, _) = await ReadFirstLineOf("\r\nAsterisk Call");

        first.Should().Be(new AmiFirstLine(IsIdentifier: false, Length: 13, Ended: false, StreamEnded: true));
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldSayTheStreamEnded_WhenThePeerClosesWithoutAByte()
    {
        var (first, _) = await ReadFirstLineOf(string.Empty);

        first.Should().Be(new AmiFirstLine(IsIdentifier: false, Length: 0, Ended: false, StreamEnded: true));
    }

    [Fact]
    public async Task ReadFirstLineAsync_ShouldThrowOperationCanceled_WhenTheTokenIsCancelledBeforeALine()
    {
        var pipe = new Pipe();
        var reader = new AmiProtocolReader(pipe.Reader);
        using var cts = new CancellationTokenSource();
        var read = reader.ReadFirstLineAsync(cts.Token).AsTask();

        await cts.CancelAsync();

        var act = () => read.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await act.Should().ThrowAsync<OperationCanceledException>();
        await pipe.Writer.CompleteAsync();
    }
}
