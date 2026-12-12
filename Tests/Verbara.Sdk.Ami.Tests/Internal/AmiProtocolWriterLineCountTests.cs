using System.Collections;
using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Ami.Internal;
using FluentAssertions;

namespace Verbara.Sdk.Ami.Tests.Internal;

// ── Actions with more lines than Asterisk reads in one message ─────────────────
// Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0: a message of up to 128 header lines (the Action and
// ActionID lines counted, the blank line that ends it not) is read whole; one of 129 lines or more is
// refused as a whole ("Too many lines in message or allocation failure") and nothing runs. The writer
// refuses such an action before any byte of it is written, and stops reading the fields at the 129th line.
public partial class AmiProtocolWriterTests
{
    private const int MaxLines = 128;

    /// <summary>Fields named <c>Var-NNNNNN</c> whose values all carry <see cref="ValueToken"/>.</summary>
    private static KeyValuePair<string, string>[] TokenFields(int count)
    {
        var fields = new KeyValuePair<string, string>[count];
        for (var i = 0; i < count; i++)
            fields[i] = new("Var-" + i.ToString("D6", CultureInfo.InvariantCulture), ValueToken + i.ToString(CultureInfo.InvariantCulture));
        return fields;
    }

    private static string Expected(string? actionName, string? actionId, IEnumerable<KeyValuePair<string, string>> fields)
    {
        var expected = new StringBuilder();
        if (actionName is not null)
            expected.Append("Action: ").Append(actionName).Append("\r\n");
        if (actionId is not null)
            expected.Append("ActionID: ").Append(actionId).Append("\r\n");
        foreach (var field in fields)
            expected.Append(field.Key).Append(": ").Append(field.Value).Append("\r\n");
        return expected.Append("\r\n").ToString();
    }

    private static void ShouldNameTheLineBoundOnly(ArgumentException thrown)
    {
        thrown.ParamName.Should().Be("fields");
        thrown.Message.Should().Contain(MaxLines.ToString(CultureInfo.InvariantCulture))
            .And.Contain("ActionID", "the message says that the Action and ActionID lines count")
            .And.NotContain("Var-", "the message names no field");
        ShouldCarryNoFragmentOf(thrown.Message, ValueToken);
    }

    [Fact]
    public async Task WriteActionAsync_ShouldWriteEveryLineInOrder_WhenActionHas128Lines()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var fields = TokenFields(MaxLines - 2);

        await writer.WriteActionAsync("UserEvent", "1", fields, TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        var written = Encoding.UTF8.GetString(await ReadAllAsync(pipe.Reader));
        written.Should().Be(Expected("UserEvent", "1", fields));
        written.Split("\r\n").Length.Should().Be(MaxLines + 2, "128 header lines, the blank line and the empty tail");
    }

