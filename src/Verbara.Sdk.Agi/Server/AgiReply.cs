using System.Globalization;

namespace Verbara.Sdk.Agi.Server;

/// <summary>
/// Represents an AGI reply from Asterisk.
/// Format: "code result=value [extra]"
/// Example: "200 result=0" or "200 result=1 (speech)" or "510 Invalid command"
/// </summary>
public sealed class AgiReply
{
    /// <summary>
    /// AGI status code (200=success, 510=invalid, 520=usage). A usage error is <c>520</c> whether Asterisk sent it as
    /// one line or as a block of lines (see <see cref="RawLine"/>).
    /// </summary>
    public int StatusCode { get; init; }

    /// <summary>The result value after "result=".</summary>
    public string Result { get; init; } = string.Empty;

    /// <summary>
    /// The text between the first <c>(</c> after <c>result=</c> and the first <c>)</c> after it; the rest of the line when
    /// there is a <c>(</c> but no <c>)</c>; <see langword="null"/> when the reply has no <c>(</c> after <c>result=</c>, or
    /// no <c>result=</c>.
    /// </summary>
    /// <remarks>
    /// The cut at the first <c>)</c> is kept for every command. It loses what follows: a value holding <c>)</c>, which
    /// Asterisk sends unescaped (<c>a)b</c> arrives as <c>200 result=1 (a)b)</c> and reads <c>a</c> here), and the fields
    /// after the parenthesis (<c>endpos=</c>). Those are in <see cref="RawLine"/>, and these readers take them from it:
    /// <c>AgiChannel.GetVariableAsync</c>, <c>GetFullVariableAsync</c> and <c>DatabaseGetAsync</c> for a whole value, and
    /// <see cref="RecordFileReason"/> and <see cref="RecordFileEndPosition"/> for a <c>RECORD FILE</c> reply.
    /// </remarks>
    public string? Extra { get; init; }

    /// <summary>
    /// The full raw reply line. For a usage error (status <c>520</c>) that Asterisk sends as a block of lines, from a
    /// line starting <c>520-</c> to one starting <c>520 </c>, it holds every line of the block joined by a line feed. For
    /// the reply to a <c>SpeechRecognizeCommand</c>, a <c>ReceiveTextCommand</c> or a <c>GetDataCommand</c> sent through
    /// <c>AgiChannel.SendCommandAsync</c>, whose text can hold line feeds, it holds every line of the reply joined the same
    /// way.
    /// </summary>
    public string RawLine { get; init; } = string.Empty;

    /// <summary>Whether this is a success reply (code 200).</summary>
    public bool IsSuccess => StatusCode == 200;

    /// <summary>The result as an integer, or -1 if not numeric.</summary>
    public int ResultAsInt => int.TryParse(Result, out var v) ? v : -1;

    /// <summary>
    /// The result read as a character code, for the commands that report a key: <c>STREAM FILE</c>, <c>GET OPTION</c>,
    /// <c>CONTROL STREAM FILE</c>, <c>WAIT FOR DIGIT</c>, the <c>SAY</c> commands and <c>RECEIVE CHAR</c>.
    /// </summary>
    /// <remarks>
    /// Asterisk sends a key as its character code (<c>result=49</c> for <c>1</c>, <c>result=48</c> for <c>0</c>) and
    /// <c>result=0</c> when no key was pressed. The value is the character with that code, or <c>'\0'</c> when the
    /// result is <c>0</c> (no key), negative (<c>-1</c>: an error, or the channel went away), not an integer, or beyond
    /// <see cref="char.MaxValue"/>. <c>'\0'</c> therefore does not tell no key from an error: <see cref="ResultAsInt"/>
    /// does. Up to 2.11.x a one-character result was returned as that character, so <c>result=0</c> read as the digit
    /// <c>0</c>. <c>GET DATA</c> sends the digits typed as text; read them from <see cref="Result"/>.
    /// </remarks>
    public char ResultAsChar => ResultAsInt is > 0 and <= char.MaxValue ? (char)ResultAsInt : '\0';

    /// <summary>
    /// For a <c>RECORD FILE</c> reply: why the recording stopped, the word in parentheses after the <c>result=</c> integer
    /// (<c>timeout</c>, <c>dtmf</c>, <c>hangup</c>, <c>writefile</c>, <c>randomerror</c>), or <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Read from <see cref="RawLine"/> when it has the shape <c>200 result=&lt;integer&gt;</c>, then optionally
    /// <c> (&lt;word&gt;)</c>, then optionally <c> endpos=&lt;integer&gt;</c>, and nothing else; any other line reads
    /// <see langword="null"/> here and in <see cref="RecordFileEndPosition"/>. A reply with no parenthesis reads
    /// <see langword="null"/>. Meant for the reply to a <c>RECORD FILE</c> sent through <c>AgiChannel.SendCommandAsync</c>;
    /// another command's reply of the same shape is read the same way.
    /// </para>
    /// <para>
    /// Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>timeout</c>: the timeout ran out, or the silence detector (<c>s=</c>) stopped the recording. The two send the
    /// same reply and cannot be told apart. The <c>result=</c> of a <c>(timeout)</c> reply is not a code: it was <c>0</c>
    /// or <c>1</c> with sound recorded, <c>0</c> with none, and <c>1990</c> to <c>1997</c> after a silence stop.
    /// </description></item>
    /// <item><description>
    /// <c>dtmf</c>: one of the escape digits stopped it; <c>result=</c> is the key's character code (<c>35</c> for
    /// <c>#</c>).
    /// </description></item>
    /// <item><description>
    /// <c>randomerror</c>: a key was pressed during the beep; <c>result=</c> is the key's character code.
    /// </description></item>
    /// <item><description>
    /// <c>hangup</c>: the channel hung up (<c>result=-1</c>); Asterisk's <c>HANGUP</c> notice follows the reply.
    /// </description></item>
    /// <item><description>
    /// <c>writefile</c>: Asterisk could not open the file to write, for example in a format it does not have
    /// (<c>result=-1</c>, no <c>endpos=</c>).
    /// </description></item>
    /// </list>
    /// </remarks>
    public string? RecordFileReason => TryReadRecordFile(RawLine, out var reason, out _) ? reason : null;

