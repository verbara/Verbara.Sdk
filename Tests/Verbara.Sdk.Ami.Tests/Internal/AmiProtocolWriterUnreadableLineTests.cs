using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Ami.Internal;
using FluentAssertions;

namespace Verbara.Sdk.Ami.Tests.Internal;

// ── Lines Asterisk cannot read as written ───────────────────────────────────────
// Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0: a header line of up to 1022 UTF-8 bytes (key, ": "
// and value, CRLF not counted) is read whole; from 1023 bytes the action is refused ("Failed to parse
// message: line too long"), and exactly 1023 also makes Asterisk answer a second, unrequested error. A NUL
// makes Asterisk cut the value at the NUL and still run the action. Both are refused before any byte of the
// action is written, and the message never carries the value.
public partial class AmiProtocolWriterTests
{
    private const int MaxLine = 1022;

    /// <summary>A value of <paramref name="bytes"/> ASCII bytes that starts with <see cref="Head"/> and ends with <see cref="Tail"/>.</summary>
    private static string MarkedAscii(int bytes) => Head + new string('x', bytes - Head.Length - Tail.Length) + Tail;

    private static string WithNul(string position) => position switch
    {
        "start" => "\0" + Head + Tail,
        "middle" => Head + "\0" + Tail,
        "end" => Head + Tail + "\0",
        _ => throw new ArgumentOutOfRangeException(nameof(position), position, "Unknown position."),
    };

