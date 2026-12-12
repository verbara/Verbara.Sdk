using System.Buffers;
using System.IO.Pipelines;
using System.Text;

namespace Verbara.Sdk.Ami.Internal;

/// <summary>
/// Parses AMI protocol messages from a PipeReader.
/// AMI protocol format:
///   Key: Value\r\n
///   Key: Value\r\n
///   \r\n              (blank line = message boundary)
///
/// Special cases:
///   - "Response: Follows" → multiline body until "--END COMMAND--"
///   - Duplicate keys → last value wins (consistent with asterisk-java)
///   - Protocol identifier line: "Asterisk Call Manager/X.Y.Z"
///
/// String optimization: keys and common values are interned via AmiStringPool.
/// Field parsing uses span-based byte scanning to avoid intermediate string allocations.
/// </summary>
public sealed class AmiProtocolReader
{
    private static readonly byte[] CrLf = "\r\n"u8.ToArray();
    private static readonly byte[] EndCommandMarker = "--END COMMAND--"u8.ToArray();

    private readonly PipeReader _reader;

    public AmiProtocolReader(PipeReader reader)
    {
        _reader = reader;
    }

    /// <summary>
    /// How many messages the end of the stream cut before their blank line, each discarded rather than returned. A
    /// stream ends at most once, so this is 0 or 1 for the reader of one session.
    /// </summary>
    internal int DiscardedFragments { get; private set; }

    /// <summary>
    /// The <c>Event</c> of the last discarded fragment, or <c>Response: </c> and its status, or <see langword="null"/>
    /// when the fragment had neither.
    /// </summary>
    internal string? LastDiscardedFragmentType { get; private set; }

    /// <summary>How many complete fields the last discarded fragment had read.</summary>
    internal int LastDiscardedFragmentFieldCount { get; private set; }

    /// <summary>
    /// Reads the next complete AMI message.
    /// Returns null when the connection is closed (pipe completed), including when it closed in the middle of a
    /// message: the fields read before the close are discarded and counted in <see cref="DiscardedFragments"/>.
    /// </summary>
    public async ValueTask<AmiMessage?> ReadMessageAsync(CancellationToken cancellationToken = default)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool isCommandResponse = false;
        StringBuilder? commandOutput = null;

