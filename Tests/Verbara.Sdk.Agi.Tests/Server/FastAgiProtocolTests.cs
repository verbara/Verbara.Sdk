using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

public class FastAgiProtocolTests
{
    [Fact]
    public async Task Reader_ShouldReadRequest()
    {
        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);

        var data = "agi_network: yes\n"
            + "agi_network_script: Hello\n"
            + "agi_channel: SIP/2000\n"
            + "agi_uniqueid: 123.1\n"
            + "\n";
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(data), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        var request = await reader.ReadRequestAsync(TestContext.Current.CancellationToken);

        request.IsNetwork.Should().BeTrue();
        request.Script.Should().Be("Hello");
        request.Channel.Should().Be("SIP/2000");
    }

    [Fact]
    public async Task ReadRequestAsync_ShouldReturnARequestWithNoScript_WhenTheStreamEndsWithNoBytes()
    {
        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);
        await pipe.Writer.CompleteAsync();

        var read = async () => await reader.ReadRequestAsync();

        var request = (await read.Should().NotThrowAsync()).Subject;
        request.Should().NotBeNull("the public reader returns the request parsed from what it read, even nothing");
        request.Script.Should().BeNull();
        request.Variables.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadRequestAsync_ShouldReturnTheLinesItRead_WhenTheStreamEndsBeforeTheBlankLine()
    {
        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("agi_network: yes\nagi_network_script: hello\nagi_channel: SIP/test\n"), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        var request = await reader.ReadRequestAsync(TestContext.Current.CancellationToken);

        request.Script.Should().Be("hello", "the public reader parses the lines it read when the stream ends early");
        request.Channel.Should().Be("SIP/test");
    }

    [Fact]
    public async Task Reader_ShouldReadReply()
    {
        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);

        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("200 result=0\n"), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        var reply = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);

        reply.Should().NotBeNull();
        reply!.IsSuccess.Should().BeTrue();
        reply.Result.Should().Be("0");
    }

    [Fact]
    public async Task Writer_ShouldSendCommand()
    {
        var pipe = new Pipe();
        var writer = new FastAgiWriter(pipe.Writer);

        await writer.SendCommandAsync("ANSWER", TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        var result = await pipe.Reader.ReadAsync(TestContext.Current.CancellationToken);
        var text = Encoding.UTF8.GetString(result.Buffer.FirstSpan);

        text.Should().Be("ANSWER\n");
    }

    [Fact]
    public async Task RoundTrip_WriteCommandReadReply()
    {
        // Simulate: client sends command, server replies
        var cmdPipe = new Pipe();  // client -> server
        var replyPipe = new Pipe(); // server -> client

        var writer = new FastAgiWriter(cmdPipe.Writer);
        var reader = new FastAgiReader(replyPipe.Reader);

        // Client sends command
        await writer.SendCommandAsync("STREAM FILE welcome \"\"", TestContext.Current.CancellationToken);

        // Server reads command
        var cmdResult = await cmdPipe.Reader.ReadAsync(TestContext.Current.CancellationToken);
        var cmdText = Encoding.UTF8.GetString(cmdResult.Buffer.FirstSpan);
        cmdText.Should().Be("STREAM FILE welcome \"\"\n");
        cmdPipe.Reader.AdvanceTo(cmdResult.Buffer.End);

        // Server sends reply
        await replyPipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("200 result=0\n"), TestContext.Current.CancellationToken);
        await replyPipe.Writer.CompleteAsync();

        // Client reads reply
        var reply = await reader.ReadReplyAsync(TestContext.Current.CancellationToken);
        reply!.IsSuccess.Should().BeTrue();

        await cmdPipe.Writer.CompleteAsync();
    }

    // ── PipeReader buffer regression tests (Bug 3: AdvanceTo examined) ──────────
    // Same root cause as the AMI PipeReader bug: when a line is found,
    // AdvanceTo(buffer.Start, buffer.End) marks remaining bytes as "examined",
    // so the PipeReader won't return them until new data arrives from the network.

    [Fact]
    public async Task ReadLineAsync_ShouldReadSecondLine_WhenTwoLinesInSingleWrite()
    {
        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);

        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("200 result=0\n200 result=1\n"), TestContext.Current.CancellationToken);
        // Writer NOT completed — simulates live TCP stream

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var line1 = await reader.ReadLineAsync(cts.Token);
        line1.Should().Be("200 result=0");

        var line2 = await reader.ReadLineAsync(cts.Token);
        line2.Should().Be("200 result=1");

        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task ReadRequestAsync_ShouldParseAllHeaders_WhenEntireRequestInSingleWrite()
    {
        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);

        var data = "agi_network: yes\n"
            + "agi_network_script: Hello\n"
            + "agi_channel: SIP/2000\n"
            + "agi_uniqueid: 123.1\n"
            + "\n";
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(data), TestContext.Current.CancellationToken);
        // Writer NOT completed

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var request = await reader.ReadRequestAsync(cts.Token);

        request.IsNetwork.Should().BeTrue();
        request.Script.Should().Be("Hello");
        request.Channel.Should().Be("SIP/2000");
        request.UniqueId.Should().Be("123.1");

        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task ReadLineAsync_ShouldHandleCrLf_WhenTwoLinesInSingleWrite()
    {
        var pipe = new Pipe();
        var reader = new FastAgiReader(pipe.Reader);

        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("200 result=0\r\n200 result=1\r\n"), TestContext.Current.CancellationToken);
        // Writer NOT completed

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var line1 = await reader.ReadLineAsync(cts.Token);
        line1.Should().Be("200 result=0");

        var line2 = await reader.ReadLineAsync(cts.Token);
        line2.Should().Be("200 result=1");

        await pipe.Writer.CompleteAsync();
    }
}
