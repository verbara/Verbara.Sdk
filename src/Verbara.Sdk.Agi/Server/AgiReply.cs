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

    /// <summary>Extra data in parentheses, if any.</summary>
    public string? Extra { get; init; }

    /// <summary>
    /// The full raw reply line. For a usage error (status <c>520</c>) that Asterisk sends as a block of lines, from a
    /// line starting <c>520-</c> to one starting <c>520 </c>, it holds every line of the block joined by a line feed.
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
    /// The length in bytes of <see cref="RawLine"/> as Asterisk sent it, or <c>-1</c> when not known (a reply parsed
    /// from text, or a usage-error block). A line that ends inside a UTF-8 character decodes that part to U+FFFD, so its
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
