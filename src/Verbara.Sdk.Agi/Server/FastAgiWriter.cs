using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Pipelines;
using System.Text;

namespace Verbara.Sdk.Agi.Server;

/// <summary>
/// Writes AGI commands to a PipeWriter.
/// Commands are sent as single lines terminated by \n, each at most 8191 bytes with its line feed and free of
/// CR, LF and NUL; a command that is not is refused before any byte is written.
/// </summary>
public sealed class FastAgiWriter
{
    private readonly PipeWriter _writer;

    public FastAgiWriter(PipeWriter writer)
    {
        _writer = writer;
    }

    /// <summary>
    /// The most bytes one AGI command line may take, its line feed included. Asterisk reads each command with
    /// <c>fgets</c> into an 8192-byte buffer, so it takes at most 8191 bytes per line: a longer line is cut there
    /// and the rest runs as a separate command. Measured on Asterisk 22, 23 and 24.
    /// </summary>
    internal const int MaxLineBytes = 8191;

    /// <summary>Send an AGI command string.</summary>
    /// <remarks>
    /// The command is sent as one line: its UTF-8 bytes followed by a line feed. It is checked whole before any
    /// byte is written, and never truncated: a command Asterisk would not read as exactly this one command is
    /// refused with <see cref="ArgumentException"/>, nothing is written, and the writer stays usable.
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="command"/> contains a line break (CR or LF), which would split one command into
    /// several on the wire; or contains a NUL character, at which Asterisk stops reading the command and splices
    /// the next one into it; or its UTF-8 bytes plus the line feed exceed 8191 bytes, the longest line Asterisk
    /// reads as one command (a longer one is cut and its rest runs as another command). Nothing is written, and
    /// the message does not include the command text.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> is cancelled when the call is made: nothing is written, so no byte of the command is left
    /// in the <see cref="PipeWriter"/> to go out with the next flush. A cancel that lands once the write has started
    /// stops only the wait for the flush: the command is on its way, or, cancelled in the instant before the flush
    /// commits it, goes out with the next flush.
    /// </exception>
    public async ValueTask SendCommandAsync(string command, CancellationToken ct = default)
    {
        BufferCommand(command, ct);
        await FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks <paramref name="command"/> as <see cref="SendCommandAsync"/> does and, when it passes, hands its line to the
    /// <see cref="PipeWriter"/> without flushing it. Every exception is thrown before any byte is handed over, the
    /// cancellation of <paramref name="ct"/> included; once this returns, the line goes out with the next flush.
    /// </summary>
    internal void BufferCommand(string command, CancellationToken ct)
    {
        ThrowIfLineBreakOrNul(command);

        // Checked before any byte is advanced: a flush that sees the token cancelled commits nothing, and the bytes it
        // leaves behind would go out with the next command.
        ct.ThrowIfCancellationRequested();

        var bytes = LineBytes(command);
        var span = _writer.GetSpan(bytes);

        var written = Encoding.UTF8.GetBytes(command, span);
        span[written] = (byte)'\n';

        _writer.Advance(written + 1);
    }

    /// <summary>
    /// Checks <paramref name="command"/> as <see cref="BufferCommand"/> does, with its exceptions, and hands nothing over.
    /// </summary>
    internal static void CheckCommand(string command)
    {
        ThrowIfLineBreakOrNul(command);
        _ = LineBytes(command);
    }

    private static void ThrowIfLineBreakOrNul(string command)
    {
        // The NUL check is a second pass over the command and is all this guard costs: the length check reuses the
        // byte count the write needs anyway. One IndexOfAny('\r', '\n', '\0') pass instead was measured no cheaper on
        // a 1 KiB command and slower on an 8 KiB one, so the CR/LF and NUL searches stay separate.
        if (command.AsSpan().ContainsAny('\r', '\n'))
            ThrowLineBreakInCommand(nameof(command));
        if (command.AsSpan().Contains('\0'))
            ThrowNulInCommand(nameof(command));
    }

    /// <summary>The bytes of <paramref name="command"/>'s line in UTF-8, its line feed included; throws when Asterisk would not read them as one command.</summary>
    private static int LineBytes(string command)
    {
        var bytes = Encoding.UTF8.GetByteCount(command) + 1; // +1 for \n
        if (bytes > MaxLineBytes)
            ThrowCommandTooLong(nameof(command), bytes);
        return bytes;
    }

    /// <summary>Flushes the lines <see cref="BufferCommand"/> handed over.</summary>
    internal async ValueTask FlushAsync(CancellationToken ct) =>
        await _writer.FlushAsync(ct).ConfigureAwait(false);

    [DoesNotReturn]
    private static void ThrowLineBreakInCommand(string paramName) =>
        throw new ArgumentException(
            "The AGI command contains a line break (CR or LF), which would split one command into several on the wire. The command text is not shown.",
            paramName);

    [DoesNotReturn]
    private static void ThrowNulInCommand(string paramName) =>
        throw new ArgumentException(
            "The AGI command contains a NUL character, at which Asterisk stops reading the command and splices the next one into it. The command text is not shown.",
            paramName);

    [DoesNotReturn]
    private static void ThrowCommandTooLong(string paramName, int bytes) =>
        throw new ArgumentException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"The AGI command line is {bytes} bytes in UTF-8 with its line feed; Asterisk reads at most {MaxLineBytes} bytes as one command and runs the rest as another. Nothing was sent, and the command text is not shown."),
            paramName);
}
