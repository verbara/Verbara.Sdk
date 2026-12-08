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
    public async ValueTask<AgiRequest> ReadRequestAsync(CancellationToken ct = default)
    {
        var (lines, _) = await ReadHeaderLinesAsync(ct);
        return AgiRequest.Parse(lines);
    }

    /// <summary>
    /// Read the AGI request header, or <see langword="null"/> when the stream ends before the blank
    /// line that terminates it: a request is complete only at that line, so a connection that resets
    /// or closes first carries no request.
    /// </summary>
    internal async ValueTask<AgiRequest?> TryReadRequestAsync(CancellationToken ct = default)
    {
        var (lines, complete) = await ReadHeaderLinesAsync(ct);
        return complete ? AgiRequest.Parse(lines) : null;
    }

    private async ValueTask<(List<string> Lines, bool Complete)> ReadHeaderLinesAsync(CancellationToken ct)
    {
        var lines = new List<string>();

        while (true)
        {
            var line = await ReadLineAsync(ct);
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
    /// It is read by <see cref="ReadReplyAsync"/>, so it is set while the first reply after the notice is awaited, not
    /// when Asterisk sends it.
    /// </summary>
    public bool HangupNoticeReceived { get; private set; }

    /// <summary>
    /// Read the next AGI reply line from Asterisk, or <see langword="null"/> when the stream ends first. A <c>HANGUP</c>
    /// notice line is not a reply: it is skipped, and recorded in <see cref="HangupNoticeReceived"/>.
    /// </summary>
    public async ValueTask<AgiReply?> ReadReplyAsync(CancellationToken ct = default)
    {
        while (true)
        {
            var line = await ReadLineAsync(ct);
            if (line is null)
                return null;

            if (line == HangupNotice)
            {
                HangupNoticeReceived = true;
                continue;
            }

            return AgiReply.Parse(line);
        }
    }

    /// <summary>Read a single line (terminated by \n, with optional \r stripped).</summary>
    public async ValueTask<string?> ReadLineAsync(CancellationToken ct = default)
    {
        while (true)
        {
            var result = await _reader.ReadAsync(ct);
            var buffer = result.Buffer;

            if (TryReadLine(ref buffer, out var line))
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

    private static bool TryReadLine(ref ReadOnlySequence<byte> buffer, out string? line)
    {
        var reader = new SequenceReader<byte>(buffer);

        if (reader.TryReadTo(out ReadOnlySequence<byte> lineBytes, (byte)'\n'))
        {
            // Strip \r if present
            var text = lineBytes.IsSingleSegment
                ? Encoding.UTF8.GetString(lineBytes.FirstSpan)
                : Encoding.UTF8.GetString(lineBytes.ToArray());

            line = text.TrimEnd('\r');
            buffer = buffer.Slice(reader.Position);
            return true;
        }

        line = null;
        return false;
    }
}
