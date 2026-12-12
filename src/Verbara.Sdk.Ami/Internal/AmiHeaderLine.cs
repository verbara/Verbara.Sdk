using System.Text;

namespace Verbara.Sdk.Ami.Internal;

/// <summary>
/// The rules a single AMI header line (<c>Key: Value</c>) must meet for Asterisk to read it as written, shared by
/// <see cref="AmiProtocolWriter"/> and <see cref="Actions.RawAction"/> so both refuse the same lines.
/// </summary>
internal static class AmiHeaderLine
{
    /// <summary>
    /// The most UTF-8 bytes in one header line that Asterisk reads whole: the key, <c>": "</c> and the value, the
    /// CRLF not counted. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0: a line of 1022 bytes is read whole; from
    /// 1023 bytes Asterisk refuses the action ("Failed to parse message: line too long"), and a line of exactly 1023
    /// bytes also makes it answer a second error that no action asked for.
    /// </summary>
    internal const int MaxHeaderLineBytes = 1022;

    /// <summary>
    /// The most header lines in one AMI message that Asterisk reads, the <c>Action</c> and <c>ActionID</c> lines
    /// counted and the blank line that ends the message not. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0: a
    /// message of 128 lines is read whole; one of 129 lines is refused as a whole ("Too many lines in message or
    /// allocation failure") and nothing of it runs.
    /// </summary>
    internal const int MaxMessageLines = 128;

    /// <summary>The length of <c>": "</c>, the separator between key and value.</summary>
    internal const int SeparatorBytes = 2;

    /// <summary>
    /// Whether <paramref name="value"/> holds U+0000. Asterisk reads a header value as a C string, so it cuts the value
    /// at a NUL and still runs the action with the shortened value.
    /// </summary>
    internal static bool ContainsNul(string value) => value.AsSpan().Contains('\0');

    /// <summary>
    /// Whether <paramref name="value"/> holds CR, LF or U+0000, in one vectorized pass. Valid strings take only this
    /// check; a hit is told apart with <see cref="ContainsLineBreak"/> on the cold path that throws.
    /// </summary>
    internal static bool ContainsLineBreakOrNul(string value) => value.AsSpan().ContainsAny('\r', '\n', '\0');

    /// <summary>Whether <paramref name="value"/> holds CR or LF.</summary>
    internal static bool ContainsLineBreak(string value) => value.AsSpan().ContainsAny('\r', '\n');

    /// <summary>
    /// The longest key, in characters, that a message refusing a too-long line names by its text; a longer one is
    /// named by its position, so the message stays short.
    /// </summary>
    internal const int MaxNamedKeyChars = 64;

    /// <summary>The UTF-8 bytes of the line <c>key: value</c>, the CRLF not counted.</summary>
    internal static int ByteCount(string key, string value) =>
        checked(Encoding.UTF8.GetByteCount(key) + SeparatorBytes + Encoding.UTF8.GetByteCount(value));

    /// <summary>Whether a line of <paramref name="lineBytes"/> UTF-8 bytes is longer than Asterisk reads whole.</summary>
    internal static bool IsTooLong(int lineBytes) => lineBytes > MaxHeaderLineBytes;
}
