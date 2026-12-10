using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// An AGI command is one line on the wire, so a CR or LF inside it would split one command into
/// several. The writer rejects it before any byte is written, and the message never carries the
/// command text.
/// </summary>
public class FastAgiWriterTests
{
    // Rejected commands are built from these runs, which the message template does not contain:
    // a three-character fragment of one of them in a message means the message carries the command.
    private const string Head = "7qz9xw";
    private const string Tail = "3jkvb5";

    private static readonly char[] LineBreakChars = ['\r', '\n'];

    [Theory]
    [InlineData("\r", "start")]
    [InlineData("\r", "middle")]
    [InlineData("\r", "end")]
    [InlineData("\n", "start")]
    [InlineData("\n", "middle")]
    [InlineData("\n", "end")]
    [InlineData("\r\n", "start")]
    [InlineData("\r\n", "middle")]
    [InlineData("\r\n", "end")]
    public async Task SendCommandAsync_ShouldThrowArgumentException_WhenCommandContainsLineBreak(string lineBreak, string position)
    {
        var pipe = new Pipe();
        var writer = new FastAgiWriter(pipe.Writer);
        var command = position switch
        {
            "start" => lineBreak + "SAY ALPHA " + Head + " " + Tail,
            "middle" => "SAY ALPHA " + Head + lineBreak + Tail + " #",
            _ => "SAY ALPHA " + Head + " " + Tail + lineBreak,
        };

        var act = async () => await writer.SendCommandAsync(command);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("command");
        thrown.Message.Should().NotContain("SAY ALPHA");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenSendNextCommandExactlyAsync(pipe, writer);
    }