        while (true)
        {
            var result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var buffer = result.Buffer;

            while (TryReadLine(ref buffer, out var line))
            {
                if (line.Length == 0)
                {
                    // Blank line = message boundary
                    if (fields.Count > 0)
                    {
                        if (commandOutput is not null)
                        {
                            fields["__CommandOutput"] = commandOutput.ToString();
                        }

                        _reader.AdvanceTo(buffer.Start);
                        return new AmiMessage(fields);
                    }

                    // Skip leading blank lines
                    continue;
                }

                // Command response body: all lines are body until --END COMMAND--
                if (isCommandResponse)
                {
                    if (StartsWithEndCommand(line))
                    {
                        isCommandResponse = false;
                    }
                    else
                    {
                        commandOutput ??= new StringBuilder();
                        commandOutput.AppendLine(GetString(line));
                    }

                    continue;
                }

                // Fast path: parse field directly from bytes (no intermediate string allocation)
                if (TryParseFieldBytes(line, out var key, out var value))
                {
                    // Accumulate "Output:" lines into __CommandOutput (Asterisk 22+ format).
                    // Length fast-path short-circuits 99%+ of keys before the OrdinalIgnoreCase
                    // compare. Measured: ~71 ns/event regression vs v1.0 (9-field Newchannel);
                    // length check restores baseline while preserving Asterisk 22 compat (c2b49b3).
                    if (key.Length == 6 && key.Equals("Output", StringComparison.OrdinalIgnoreCase))
                    {
                        commandOutput ??= new StringBuilder();
                        commandOutput.AppendLine(value);
                    }
                    else
                    {
                        fields[key] = value;
                    }

                    if (commandOutput is null
                        && key.Equals("Response", StringComparison.OrdinalIgnoreCase)
                        && value.Equals("Follows", StringComparison.OrdinalIgnoreCase))
                    {
                        commandOutput = new StringBuilder();
                    }

                    continue;
                }

                // Slow path: no colon found — command output start or protocol identifier
                if (commandOutput is not null)
                {
                    // First non-header line after Response: Follows
                    isCommandResponse = true;
                    if (StartsWithEndCommand(line))
                    {
                        isCommandResponse = false;
                    }
                    else
                    {
                        commandOutput.AppendLine(GetString(line));
                    }
                }
                else
                {
                    // Protocol identifier or unparseable line
                    var lineStr = GetString(line);
                    if (IsProtocolIdentifierLine(lineStr))
                    {
                        fields["__ProtocolIdentifier"] = lineStr;
                        _reader.AdvanceTo(buffer.Start);
                        return new AmiMessage(fields);
                    }
                }
            }

            _reader.AdvanceTo(buffer.Start, buffer.End);

            if (result.IsCompleted)
            {
                // The stream ended before the blank line that ends a message: what was read of it is a fragment, not an
                // event or a response, so it is discarded and counted, never returned as a message.
                if (fields.Count > 0 || commandOutput is not null || !buffer.IsEmpty)
                {
                    DiscardedFragments++;
                    LastDiscardedFragmentType = fields.TryGetValue("Event", out var eventType) ? eventType
                        : fields.TryGetValue("Response", out var response) ? "Response: " + response
                        : null;
                    LastDiscardedFragmentFieldCount = fields.Count;
                }

                return null;
            }
        }
    }

    /// <summary>
    /// Whether a line is the protocol identifier a peer sends first on a new AMI socket
    /// (<c>Asterisk Call Manager/X.Y.Z</c>, or the OpenPBX form). The one predicate for the connect's first line and for
    /// <see cref="ReadMessageAsync"/>.
    /// </summary>
    internal static bool IsProtocolIdentifierLine(string line) =>
        line.Contains("Asterisk Call Manager", StringComparison.OrdinalIgnoreCase)
        || line.Contains("OpenPBX Call Manager", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the first non-blank line a peer sends on a new socket, and says whether it is the protocol identifier. The
    /// line ends at LF, with or without a CR before it; blank lines before it are skipped, and the bytes after its ending
    /// stay in the pipe for the next read. A line longer than <see cref="AmiHeaderLine.MaxHeaderLineBytes"/>, or that
    /// many bytes and more with no line ending yet, ends the read at once as not the identifier: a peer that streams
    /// bytes and never ends a line does not hold the caller until its timeout. The line itself is not returned: the peer
    /// is not trusted yet, and what is said about it carries only its length.
    /// </summary>
    internal async ValueTask<AmiFirstLine> ReadFirstLineAsync(CancellationToken cancellationToken = default)
    {
        const byte Lf = (byte)'\n';

        while (true)
        {
            var result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var buffer = result.Buffer;

            while (buffer.PositionOf(Lf) is { } lf)
            {
                var line = buffer.Slice(0, lf);
                if (line.Length > 0 && EndsWithCr(line))
                    line = line.Slice(0, line.Length - 1);

                buffer = buffer.Slice(buffer.GetPosition(1, lf));
                if (line.Length == 0)
                    continue;

                // Read before the advance, which hands the line's memory back to the pipe.
                var isIdentifier = line.Length <= AmiHeaderLine.MaxHeaderLineBytes
                    && IsProtocolIdentifierLine(GetString(line));
                _reader.AdvanceTo(buffer.Start);
                return new AmiFirstLine(isIdentifier, line.Length, Ended: true, StreamEnded: false);
            }

            // No line ending yet. A trailing CR may be the first half of one, so it is not counted against the bound.
            var pending = buffer.Length > 0 && EndsWithCr(buffer) ? buffer.Length - 1 : buffer.Length;
            _reader.AdvanceTo(buffer.Start, buffer.End);
            if (pending > AmiHeaderLine.MaxHeaderLineBytes)
                return new AmiFirstLine(IsIdentifier: false, pending, Ended: false, StreamEnded: false);

            if (result.IsCompleted)
                return new AmiFirstLine(IsIdentifier: false, pending, Ended: false, StreamEnded: true);
        }
    }

    private static bool EndsWithCr(ReadOnlySequence<byte> bytes)
    {
        Span<byte> last = stackalloc byte[1];
        bytes.Slice(bytes.Length - 1).CopyTo(last);
        return last[0] == (byte)'\r';
    }

    /// <summary>
    /// Parse a "Key: Value" field directly from bytes without materializing the full line string.
    /// Key is resolved via AmiStringPool (interned for known keys).
    /// Value is resolved via AmiStringPool (interned for common values).
    /// </summary>
    private static bool TryParseFieldBytes(ReadOnlySequence<byte> line, out string key, out string value)
    {
        if (line.IsSingleSegment)
            return ParseFieldSpan(line.FirstSpan, out key, out value);

        if (line.Length <= 512)
        {
            Span<byte> buf = stackalloc byte[(int)line.Length];
            line.CopyTo(buf);
            return ParseFieldSpan(buf, out key, out value);
        }

        key = default!;
        value = default!;
        return false;
    }

    private static bool ParseFieldSpan(ReadOnlySpan<byte> span, out string key, out string value)
    {
        const byte Colon = (byte)':';
        const byte Space = (byte)' ';

        var colonIdx = span.IndexOf(Colon);
        if (colonIdx <= 0)
        {
            key = default!;
            value = default!;
            return false;
        }

        // Extract key (before colon, trim trailing spaces)
        var keySpan = span[..colonIdx];
        while (keySpan.Length > 0 && keySpan[^1] == Space)
            keySpan = keySpan[..^1];

        // Extract value (after colon, trim leading/trailing spaces)
        var valueSpan = span[(colonIdx + 1)..];
        while (valueSpan.Length > 0 && valueSpan[0] == Space)
            valueSpan = valueSpan[1..];
        while (valueSpan.Length > 0 && valueSpan[^1] == Space)
            valueSpan = valueSpan[..^1];

        key = AmiStringPool.GetKey(keySpan);
        value = AmiStringPool.GetValue(valueSpan);
        return true;
    }

    /// <summary>
    /// Check if a line starts with "--END COMMAND--" using byte comparison.
    /// </summary>
    private static bool StartsWithEndCommand(ReadOnlySequence<byte> line)
    {
        if (line.Length < EndCommandMarker.Length)
            return false;

        if (line.IsSingleSegment)
            return line.FirstSpan.StartsWith(EndCommandMarker);

        return CheckEndCommandMultiSegment(line);
    }

    private static bool CheckEndCommandMultiSegment(ReadOnlySequence<byte> line)
    {
        Span<byte> buf = stackalloc byte[EndCommandMarker.Length];
        line.Slice(0, EndCommandMarker.Length).CopyTo(buf);
        return buf.SequenceEqual(EndCommandMarker);
    }

    /// <summary>
    /// Try to read a single line (terminated by \r\n) from the buffer.
    /// Advances the buffer past the consumed line including the \r\n.
    /// </summary>
    private static bool TryReadLine(ref ReadOnlySequence<byte> buffer, out ReadOnlySequence<byte> line)
    {
        var reader = new SequenceReader<byte>(buffer);

        if (reader.TryReadTo(out ReadOnlySequence<byte> lineBytes, CrLf.AsSpan()))
        {
            line = lineBytes;
            buffer = buffer.Slice(reader.Position);
            return true;
        }

        line = default;
        return false;
    }

    private static string GetString(ReadOnlySequence<byte> sequence)
    {
        if (sequence.IsSingleSegment)
        {
            return Encoding.UTF8.GetString(sequence.FirstSpan);
        }

        return Encoding.UTF8.GetString(sequence.ToArray());
    }
}