    /// <summary>
    /// For a <c>RECORD FILE</c> reply: the integer of its <c>endpos=</c> field, the position in samples where the
    /// recording ended, or <see langword="null"/> when the reply has none.
    /// </summary>
    /// <remarks>
    /// Read from the same shape as <see cref="RecordFileReason"/>; any other line reads <see langword="null"/>. Asterisk
    /// sends no <c>endpos=</c> with <c>(writefile)</c>. Measured: <c>0</c> when nothing was recorded or a key or a
    /// hang-up stopped it at once, <c>8000</c> or <c>8160</c> after one second of sound in <c>ulaw</c>.
    /// </remarks>
    public long? RecordFileEndPosition => TryReadRecordFile(RawLine, out _, out var endPosition) ? endPosition : null;

    private const string RecordFileReplyStart = "200 result=";
    private const string EndPositionField = " endpos=";

    /// <summary>
    /// Reads <c>200 result=&lt;integer&gt;[ (&lt;word&gt;)][ endpos=&lt;integer&gt;]</c>, and nothing else, from
    /// <paramref name="raw"/>.
    /// </summary>
    private static bool TryReadRecordFile(string raw, out string? reason, out long? endPosition)
    {
        reason = null;
        endPosition = null;
        var line = raw.AsSpan().TrimEnd();
        if (!line.StartsWith(RecordFileReplyStart, StringComparison.Ordinal))
            return false;

        var rest = line[RecordFileReplyStart.Length..];
        var resultEnd = rest.IndexOf(' ');
        var result = resultEnd < 0 ? rest : rest[..resultEnd];
        if (!long.TryParse(result, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            return false;

        rest = resultEnd < 0 ? [] : rest[resultEnd..];
        string? word = null;
        if (rest.StartsWith(" (", StringComparison.Ordinal))
        {
            var close = rest.IndexOf(')');
            if (close < 3)
                return false;

            var inner = rest[2..close];
            if (inner.ContainsAnyExceptInRange('a', 'z'))
                return false;

            word = inner.ToString();
            rest = rest[(close + 1)..];
        }

        long? position = null;
        if (rest.StartsWith(EndPositionField, StringComparison.Ordinal))
        {
            if (!long.TryParse(rest[EndPositionField.Length..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
                return false;

            position = value;
            rest = [];
        }

        if (!rest.IsEmpty)
            return false;

        reason = word;
        endPosition = position;
        return true;
    }

    /// <summary>
    /// The length in bytes of <see cref="RawLine"/> as Asterisk sent it, or <c>-1</c> when not known (a reply parsed
    /// from text, a usage-error block, or a reply of several lines). A line that ends inside a UTF-8 character decodes that part to U+FFFD, so its
    /// length cannot be read back from the text.
    /// </summary>
    internal int RawLineByteCount { get; init; } = -1;

    /// <summary>Parse a raw AGI reply line.</summary>
    public static AgiReply Parse(string line) => Parse(line, -1);

    /// <summary>
    /// Parse a reply line read from the connection, whose length in bytes as received is <paramref name="byteCount"/>
    /// (<c>-1</c> when not known).
    /// </summary>
    internal static AgiReply Parse(string line, int byteCount)
    {
        // Format: "code result=value (extra)" or "code message"
        var spaceIdx = line.IndexOf(' ');
        if (spaceIdx < 0)
        {
            return new AgiReply { StatusCode = int.TryParse(line, out var c) ? c : -1, RawLine = line, RawLineByteCount = byteCount };
        }

        var code = int.TryParse(line.AsSpan(0, spaceIdx), out var statusCode) ? statusCode : -1;
        var rest = line[(spaceIdx + 1)..];

        var result = string.Empty;
        string? extra = null;

        var resultIdx = rest.IndexOf("result=", StringComparison.Ordinal);
        if (resultIdx >= 0)
        {
            var valueStart = resultIdx + 7;
            var valueEnd = rest.IndexOf(' ', valueStart);
            result = valueEnd >= 0 ? rest[valueStart..valueEnd] : rest[valueStart..];

            // Check for extra in parentheses
            var parenStart = rest.IndexOf('(', valueStart);
            if (parenStart >= 0)
            {
                var parenEnd = rest.IndexOf(')', parenStart);
                extra = parenEnd >= 0 ? rest[(parenStart + 1)..parenEnd] : rest[(parenStart + 1)..];
            }
        }

        return new AgiReply { StatusCode = code, Result = result, Extra = extra, RawLine = line, RawLineByteCount = byteCount };
    }
}