    [Fact]
    public async Task SendCommandAsync_ShouldWriteUtf8BytesUnchanged_WhenCommandContainsOtherControlCharactersOrUnicode()
    {
        var pipe = new Pipe();
        var writer = new FastAgiWriter(pipe.Writer);

        // Built from code points so the source stays ASCII. U+0085, U+2028 and U+2029 are line
        // separators to Unicode, but their UTF-8 bytes contain no 0x0A or 0x0D.
        var command =
            "SET VARIABLE v \"tab\there vt" + Cp(0x0B) + " ff" + Cp(0x0C) + " esc" + Cp(0x1B)
            + " del" + Cp(0x7F) + " nel" + Cp(0x85) + " ls" + Cp(0x2028) + " ps" + Cp(0x2029)
            + " a:b \\\" h" + Cp(0xE9) + "llo " + Cp(0x4E2D) + Cp(0x6587) + " " + Cp(0x1F389) + "\"";

        await writer.SendCommandAsync(command, TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        (await ReadAllAsync(pipe.Reader)).Should().Equal(Encoding.UTF8.GetBytes(command + "\n"));
    }

    // Asterisk reads one AGI command with fgets into an 8192-byte buffer, so a line holds at most 8191 bytes
    // with its line feed; a longer line is cut there and the rest runs as a separate command. Measured on
    // Asterisk 22, 23 and 24: a line of 8191 bytes with its LF is one command, one of 8192 is two.
    private const int AsteriskLineBytes = 8191;

    [Theory]
    [InlineData(8190)]
    [InlineData(8191)]
    public async Task SendCommandAsync_ShouldWriteTheWholeLine_WhenItFitsAsteriskLineBuffer(int bytesWithLineFeed)
    {
        var pipe = new Pipe();
        var writer = new FastAgiWriter(pipe.Writer);
        var command = AsciiCommandOfBytes(bytesWithLineFeed - 1);

        await writer.SendCommandAsync(command, TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        var sent = await ReadAllAsync(pipe.Reader);
        sent.Length.Should().Be(bytesWithLineFeed);
        sent.Should().Equal(Encoding.UTF8.GetBytes(command + "\n"));
    }

    [Theory]
    [InlineData(8192)]
    [InlineData(8193)]
    [InlineData(16384)]
    public async Task SendCommandAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenLineIsLongerThanAsteriskLineBuffer(int bytesWithLineFeed)
    {
        var pipe = new Pipe();
        var writer = new FastAgiWriter(pipe.Writer);
        var command = AsciiCommandOfBytes(bytesWithLineFeed - 1);

        var act = async () => await writer.SendCommandAsync(command);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("command");
        thrown.Message.Should().Contain("8191").And.NotContain("SAY ALPHA");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenSendNextCommandExactlyAsync(pipe, writer);
    }

    // The bound counts UTF-8 bytes, not characters: each pair below has the same character count, and only the
    // second crosses the bound because its last character takes more than one byte.
    [Theory]
    [InlineData(0xE9, 2)]    // e with acute: 1 UTF-16 unit, 2 UTF-8 bytes
    [InlineData(0x4E2D, 3)]  // CJK: 1 UTF-16 unit, 3 UTF-8 bytes
    [InlineData(0x1F389, 4)] // emoji: 2 UTF-16 units (a surrogate pair), 4 UTF-8 bytes
    public async Task SendCommandAsync_ShouldCountUtf8Bytes_WhenAMultiByteCharacterStraddlesTheBound(int codePoint, int utf8Bytes)
    {
        var character = Cp(codePoint);
        Encoding.UTF8.GetByteCount(character).Should().Be(utf8Bytes);

        // Fits: the character's last byte is byte 8190, and the LF byte 8191.
        var fits = AsciiCommandOfBytes(AsteriskLineBytes - 1 - utf8Bytes) + character;
        var fitsPipe = new Pipe();
        await new FastAgiWriter(fitsPipe.Writer).SendCommandAsync(fits, TestContext.Current.CancellationToken);
        await fitsPipe.Writer.CompleteAsync();
        (await ReadAllAsync(fitsPipe.Reader)).Should().Equal(Encoding.UTF8.GetBytes(fits + "\n"));

        // One ASCII byte more: the character now straddles the bound (its last byte is 8191, the LF 8192),
        // although the line holds fewer characters than 8191.
        var straddles = AsciiCommandOfBytes(AsteriskLineBytes - utf8Bytes) + character;
        (straddles.Length + 1).Should().BeLessThanOrEqualTo(AsteriskLineBytes, "a count of characters would let it through");
        var pipe = new Pipe();
        var writer = new FastAgiWriter(pipe.Writer);

        var act = async () => await writer.SendCommandAsync(straddles);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("command");
        await ShouldHoldNoByteThenSendNextCommandExactlyAsync(pipe, writer);
    }

    // A lone or out-of-order surrogate is not valid UTF-16: the encoder writes each one as U+FFFD (EF BF BD, three
    // bytes). The bound must count what is written, so the count and the write have to agree on that replacement.
    [Theory]
    [InlineData("lone-high", 3)]      // a high surrogate with no low after it
    [InlineData("lone-low", 3)]       // a low surrogate with no high before it
    [InlineData("reversed-pair", 6)]  // low then high: two lone surrogates, not a pair
    [InlineData("high-then-ascii", 4)] // a high surrogate followed by an ASCII character, which does not complete it
    public async Task SendCommandAsync_ShouldCountTheReplacementBytes_WhenAnInvalidSurrogateStraddlesTheBound(string shape, int utf8Bytes)
    {
        var tail = shape switch
        {
            "lone-high" => "\uD83C",
            "lone-low" => "\uDF89",
            "reversed-pair" => "\uDF89\uD83C",
            _ => "\uD83Cz",
        };
        Encoding.UTF8.GetByteCount(tail).Should().Be(utf8Bytes);

        // Fits: the last replacement byte is byte 8190, and the LF byte 8191.
        var fits = AsciiCommandOfBytes(AsteriskLineBytes - 1 - utf8Bytes) + tail;
        var fitsPipe = new Pipe();
        await new FastAgiWriter(fitsPipe.Writer).SendCommandAsync(fits, TestContext.Current.CancellationToken);
        await fitsPipe.Writer.CompleteAsync();
        var sent = await ReadAllAsync(fitsPipe.Reader);
        sent.Length.Should().Be(AsteriskLineBytes);
        sent.Should().Equal(Encoding.UTF8.GetBytes(fits + "\n"));
        sent.AsSpan(AsteriskLineBytes - 1 - utf8Bytes, 3).ToArray().Should().Equal(0xEF, 0xBF, 0xBD);

        // One ASCII byte more: the replacement now ends on byte 8191 and the LF would be byte 8192. Counted as
        // UTF-16 units the line is still short enough, so only a count of the written bytes refuses it.
        var straddles = AsciiCommandOfBytes(AsteriskLineBytes - utf8Bytes) + tail;
        (straddles.Length + 1).Should().BeLessThan(AsteriskLineBytes);
        var pipe = new Pipe();
        var writer = new FastAgiWriter(pipe.Writer);

        var act = async () => await writer.SendCommandAsync(straddles);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("command");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenSendNextCommandExactlyAsync(pipe, writer);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("middle")]
    [InlineData("end")]
    public async Task SendCommandAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenCommandContainsNul(string position)
    {
        // Asterisk reads the command as a C string: it stops at the NUL, waits for another line and splices the
        // next command into the value, and never answers.
        var pipe = new Pipe();
        var writer = new FastAgiWriter(pipe.Writer);
        var command = position switch
        {
            "start" => "\0SET VARIABLE V \"" + Head + " " + Tail + "\"",
            "middle" => "SET VARIABLE V \"" + Head + "\0" + Tail + "\"",
            _ => "SET VARIABLE V \"" + Head + " " + Tail + "\"\0",
        };

        var act = async () => await writer.SendCommandAsync(command);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("command");
        thrown.Message.Should().Contain("NUL").And.NotContain("SET VARIABLE");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenSendNextCommandExactlyAsync(pipe, writer);
    }

    [Fact]
    public async Task SendCommandAsync_ShouldThrowArgumentException_WhenCommandIsTooLongAndContainsNul()
    {
        var pipe = new Pipe();
        var writer = new FastAgiWriter(pipe.Writer);
        var command = AsciiCommandOfBytes(AsteriskLineBytes) + "\0";

        var act = async () => await writer.SendCommandAsync(command);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("command");
        await ShouldHoldNoByteThenSendNextCommandExactlyAsync(pipe, writer);
    }

    /// <summary>An ASCII command of exactly <paramref name="bytes"/> bytes, without its line feed.</summary>
    private static string AsciiCommandOfBytes(int bytes)
    {
        var start = "SAY ALPHA " + Head;
        var command = start + new string('x', bytes - start.Length - Tail.Length) + Tail;
        Encoding.UTF8.GetByteCount(command).Should().Be(bytes);
        return command;
    }

    [Fact]
    public async Task SendCommandAsync_ShouldThrowAndLeaveNoByte_WhenTheTokenIsAlreadyCancelled()
    {
        var pipe = new Pipe();
        var writer = new FastAgiWriter(pipe.Writer);

        var act = async () => await writer.SendCommandAsync("GET VARIABLE " + Head, new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<OperationCanceledException>();
        await ShouldHoldNoByteThenSendNextCommandExactlyAsync(pipe, writer);
    }

    private static string Cp(int codePoint) => char.ConvertFromUtf32(codePoint);

    private static async Task ShouldHoldNoByteThenSendNextCommandExactlyAsync(Pipe pipe, FastAgiWriter writer)
    {
        pipe.Writer.UnflushedBytes.Should().Be(0, "no byte of a rejected command may reach the PipeWriter");
        pipe.Reader.TryRead(out _).Should().BeFalse("no byte of a rejected command may become readable");

        await writer.SendCommandAsync("ANSWER");
        await pipe.Writer.CompleteAsync();

        Encoding.UTF8.GetString(await ReadAllAsync(pipe.Reader)).Should().Be("ANSWER\n");
    }

    private static void ShouldCarryNoFragmentOf(string message, params string[] rejected)
    {
        foreach (var text in rejected)
        {
            foreach (var segment in text.Split(LineBreakChars, StringSplitOptions.RemoveEmptyEntries))
            {
                for (var i = 0; i + 3 <= segment.Length; i++)
                {
                    message.Should().NotContain(segment.Substring(i, 3),
                        "an exception message must not carry any part of a rejected command");
                }
            }
        }
    }

    private static async Task<byte[]> ReadAllAsync(PipeReader reader)
    {
        while (true)
        {
            var result = await reader.ReadAsync();
            if (result.IsCompleted)
            {
                var bytes = result.Buffer.ToArray();
                reader.AdvanceTo(result.Buffer.End);
                return bytes;
            }

            reader.AdvanceTo(result.Buffer.Start, result.Buffer.End);
        }
    }
}