/// <summary>What <see cref="AmiProtocolReader.ReadFirstLineAsync"/> read of a peer's first line.</summary>
/// <param name="IsIdentifier">Whether the line is the protocol identifier.</param>
/// <param name="Length">The bytes of the line read, its ending and the blank lines before it not counted.</param>
/// <param name="Ended">Whether the line ended; when not, the read stopped at the bound or at the end of the stream.</param>
/// <param name="StreamEnded">Whether the peer closed the stream before a line ended.</param>
internal readonly record struct AmiFirstLine(bool IsIdentifier, long Length, bool Ended, bool StreamEnded);

/// <summary>
/// Represents a parsed AMI protocol message (event, response, or protocol identifier).
/// </summary>
public sealed class AmiMessage
{
    private readonly Dictionary<string, string> _fields;

    public AmiMessage(Dictionary<string, string> fields)
    {
        _fields = fields;
    }

    /// <summary>Get a field value by key (case-insensitive). Returns null if not found.</summary>
    public string? this[string key] =>
        _fields.TryGetValue(key, out var value) ? value : null;

    /// <summary>Whether this message contains the given key.</summary>
    public bool ContainsKey(string key) => _fields.ContainsKey(key);

    /// <summary>All field keys in this message.</summary>
    public IEnumerable<string> Keys => _fields.Keys;

    /// <summary>All fields as a read-only dictionary.</summary>
    public IReadOnlyDictionary<string, string> Fields => _fields;

    /// <summary>True if this is a protocol identifier message.</summary>
    public bool IsProtocolIdentifier => _fields.ContainsKey("__ProtocolIdentifier");

    /// <summary>True if this is an event message: it carries an <c>Event</c> header.</summary>
    /// <remarks>
    /// An event may also carry a <c>Response</c> header — Asterisk's <c>OriginateResponse</c> (the originate's outcome)
    /// and <c>ChallengeResponseFailed</c> (the digest a client sent) do, and a <c>UserEvent</c> carries whatever
    /// headers its sender gave it. It is still an event, and <see cref="IsResponse"/> is <see langword="false"/> for it.
    /// </remarks>
    public bool IsEvent => _fields.ContainsKey("Event");

    /// <summary>
    /// True if this is a response message: it carries a <c>Response</c> header and no <c>Event</c> header.
    /// </summary>
    /// <remarks>
    /// Every response Asterisk sends starts with <c>Response</c> and carries no <c>Event</c> header; a message that
    /// carries both is an event (<see cref="IsEvent"/>), whose <c>Response</c> is one of its own fields, never the
    /// answer to a pending action. In 2.6.1 and earlier this property was <see langword="true"/> for such an event.
    /// </remarks>
    public bool IsResponse => _fields.ContainsKey("Response") && !_fields.ContainsKey("Event");

    /// <summary>The event type name, or null if not an event.</summary>
    public string? EventType => this["Event"];

    /// <summary>The response status ("Success", "Error", "Follows"), or null.</summary>
    public string? ResponseStatus => this["Response"];

    /// <summary>The ActionID field for correlating responses to actions.</summary>
    public string? ActionId => this["ActionID"];

    /// <summary>Command output for "Response: Follows" messages.</summary>
    public string? CommandOutput => this["__CommandOutput"];

    /// <summary>Protocol identifier string (e.g., "Asterisk Call Manager/6.0.0").</summary>
    public string? ProtocolIdentifier => this["__ProtocolIdentifier"];
}
