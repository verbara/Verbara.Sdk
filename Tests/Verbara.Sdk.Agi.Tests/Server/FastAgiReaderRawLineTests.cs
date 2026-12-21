using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>The raw line read the fenced value reads use: every CR kept, and the line's length in bytes as received.</summary>
public sealed class FastAgiReaderRawLineTests
{
    [Fact(Timeout = 30_000)]
    public async Task ReadRawLineAsync_ShouldCountEveryByteOfTheLine_WhenItSpansSeveralBufferSegments()
    {
        // The count is taken before the read advances, which returns the line's segments to the pool.
        var pipe = new Pipe(new PipeOptions(minimumSegmentSize: 16, pauseWriterThreshold: 0));
        var line = "200 result=1 (" + new string('a', 1023) + ")";
        await pipe.Writer.WriteAsync(Encoding.ASCII.GetBytes(line + "\n"), TestContext.Current.CancellationToken);
        var reader = new FastAgiReader(pipe.Reader);

        var read = await reader.ReadRawLineAsync(TestContext.Current.CancellationToken);

        read.Should().Be((line, 1038));
    }

    [Fact(Timeout = 30_000)]
    public async Task ReadRawLineAsync_ShouldKeepEveryCarriageReturn_AndReturnNull_WhenTheStreamEndsInsideALine()
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync("a\r\r\nb"u8.ToArray(), TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();
        var reader = new FastAgiReader(pipe.Reader);

        var first = await reader.ReadRawLineAsync(TestContext.Current.CancellationToken);
        var second = await reader.ReadRawLineAsync(TestContext.Current.CancellationToken);

        first.Should().Be(("a\r\r", 3));
        second.Line.Should().BeNull("a partial last line is not a line");
        second.ByteCount.Should().Be(0);
    }
}
