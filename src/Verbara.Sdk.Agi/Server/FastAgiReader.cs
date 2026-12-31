using System.Buffers;
using System.IO.Pipelines;
using System.Text;

namespace Verbara.Sdk.Agi.Server;

/// <summary>
/// Reads AGI protocol data from a PipeReader.
/// AGI uses simple line-based text protocol (lines terminated by \n).
/// </summary>
public sealed class FastAgiReader
{
    private static readonly byte[] Lf = "\n"u8.ToArray();

    // The line Asterisk sends on its own when the channel hangs up (res_agi); it answers no command.
    private const string HangupNotice = "HANGUP";

    private readonly PipeReader _reader;

    public FastAgiReader(PipeReader reader)
    {
        _reader = reader;
    }

    /// <summary>
    /// Read the AGI request header (agi_key: value lines until blank line).
    /// When the stream ends before the blank line, the request is parsed from the lines read so far
    /// (none at all gives a request whose <see cref="AgiRequest.Script"/> is <see langword="null"/>).
    /// </summary>
    /// <remarks>
    /// The lines are parsed by <see cref="AgiRequest.Parse"/>, which refuses a block whose values hold a line feed where
    /// that shows (a variable twice, out of Asterisk's order, or a line that is not a variable).
    /// </remarks>
    /// <exception cref="AgiException">
    /// The block is refused: it is not one Asterisk writes for values with no line feed.
    /// </exception>
    public async ValueTask<AgiRequest> ReadRequestAsync(CancellationToken ct = default)
    {
        var (lines, _) = await ReadHeaderLinesAsync(ct).ConfigureAwait(false);
        return AgiRequest.Parse(lines);
    }

    /// <summary>
    /// Read the AGI request header, or <see langword="null"/> when the stream ends before the blank
    /// line that terminates it: a request is complete only at that line, so a connection that resets
    /// or closes first carries no request. A complete block that <see cref="AgiRequest.Parse"/> refuses also gives
    /// <see langword="null"/>, with the reason in <see cref="RequestRefusal"/>.
    /// </summary>
    internal async ValueTask<AgiRequest?> TryReadRequestAsync(CancellationToken ct = default)
    {
        var (lines, complete) = await ReadHeaderLinesAsync(ct).ConfigureAwait(false);
        if (!complete)
            return null;

        if (AgiRequest.TryParse(lines, out var request, out var refusal))
            return request;

        RequestRefusal = refusal;
        return null;
    }

    /// <summary>
    /// Why <see cref="TryReadRequestAsync"/> refused a complete block, or <see langword="null"/> when it did not.
    /// </summary>
    internal string? RequestRefusal { get; private set; }