    [Theory]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(1000)]
    public async Task WriteActionAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenActionHasMoreThan128Lines(int fieldCount)
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);

        var act = async () => await writer.WriteActionAsync("UserEvent", "1", TokenFields(fieldCount));

        ShouldNameTheLineBoundOnly((await act.Should().ThrowAsync<ArgumentException>()).Which);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Fact]
    public async Task WriteActionAsync_ShouldStopReadingFieldsAtThe129thLine_WhenFieldsNeverEnd()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var fields = new EndlessFields();

        var act = async () => await writer.WriteActionAsync("UserEvent", "1", fields);

        ShouldNameTheLineBoundOnly((await act.Should().ThrowAsync<ArgumentException>()).Which);
        fields.Pulled.Should().Be(MaxLines - 1, "the 127th field makes the 129th line, and nothing past it is read");
        fields.Disposed.Should().BeTrue();
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    [Fact]
    public async Task WriteFieldsAsync_ShouldWriteEveryLineInOrder_WhenFieldsAre128Lines()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        KeyValuePair<string, string>[] fields = [new("Action", "UserEvent"), new("ActionID", "1"), .. TokenFields(MaxLines - 2)];

        await writer.WriteFieldsAsync(fields, TestContext.Current.CancellationToken);
        await pipe.Writer.CompleteAsync();

        Encoding.UTF8.GetString(await ReadAllAsync(pipe.Reader)).Should().Be(Expected(null, null, fields));
    }

    [Fact]
    public async Task WriteFieldsAsync_ShouldThrowArgumentExceptionAndWriteNothing_WhenFieldsAre129Lines()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        KeyValuePair<string, string>[] fields = [new("Action", "UserEvent"), new("ActionID", "1"), .. TokenFields(MaxLines - 1)];

        var act = async () => await writer.WriteFieldsAsync(fields);

        ShouldNameTheLineBoundOnly((await act.Should().ThrowAsync<ArgumentException>()).Which);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    // A field's own fault on a line the writer reaches before the 129th is reported as that fault.
    [Fact]
    public async Task WriteActionAsync_ShouldReportTheLineBreak_WhenItIsOnThe128thLineOfALongerAction()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var fields = TokenFields(200);
        fields[MaxLines - 3] = new("Var-cr", WithLineBreak("\r"));

        var act = async () => await writer.WriteActionAsync("UserEvent", "1", fields);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        thrown.ParamName.Should().Be("fields");
        thrown.Message.Should().Contain("'Var-cr'").And.Contain("line break");
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    // A field the writer never reaches cannot be reported: the 129th line stops the reading first.
    [Fact]
    public async Task WriteActionAsync_ShouldReportTheLineBound_WhenALineBreakIsPastThe129thLine()
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var fields = TokenFields(200);
        fields[MaxLines] = new("Var-cr", WithLineBreak("\r"));

        var act = async () => await writer.WriteActionAsync("UserEvent", "1", fields);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        ShouldNameTheLineBoundOnly(thrown);
        thrown.Message.Should().NotContain("line break");
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    // The field that makes the 129th line is refused for the bound before its own fault is looked at: with the
    // Action and ActionID lines, that is the 127th field (index 126).
    [Theory]
    [InlineData("line break in the value")]
    [InlineData("NUL in the key")]
    [InlineData("value too long")]
    public async Task WriteActionAsync_ShouldReportTheLineBound_WhenTheFieldThatMakesThe129thLineIsAlsoFaulty(string fault)
    {
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);
        var fields = TokenFields(MaxLines - 1);
        fields[MaxLines - 2] = fault switch
        {
            "line break in the value" => new("Var-cr", WithLineBreak("\r")),
            "NUL in the key" => new("Var-" + Head + "\0" + Tail, ValueToken),
            _ => new("Var-long", MarkedAscii(2000)),
        };

        var act = async () => await writer.WriteActionAsync("UserEvent", "1", fields);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        ShouldNameTheLineBoundOnly(thrown);
        ShouldCarryNoFragmentOf(thrown.Message, Head, Tail);
        await ShouldHoldNoByteThenWriteNextActionExactlyAsync(pipe, writer);
    }

    /// <summary>
    /// Fields that never end, counting each one pulled. A writer that reads far past the bound fails the test with
    /// <see cref="InvalidOperationException"/> instead of buffering without limit.
    /// </summary>
    private sealed class EndlessFields : IEnumerable<KeyValuePair<string, string>>
    {
        private const int Runaway = 100_000;

        public int Pulled { get; private set; }

        public bool Disposed { get; private set; }

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            try
            {
                while (true)
                {
                    if (Pulled == Runaway)
                        throw new InvalidOperationException(
                            string.Create(CultureInfo.InvariantCulture, $"The writer read {Runaway} fields of an endless list without refusing it."));
                    Pulled++;
                    yield return new("Var-" + Pulled.ToString("D6", CultureInfo.InvariantCulture), ValueToken);
                }
            }
            finally
            {
                Disposed = true;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