    [Theory]
    [InlineData("start")]
    [InlineData("middle")]
    [InlineData("end")]
    public async Task WriteActionAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenActionNameContainsNul(string position)
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);

        var act = async () => await writer.WriteActionAsync(WithNul(position), "1", ThreeFields());

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("actionName");
        thrown.Message.Should().Contain("action name").And.Contain("NUL");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("middle")]
    [InlineData("end")]
    public async Task WriteActionAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenActionIdContainsNul(string position)
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);

        var act = async () => await writer.WriteActionAsync("Originate", WithNul(position), ThreeFields());

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("actionId");
        thrown.Message.Should().Contain("ActionID").And.Contain("NUL");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WriteActionAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenFieldKeyContainsNul(int index)
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var fields = ThreeFields();
        fields[index] = new(WithNul("middle"), ValueToken);

        var act = async () => await writer.WriteActionAsync("Originate", "1", fields);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("fields");
        thrown.Message.Should().Contain(string.Create(CultureInfo.InvariantCulture, $"index {index}")).And.Contain("NUL");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail, ValueToken);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Theory]
    [InlineData(0, "start")]
    [InlineData(1, "middle")]
    [InlineData(2, "end")]
    public async Task WriteActionAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenFieldValueContainsNul(int index, string position)
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var fields = ThreeFields();
        var key = fields[index].Key;
        fields[index] = new(key, WithNul(position));

        var act = async () => await writer.WriteActionAsync("Originate", "1", fields);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("fields");
        thrown.Message.Should().Contain("'" + key + "'").And.Contain("NUL");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Fact]
    public async Task WriteFieldsAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenFieldValueContainsNul()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);

        var act = async () => await writer.WriteFieldsAsync(
        [
            new("Action", "Login"),
            new("Username", "admin"),
            new("Secret", WithNul("middle")),
        ]);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("fields");
        thrown.Message.Should().Contain("'Secret'");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Fact]
    public async Task WriteActionAsync_ShouldWriteTheLineWhole_WhenFieldLineIs1022AsciiBytes()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var value = MarkedAscii(MaxLine - "Command: ".Length);

        await writer.WriteActionAsync("AGI", "1", [new("Command", value)], TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        var expected = "Action: AGI\r\nActionID: 1\r\nCommand: " + value + "\r\n\r\n";
        Encoding.UTF8.GetString(await ReadAllAsync(pipe.Reader)).Should().Be(expected);
        Encoding.UTF8.GetByteCount("Command: " + value).Should().Be(MaxLine);
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(2046)]
    [InlineData(8192)]
    public async Task WriteActionAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenFieldLineIsLongerThan1022AsciiBytes(int lineBytes)
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var fields = ThreeFields();
        fields[1] = new("Context", MarkedAscii(lineBytes - "Context: ".Length));

        var act = async () => await writer.WriteActionAsync("Originate", "1", fields);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("fields");
        thrown.Message.Should().Contain("'Context'").And.Contain("1022");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Theory]
    [InlineData(0xE9)]    // é, 2 UTF-8 bytes
    [InlineData(0x20AC)]  // €, 3 UTF-8 bytes
    [InlineData(0x1F389)] // 4 UTF-8 bytes, a surrogate pair
    public async Task WriteActionAsync_ShouldCountUtf8Bytes_WhenAMultiByteCharacterStraddlesTheBound(int codePoint)
    {
        var wide = Cp(codePoint);
        var wideBytes = Encoding.UTF8.GetByteCount(wide);

        // 1023 bytes in UTF-8 but at most 1022 characters: the bound counts bytes, not characters.
        var tooLong = MarkedAscii(MaxLine + 1 - "Command: ".Length - wideBytes) + wide;
        ("Command: " + tooLong).Length.Should().BeLessThanOrEqualTo(MaxLine);

        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);

        var act = async () => await writer.WriteActionAsync("AGI", "1", [new("Command", tooLong)]);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("fields");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        pipe.Writer.UnflushedBytes.Should().Be(0);
        pipe.Reader.TryRead(out _).Should().BeFalse();

        // One ASCII byte shorter is 1022 bytes and goes out whole.
        var fits = MarkedAscii(MaxLine - "Command: ".Length - wideBytes) + wide;
        await writer.WriteActionAsync("AGI", "2", [new("Command", fits)], TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        (await ReadAllAsync(pipe.Reader)).Should().Equal(
            Encoding.UTF8.GetBytes("Action: AGI\r\nActionID: 2\r\nCommand: " + fits + "\r\n\r\n"));
    }

    [Fact]
    public async Task WriteActionAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenFieldKeyMakesTheLineLongerThan1022Bytes()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var fields = ThreeFields();
        fields[2] = new("K" + new string('k', MaxLine - 2), "");

        var act = async () => await writer.WriteActionAsync("Originate", "1", fields);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("fields");
        thrown.Message.Should().Contain("1022");
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Fact]
    public async Task WriteActionAsync_ShouldWriteTheActionLine_WhenItIs1022Bytes()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var name = "U" + new string('n', MaxLine - "Action: ".Length - 1);

        await writer.WriteActionAsync(name, "1", cancellationToken: TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        Encoding.UTF8.GetString(await ReadAllAsync(pipe.Reader)).Should().Be("Action: " + name + "\r\nActionID: 1\r\n\r\n");
    }

    [Fact]
    public async Task WriteActionAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenActionLineIsLongerThan1022Bytes()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);

        var act = async () => await writer.WriteActionAsync(MarkedAscii(MaxLine + 1 - "Action: ".Length), "1", ThreeFields());

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("actionName");
        thrown.Message.Should().Contain("1022");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Theory]
    [InlineData(1022, false)]
    [InlineData(1023, true)]
    public async Task WriteActionAsync_ShouldRefuseOnlyPast1022Bytes_WhenTheActionIdLineIsLong(int lineBytes, bool refused)
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var actionId = MarkedAscii(lineBytes - "ActionID: ".Length);

        var act = async () => await writer.WriteActionAsync("Ping", actionId);

        if (refused)
        {
            var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
            thrown.ParamName.Should().Be("actionId");
            thrown.Message.Should().Contain("1022");
            ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
            await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
        }
        else
        {
            await act.Should().NotThrowAsync();
            await pipe.Writer.CompleteAsync();
            Encoding.UTF8.GetString(await ReadAllAsync(pipe.Reader)).Should().Be("Action: Ping\r\nActionID: " + actionId + "\r\n\r\n");
        }
    }

    [Fact]
    public async Task WriteFieldsAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenFieldLineIsLongerThan1022Bytes()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);

        var act = async () => await writer.WriteFieldsAsync(
        [
            new("Action", "Login"),
            new("Secret", MarkedAscii(MaxLine + 1 - "Secret: ".Length)),
        ]);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("fields");
        thrown.Message.Should().Contain("'Secret'").And.Contain("1022");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Theory]
    [InlineData(0xE9)]    // é, 2 UTF-8 bytes
    [InlineData(0x20AC)]  // €, 3 UTF-8 bytes
    [InlineData(0x1F389)] // 4 UTF-8 bytes, a surrogate pair
    public async Task WriteActionAsync_ShouldRefuseTheActionLineByUtf8Bytes_WhenAMultiByteCharacterStraddlesTheBound(int codePoint)
    {
        var wide = Cp(codePoint);
        var wideBytes = Encoding.UTF8.GetByteCount(wide);

        // 1023 bytes in UTF-8 but at most 1022 characters: the Action line is bounded in bytes, not characters.
        var tooLong = MarkedAscii(MaxLine + 1 - "Action: ".Length - wideBytes) + wide;
        ("Action: " + tooLong).Length.Should().BeLessThanOrEqualTo(MaxLine);
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);

        var act = async () => await writer.WriteActionAsync(tooLong, "1", ThreeFields());

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("actionName");
        thrown.Message.Should().Contain("1023").And.Contain("1022");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Theory]
    [InlineData("\r", "\0")]
    [InlineData("\0", "\n")]
    [InlineData("\0", "\0")]
    public async Task WriteActionAsync_ShouldReportTheKeyBeforeTheValue_WhenBothHoldACharacterAsteriskCannotRead(
        string inKey, string inValue)
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var fields = ThreeFields();
        fields[1] = new("Con" + inKey + "text", Head + inValue + Tail);

        var act = async () => await writer.WriteActionAsync("Originate", "1", fields);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("fields");
        thrown.Message.Should().StartWith("The key of the AMI field at index 1")
            .And.Contain(inKey == "\0" ? "NUL" : "line break");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Theory]
    [InlineData(64, false)]
    [InlineData(65, true)]
    public async Task WriteActionAsync_ShouldNameALongKeyByItsIndex_WhenItsLineIsLongerThan1022Bytes(int keyChars, bool byIndex)
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var key = "K" + new string('k', keyChars - 1);
        var fields = ThreeFields();
        fields[2] = new(key, MarkedAscii(MaxLine + 1 - keyChars - 2));

        var act = async () => await writer.WriteActionAsync("Originate", "1", fields);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("fields");
        if (byIndex)
            thrown.Message.Should().Contain("index 2").And.NotContain(key);
        else
            thrown.Message.Should().Contain("'" + key + "'");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }
}