    private async ValueTask<(List<string> Lines, bool Complete)> ReadHeaderLinesAsync(CancellationToken ct)
    {
        var lines = new List<string>();

        while (true)
        {
            var line = await ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                return (lines, false);
            }

            if (line.Length == 0)
            {
                return (lines, true);
            }

            lines.Add(line);
        }
    }

    /// <summary>
    /// Whether a <c>HANGUP</c> notice has been read: Asterisk sends that line on its own when the channel hangs up.
    /// It is read by <see cref="ReadReplyAsync"/>, or by <c>AgiChannel</c>'s fenced reads, which read raw lines and
    /// record each notice they find, so it is set while a reply after the notice is awaited, not when Asterisk sends it.
    /// <c>AgiChannel</c> also sets it for a <c>511</c> it drops in the call after a cancelled digits read.
    /// </summary>
    public bool HangupNoticeReceived { get; private set; }

    /// <summary>
    /// Read the next AGI reply from Asterisk, or <see langword="null"/> when the stream ends first. A <c>HANGUP</c>
    /// notice line is not a reply: it is skipped, and recorded in <see cref="HangupNoticeReceived"/>.
    /// </summary>
    /// <remarks>
    /// A reply is one line, except a usage error: Asterisk answers a command whose syntax it rejects with a block that
    /// opens with a line starting <c>520-</c>, carries the command's usage text, and ends with the first line starting
    /// <c>520 </c> (<c>520 End of proper usage.</c>). The whole block is read as one reply, with
    /// <see cref="AgiReply.StatusCode"/> <c>520</c> and <see cref="AgiReply.RawLine"/> holding every line of the block
    /// joined by a line feed, so the next command reads its own reply. Lines inside the block are taken as text whatever
    /// they hold, a usage example of a success reply included; a <c>HANGUP</c> notice inside it is skipped and recorded
    /// as between replies. When the stream ends inside the block, the result is <see langword="null"/>: an incomplete
    /// block is not a reply.
    /// <para>
    /// A line whose status is <c>100</c> is interim, not a reply: it is skipped, and the reply is the line that follows
    /// it. Asterisk sends one for <c>GOSUB</c>, the only AGI command that does: <c>100 result=0 Trying...</c> as the
    /// subroutine starts, then <c>200 result=0 Gosub complete</c> once it returns, so the reply to <c>GOSUB</c> arrives
    /// when the subroutine has finished. When the stream ends after an interim line, the result is
    /// <see langword="null"/>. Inside a usage-error block a <c>100</c> line is text. A subroutine that hangs the channel
    /// up ends with <c>200 result=0 Gosub complete (abnormal exit)</c> and a <c>HANGUP</c> notice right behind it, often
    /// in the same read of the connection: the call returns the <c>200</c> line and leaves the notice for the next call,
    /// which records it.
    /// </para>
    /// <para>
    /// Cancelling <paramref name="ct"/> stops the wait, not the reply: whatever Asterisk sends for that command, or the
    /// rest of a block already started, is still on the connection and is read by the next call as its own reply. After
    /// a cancelled read the channel is out of step; close the connection rather than send another command.
    /// </para>
    /// </remarks>
    public async ValueTask<AgiReply?> ReadReplyAsync(CancellationToken ct = default)
    {
        while (true)
        {
            var line = await ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                return null;

            if (line == HangupNotice)
            {
                HangupNoticeReceived = true;
                continue;
            }

            if (line.StartsWith(InterimReplyStart, StringComparison.Ordinal))
                continue;

            if (line.StartsWith(UsageBlockStart, StringComparison.Ordinal))
                return await ReadUsageBlockAsync(line, ct).ConfigureAwait(false);

            return AgiReply.Parse(line, _lastLineByteCount);
        }
    }

    // GOSUB sends "100 result=0 Trying..." before its final reply (app_stack).
    private const string InterimReplyStart = "100 ";

    // A usage error opens with "520-" and ends at the first line starting "520 " (res_agi).
    private const string UsageBlockStart = "520-";
    private const string UsageBlockEnd = "520 ";
    private const int UsageErrorStatus = 520;

    internal async ValueTask<AgiReply?> ReadUsageBlockAsync(string firstLine, CancellationToken ct)
    {
        var block = new StringBuilder(firstLine);
        while (true)
        {
            var line = await ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                return null;

            if (line == HangupNotice)
            {
                HangupNoticeReceived = true;
                continue;
            }

            block.Append('\n').Append(line);
            if (line.StartsWith(UsageBlockEnd, StringComparison.Ordinal))
                return new AgiReply { StatusCode = UsageErrorStatus, RawLine = block.ToString() };
        }
    }

    /// <summary>Read a single line (terminated by \n, with optional \r stripped).</summary>
    public async ValueTask<string?> ReadLineAsync(CancellationToken ct = default)
    {
        while (true)
        {
            var result = await _reader.ReadAsync(ct).ConfigureAwait(false);
            var buffer = result.Buffer;

            if (TryReadLine(ref buffer, out var line, out _lastLineByteCount))
            {
                _reader.AdvanceTo(buffer.Start);
                return line;
            }

            _reader.AdvanceTo(buffer.Start, buffer.End);

            if (result.IsCompleted)
            {
                return null;
            }
        }
    }

    /// <summary>Records a <c>HANGUP</c> notice read by a caller that reads raw lines.</summary>
    internal void RecordHangupNotice() => HangupNoticeReceived = true;

    /// <summary>
    /// Read one line as received, without its line feed and with every CR kept, and its length in bytes; or
    /// (<see langword="null"/>, 0) when the stream ends first, a partial last line included.
    /// </summary>
    internal async ValueTask<(string? Line, int ByteCount)> ReadRawLineAsync(CancellationToken ct)
    {
        while (true)
        {
            var result = await _reader.ReadAsync(ct).ConfigureAwait(false);
            var buffer = result.Buffer;
            var reader = new SequenceReader<byte>(buffer);
            if (reader.TryReadTo(out ReadOnlySequence<byte> lineBytes, (byte)'\n'))
            {
                var text = lineBytes.IsSingleSegment
                    ? Encoding.UTF8.GetString(lineBytes.FirstSpan)
                    : Encoding.UTF8.GetString(lineBytes.ToArray());
                // Measured before the advance, which returns the line's segments to the pool.
                var byteCount = (int)lineBytes.Length;
                _reader.AdvanceTo(reader.Position);
                return (text, byteCount);
            }

            _reader.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted)
                return (null, 0);
        }
    }

    // The number of bytes of the last line ReadLineAsync returned, as received, without the CR characters that ended
    // it: a value's length in bytes cannot be read back from its text once a cut character has decoded to U+FFFD.
    private int _lastLineByteCount;

    private static bool TryReadLine(ref ReadOnlySequence<byte> buffer, out string? line, out int byteCount)
    {
        var reader = new SequenceReader<byte>(buffer);

        if (reader.TryReadTo(out ReadOnlySequence<byte> lineBytes, (byte)'\n'))
        {
            // Strip \r if present
            var text = lineBytes.IsSingleSegment
                ? Encoding.UTF8.GetString(lineBytes.FirstSpan)
                : Encoding.UTF8.GetString(lineBytes.ToArray());

            line = text.TrimEnd('\r');
            // Each CR removed is one character decoded from one byte.
            byteCount = (int)lineBytes.Length - (text.Length - line.Length);
            buffer = buffer.Slice(reader.Position);
            return true;
        }

        line = null;
        byteCount = 0;
        return false;
    }
}
