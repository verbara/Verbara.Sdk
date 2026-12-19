using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;

namespace Verbara.Sdk.Tests.Shared.Agi;

/// <summary>
/// Replays one AGI session Asterisk sent (Recordings/agi-exec-reply/README.md) through the SDK's own reader and
/// <see cref="AgiChannel"/>: the request header is read first, so the channel reads the replies that follow it.
/// </summary>
internal static class AgiExecCapture
{
    public static readonly string[] Versions = ["22.12.0", "23.6.0", "24.0.0"];

    /// <summary>The three ways a channel was hung up inside the application; each replied <c>200 result=-1</c>, then <c>HANGUP</c>.</summary>
    public static readonly string[] HangupKinds = ["app-hangs-up", "bye-inside-app", "ami-hangup-inside-app"];

    /// <summary>
    /// Two of those hangups, with the commands the server sent after the <c>HANGUP</c> notice and Asterisk's answers:
    /// <c>GET VARIABLE</c>, <c>CHANNEL STATUS</c>, <c>STREAM FILE</c> and <c>EXEC Playback</c>, in that order.
    /// </summary>
    public static readonly string[] CommandsAfterHangupKinds = ["app-hangs-up-then-commands", "bye-inside-app-then-commands"];

    /// <summary>
    /// The sessions whose server sent its first command as soon as the reply to <c>EXEC</c> arrived, each with the order
    /// its lines reached the server in, relative to the commands the server sent: <c>X</c> the <c>EXEC</c>, <c>R</c> its
    /// reply, <c>Ck</c> the k-th command after it, <c>Ak</c> that command's reply and <c>H</c> the <c>HANGUP</c> notice.
    /// <see cref="OpenInOrderAsync"/> delivers each line only once the commands before it have been sent.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ReceivedOrders = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["dial-caller-hangs-up"] = "X R C1 H A1 C2 A2 C3 A3",
        ["queue-caller-hangs-up"] = "X R C1 H A1 C2 A2 C3 A3",
        ["dial-caller-hangs-up-read-later"] = "X R H C1 A1 C2 A2 C3 A3",
        ["dial-called-party-hangs-up-read-at-once"] = "X R C1 A1 C2 A2 C3 A3",
        ["queue-member-hangs-up-read-at-once"] = "X R C1 A1 C2 A2 C3 A3",
    };

    public static string PathOf(string kind, string version) =>
        Path.Join(AppContext.BaseDirectory, "Recordings", "agi-exec-reply", $"exec-{kind}-asterisk-{version}.raw");

    /// <summary>
    /// The <c>GET VARIABLE</c> replies of a capture run that read one variable or function per command, each saved as
    /// the session's request header and that one reply: a variable never set (<c>200 result=0</c>), set to <c>0</c>,
    /// set to nothing, set to <c>a)b</c> and to <c>(x)</c>, and four function reads.
    /// </summary>
    public static readonly string[] GetVariableKinds =
    [
        "unset", "zero", "empty", "closing-parenthesis", "parenthesised", "function-channel-state",
        "function-shared-without-store", "function-db-missing-key", "function-unknown",
    ];

    public static string GetVariablePathOf(string kind, string version) =>
        Path.Join(AppContext.BaseDirectory, "Recordings", "agi-exec-reply", $"getvar-{kind}-asterisk-{version}.raw");

    /// <summary>
    /// The <c>GET FULL VARIABLE</c> replies, each saved as the session's request header and that one reply: an
    /// expression whose variable was never set, set to nothing, to <c>0</c> and to <c>a)b</c>; a function; a name sent
    /// without <c>${}</c>; two variables joined by a space; a function result holding a comma; values of 16384 and 65536
    /// bytes; and a variable read on another channel, by its name and by its uniqueid, and on a channel that does not exist.
    /// </summary>
    public static string FullVariablePathOf(string kind, string version) =>
        Path.Join(AppContext.BaseDirectory, "Recordings", "agi-exec-reply", $"fullvar-{kind}-asterisk-{version}.raw");

    /// <summary>Replays the request header and the one <c>GET FULL VARIABLE</c> reply of a <see cref="FullVariablePathOf"/> capture.</summary>
    public static Task<Replay> OpenFullVariableAsync(string kind, string version, CancellationToken cancellationToken) =>
        OpenPathAsync(FullVariablePathOf(kind, version), cancellationToken);

    /// <summary>
    /// The commands Asterisk rejected with a usage-error block (<c>520-</c> lines up to <c>520 End of proper usage.</c>),
    /// each saved as the session's request header, the block, and the reply to the command the server sent next:
    /// <c>EXEC</c> with no application, <c>SET VARIABLE</c> of an unquoted value holding a space (both followed by
    /// <c>GET VARIABLE MARK</c>), and <c>GET VARIABLE</c> of an unquoted name holding a space, whose block carries an
    /// example success reply (followed by <c>GET VARIABLE V_SP</c>).
    /// </summary>
    public static readonly string[] UsageErrorKinds = ["exec-without-application", "set-variable-unquoted-space", "get-variable-name-with-space"];

    public static string UsageErrorPathOf(string kind, string version) =>
        Path.Join(AppContext.BaseDirectory, "Recordings", "agi-exec-reply", $"usage-{kind}-asterisk-{version}.raw");

    /// <summary>Replays the request header, the usage-error block and the next reply of a <see cref="UsageErrorKinds"/> capture.</summary>
    public static Task<Replay> OpenUsageErrorAsync(string kind, string version, CancellationToken cancellationToken) =>
        OpenPathAsync(UsageErrorPathOf(kind, version), cancellationToken);

    /// <summary>
    /// The lines Asterisk sent after the request header of a <see cref="UsageErrorKinds"/> capture, each without its
    /// line feed: the usage-error block, then the next command's reply.
    /// </summary>
    public static async Task<string[]> UsageErrorLinesAsync(string kind, string version, CancellationToken cancellationToken)
    {
        var text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(UsageErrorPathOf(kind, version), cancellationToken));
        var headerEnd = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (headerEnd < 0)
            throw new InvalidOperationException($"The capture {UsageErrorPathOf(kind, version)} carries no AGI request header.");

        return text[(headerEnd + 2)..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// The <c>GOSUB</c> captures: a subroutine that returns (<c>100 result=0 Trying...</c>, then
    /// <c>200 result=0 Gosub complete</c>), one that hangs the channel up (<c>100 result=0 Trying...</c>,
    /// <c>200 result=0 Gosub complete (abnormal exit)</c>, then <c>HANGUP</c>), and a label that does not exist
    /// (<c>200 result=-1 Gosub label not found</c> alone). Each is followed by the reply to the
    /// <c>GET VARIABLE MARK</c> the server sent next.
    /// </summary>
    public const string GosubReturns = "subroutine-returns";

    /// <inheritdoc cref="GosubReturns"/>
    public const string GosubHangsUp = "subroutine-hangs-up";

    /// <inheritdoc cref="GosubReturns"/>
    public const string GosubLabelNotFound = "label-not-found";

    public static string GosubPathOf(string kind, string version) =>
        Path.Join(AppContext.BaseDirectory, "Recordings", "agi-exec-reply", $"gosub-{kind}-asterisk-{version}.raw");

    /// <summary>Replays the request header and every line Asterisk sent after a <c>GOSUB</c> capture, all at once.</summary>
    public static Task<Replay> OpenGosubAsync(string kind, string version, CancellationToken cancellationToken) =>
        OpenPathAsync(GosubPathOf(kind, version), cancellationToken);

    /// <summary>The lines Asterisk sent after the request header of a <c>GOSUB</c> capture, each without its line feed.</summary>
    public static async Task<string[]> GosubLinesAsync(string kind, string version, CancellationToken cancellationToken)
    {
        var text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(GosubPathOf(kind, version), cancellationToken));
        var headerEnd = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (headerEnd < 0)
            throw new InvalidOperationException($"The capture {GosubPathOf(kind, version)} carries no AGI request header.");

        return text[(headerEnd + 2)..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// A channel over the request header of a <c>GOSUB</c> capture whose replies the test delivers itself through
    /// <see cref="LiveReplay.DeliverAsync"/>, so it decides which lines share one read of the connection and which
    /// arrive only after the reader has returned a reply.
    /// </summary>
    public static async Task<LiveReplay> OpenGosubLiveAsync(string kind, string version, CancellationToken cancellationToken)
    {
        var file = GosubPathOf(kind, version);
        var text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file, cancellationToken));
        var headerEnd = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (headerEnd < 0)
            throw new InvalidOperationException($"The capture {file} carries no AGI request header.");

        var commands = new Pipe();
        var replies = new Pipe();
        await replies.Writer.WriteAsync(Encoding.UTF8.GetBytes(text[..(headerEnd + 2)]), cancellationToken);

        var reader = new FastAgiReader(replies.Reader);
        var request = await reader.ReadRequestAsync(cancellationToken);
        if (request.Script is null)
            throw new InvalidOperationException($"The capture {file} carries no AGI request header.");

        var replay = new Replay(new AgiChannel(new FastAgiWriter(commands.Writer), reader), reader, () => ReadSentAsync(commands));
        return new LiveReplay(replay, replies.Writer, text[(headerEnd + 2)..].Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// The replies of three playback commands to a file that played to its end with no key pressed, each saved as the
    /// session's request header and that one reply: <c>STREAM FILE</c> and <c>GET OPTION</c>
    /// (<c>200 result=0 endpos=800</c>) and <c>CONTROL STREAM FILE</c> (<c>200 result=0 endpos=-1</c>).
    /// Kinds: <c>stream-file-no-digit</c>, <c>get-option-no-digit</c> and <c>control-stream-file-no-digit</c>.
    /// </summary>
    public static string NoDigitPathOf(string kind, string version) =>
        Path.Join(AppContext.BaseDirectory, "Recordings", "agi-exec-reply", $"{kind}-asterisk-{version}.raw");

    /// <summary>Replays the request header and the one reply of a no-key capture.</summary>
    public static Task<Replay> OpenNoDigitAsync(string kind, string version, CancellationToken cancellationToken) =>
        OpenPathAsync(NoDigitPathOf(kind, version), cancellationToken);

    /// <summary>
    /// The replies to <c>GET DATA</c>, <c>RECORD FILE</c>, <c>DATABASE GET</c> and <c>RECEIVE TEXT</c>, each saved as the
    /// session's request header and the reply to that one command (for a hang-up, the reply, Asterisk's <c>HANGUP</c>
    /// notice and the reply to the <c>GET VARIABLE CELLMARK</c> sent next). <paramref name="kind"/> carries the
    /// command's prefix, for example <c>getdata-hash-alone</c>.
    /// </summary>
    public static string ReplyPathOf(string kind, string version) =>
        Path.Join(AppContext.BaseDirectory, "Recordings", "agi-exec-reply", $"{kind}-asterisk-{version}.raw");

    /// <summary>Replays a <see cref="ReplyPathOf"/> capture.</summary>
    public static Task<Replay> OpenReplyAsync(string kind, string version, CancellationToken cancellationToken) =>
        OpenPathAsync(ReplyPathOf(kind, version), cancellationToken);

    public static Task<Replay> OpenAsync(string kind, string version, CancellationToken cancellationToken) =>
        OpenPathAsync(PathOf(kind, version), cancellationToken);

    /// <summary>Replays the request header and the one <c>GET VARIABLE</c> reply of a <see cref="GetVariableKinds"/> capture.</summary>
    public static Task<Replay> OpenGetVariableAsync(string kind, string version, CancellationToken cancellationToken) =>
        OpenPathAsync(GetVariablePathOf(kind, version), cancellationToken);

    /// <summary>
    /// Replays an <c>EXEC</c> capture followed by the <c>GET VARIABLE</c> reply of a <see cref="GetVariableKinds"/> capture
    /// of the same version, for a status read whose answer was captured in another session: every line is one Asterisk
    /// sent, joined here in the order a script would meet them.
    /// </summary>
    public static async Task<Replay> OpenWithGetVariableReplyAsync(
        string execKind, string getVariableKind, string version, CancellationToken cancellationToken)
    {
        var exec = await File.ReadAllBytesAsync(PathOf(execKind, version), cancellationToken);
        var read = await File.ReadAllBytesAsync(GetVariablePathOf(getVariableKind, version), cancellationToken);
        var headerEnd = Encoding.UTF8.GetString(read).IndexOf("\n\n", StringComparison.Ordinal);
        if (headerEnd < 0)
            throw new InvalidOperationException($"The capture {GetVariablePathOf(getVariableKind, version)} carries no AGI request header.");

        return await OpenBytesAsync([.. exec, .. read.AsSpan(headerEnd + 2)], PathOf(execKind, version), cancellationToken);
    }

    /// <summary>
    /// Replays a <see cref="GetVariablePathOf"/> capture with one line written for the test, not captured, after its
    /// first reply: the reply to a second command the capture holds none for. Every other line is Asterisk's, in its
    /// order.
    /// </summary>
    public static async Task<Replay> OpenGetVariableWithWrittenReplyAsync(
        string kind, string version, string writtenReply, CancellationToken cancellationToken)
    {
        var file = GetVariablePathOf(kind, version);
        var bytes = await File.ReadAllBytesAsync(file, cancellationToken);
        var headerEnd = bytes.AsSpan().IndexOf("\n\n"u8);
        if (headerEnd < 0)
            throw new InvalidOperationException($"The capture {file} carries no AGI request header.");

        var firstReplyEnd = bytes.AsSpan(headerEnd + 2).IndexOf((byte)'\n');
        if (firstReplyEnd < 0)
            throw new InvalidOperationException($"The capture {file} carries no reply after its header.");

        var split = headerEnd + 2 + firstReplyEnd + 1;
        return await OpenBytesAsync(
            [.. bytes.AsSpan(0, split), .. Encoding.UTF8.GetBytes(writtenReply + "\n"), .. bytes.AsSpan(split)], file, cancellationToken);
    }

    /// <summary>
    /// Replays a <see cref="GetVariablePathOf"/> capture with, after its first reply, the reply lines of a
    /// <c>getvar-probe-*</c> capture of the same version (the answer to the marked line-feed field count
    /// <c>GET FULL VARIABLE "${URIDECODE(%3D)}${FIELDQTY(name,${URIDECODE(%0A)})}"</c>, captured in another session):
    /// every line is one Asterisk sent, joined here in the order the channel meets them.
    /// </summary>
    public static async Task<Replay> OpenGetVariableWithProbeReplyAsync(
        string kind, string probeKind, string version, CancellationToken cancellationToken)
    {
        var file = GetVariablePathOf(kind, version);
        var bytes = await File.ReadAllBytesAsync(file, cancellationToken);
        var probeFile = GetVariablePathOf(probeKind, version);
        var probe = await File.ReadAllBytesAsync(probeFile, cancellationToken);
        var headerEnd = bytes.AsSpan().IndexOf("\n\n"u8);
        var probeHeaderEnd = probe.AsSpan().IndexOf("\n\n"u8);
        if (headerEnd < 0 || probeHeaderEnd < 0)
            throw new InvalidOperationException($"The capture {(headerEnd < 0 ? file : probeFile)} carries no AGI request header.");

        var firstReplyEnd = bytes.AsSpan(headerEnd + 2).IndexOf((byte)'\n');
        if (firstReplyEnd < 0)
            throw new InvalidOperationException($"The capture {file} carries no reply after its header.");

        var split = headerEnd + 2 + firstReplyEnd + 1;
        return await OpenBytesAsync(
            [.. bytes.AsSpan(0, split), .. probe.AsSpan(probeHeaderEnd + 2), .. bytes.AsSpan(split)], file, cancellationToken);
    }

    /// <summary>
    /// The request header and first reply of a <see cref="GetVariablePathOf"/> capture, followed by every reply line of
    /// another capture of the same version (a count and the reply to the command sent after it, captured in a later
    /// session), and nothing else of the first capture: every line is one Asterisk sent, joined here in the order the
    /// channel meets them.
    /// </summary>
    public static async Task<byte[]> GetVariableFirstReplyWithCountBytesAsync(
        string kind, string countKind, string version, CancellationToken cancellationToken)
    {
        var file = GetVariablePathOf(kind, version);
        var bytes = await File.ReadAllBytesAsync(file, cancellationToken);
        var countFile = GetVariablePathOf(countKind, version);
        var count = await File.ReadAllBytesAsync(countFile, cancellationToken);
        var headerEnd = bytes.AsSpan().IndexOf("\n\n"u8);
        var countHeaderEnd = count.AsSpan().IndexOf("\n\n"u8);
        if (headerEnd < 0 || countHeaderEnd < 0)
            throw new InvalidOperationException($"The capture {(headerEnd < 0 ? file : countFile)} carries no AGI request header.");

        var firstReplyEnd = bytes.AsSpan(headerEnd + 2).IndexOf((byte)'\n');
        if (firstReplyEnd < 0)
            throw new InvalidOperationException($"The capture {file} carries no reply after its header.");

        return [.. bytes.AsSpan(0, headerEnd + 2 + firstReplyEnd + 1), .. count.AsSpan(countHeaderEnd + 2)];
    }

    /// <summary>Replays <see cref="GetVariableFirstReplyWithCountBytesAsync"/>.</summary>
    public static async Task<Replay> OpenGetVariableFirstReplyWithCountAsync(
        string kind, string countKind, string version, CancellationToken cancellationToken) =>
        await OpenBytesAsync(
            await GetVariableFirstReplyWithCountBytesAsync(kind, countKind, version, cancellationToken),
            GetVariablePathOf(kind, version), cancellationToken);

    private static async Task<Replay> OpenPathAsync(string file, CancellationToken cancellationToken) =>
        await OpenBytesAsync(await File.ReadAllBytesAsync(file, cancellationToken), file, cancellationToken);

    private static async Task<Replay> OpenBytesAsync(byte[] bytes, string file, CancellationToken cancellationToken)
    {
        var commands = new Pipe();
        // The whole capture is written before anything reads it, and the longest is past the pipe's default 64 KiB pause
        // threshold, at which the write would wait for a reader that has not started.
        var replies = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await replies.Writer.WriteAsync(bytes, cancellationToken);
        await replies.Writer.CompleteAsync();

        var reader = new FastAgiReader(replies.Reader);
        var request = await reader.ReadRequestAsync(cancellationToken);
        if (request.Script is null)
            throw new InvalidOperationException($"The capture {file} carries no AGI request header.");

        return new Replay(new AgiChannel(new FastAgiWriter(commands.Writer), reader), reader, () => ReadSentAsync(commands));
    }

    /// <summary>
    /// Replays one of the <see cref="ReceivedOrders"/> sessions in the order its lines reached the server: the request
    /// header at once, and every later line only after the commands that preceded it in the capture have been sent, so a
    /// command sent at once after a reply meets the line Asterisk sent next, not a line that arrived after a later
    /// command. A command the capture holds no reply for finds the connection closed.
    /// </summary>
    public static async Task<Replay> OpenInOrderAsync(string kind, string version, CancellationToken cancellationToken)
    {
        var text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(PathOf(kind, version), cancellationToken));
        var headerEnd = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (headerEnd < 0)
            throw new InvalidOperationException($"The capture {PathOf(kind, version)} carries no AGI request header.");

        var lines = text[(headerEnd + 2)..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var gates = CommandsSentBefore(ReceivedOrders[kind]);
        if (gates.Length != lines.Length)
            throw new InvalidOperationException(
                $"The capture {PathOf(kind, version)} holds {lines.Length} lines after its header; its order names {gates.Length}.");

        var commands = new Pipe();
        var replies = new Pipe();
        await replies.Writer.WriteAsync(Encoding.UTF8.GetBytes(text[..(headerEnd + 2)]), cancellationToken);

        var reader = new FastAgiReader(replies.Reader);
        await reader.ReadRequestAsync(cancellationToken);

        var sent = new List<string>();
        var pump = PumpInOrderAsync(commands.Reader, replies.Writer, lines, gates, sent);
        return new Replay(new AgiChannel(new FastAgiWriter(commands.Writer), reader), reader, async () =>
        {
            await commands.Writer.CompleteAsync();
            await pump;
            return [.. sent];
        });
    }

    /// <summary>For each line after the request header, how many commands the server had sent when it arrived.</summary>
    private static int[] CommandsSentBefore(string order)
    {
        var gates = new List<int>();
        var sent = 0;
        foreach (var token in order.Split(' '))
        {
            if (token == "X" || token.StartsWith('C'))
                sent++;
            else
                gates.Add(sent);
        }

        return [.. gates];
    }

    private static async Task PumpInOrderAsync(PipeReader commands, PipeWriter replies, string[] lines, int[] gates, List<string> sent)
    {
        var next = 0;
        var closed = false;
        Exception? failure = null;
        try
        {
            while (true)
            {
                var read = await commands.ReadAsync();
                var buffer = read.Buffer;
                while (buffer.PositionOf((byte)'\n') is { } eol)
                {
                    sent.Add(Encoding.UTF8.GetString(buffer.Slice(0, eol)));
                    buffer = buffer.Slice(buffer.GetPosition(1, eol));

                    while (next < lines.Length && gates[next] <= sent.Count)
                        await replies.WriteAsync(Encoding.UTF8.GetBytes(lines[next++] + "\n"));

                    // The capture holds nothing more for this command: close, as a peer with nothing to say would.
                    if (!closed && next == lines.Length && gates[^1] < sent.Count)
                    {
                        closed = true;
                        await replies.CompleteAsync();
                    }
                }

                commands.AdvanceTo(buffer.Start, read.Buffer.End);
                if (read.IsCompleted)
                    break;
            }
        }
        catch (Exception ex) when (Remember(ex, out failure))
        {
            // Never entered: the filter only keeps the failure, which the finally hands to both pipes, so a reply the
            // reader awaits fails with it instead of reading as a peer that closed; SentCommandsAsync rethrows it.
            throw;
        }
        finally
        {
            if (!closed)
                await replies.CompleteAsync(failure);
            await commands.CompleteAsync(failure);
        }
    }

    private static bool Remember(Exception ex, out Exception? failure)
    {
        failure = ex;
        return false;
    }

    private static async Task<string[]> ReadSentAsync(Pipe commands)
    {
        await commands.Writer.CompleteAsync();
        var read = await commands.Reader.ReadAsync();
        var text = Encoding.UTF8.GetString(read.Buffer);
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// A channel over reply lines written for the test, not captured, for an order Asterisk was not measured sending
    /// (for example its <c>HANGUP</c> notice before a reply).
    /// </summary>
    public static async Task<Replay> OverRepliesAsync(string replies, CancellationToken cancellationToken)
    {
        var commands = new Pipe();
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(replies), cancellationToken);
        await pipe.Writer.CompleteAsync();

        var reader = new FastAgiReader(pipe.Reader);
        return new Replay(new AgiChannel(new FastAgiWriter(commands.Writer), reader), reader, () => ReadSentAsync(commands));
    }

    internal sealed class LiveReplay(Replay replay, PipeWriter replies, string[] lines)
    {
        public Replay Replay { get; } = replay;

        /// <summary>The lines the capture holds after its request header, each without its line feed.</summary>
        public IReadOnlyList<string> Lines { get; } = lines;

        /// <summary>
        /// Writes the capture lines in <paramref name="lineRange"/>, each with its line feed, in one write and flushes them: the reader finds them
        /// together, as lines Asterisk sent in one read of the connection.
        /// </summary>
        public async Task DeliverAsync(Range lineRange, CancellationToken cancellationToken)
        {
            var chunk = new StringBuilder();
            foreach (var line in lines[lineRange])
                chunk.Append(line).Append('\n');
            await replies.WriteAsync(Encoding.UTF8.GetBytes(chunk.ToString()), cancellationToken);
        }

        /// <summary>Ends the connection, as Asterisk closing it.</summary>
        public ValueTask CloseAsync() => replies.CompleteAsync();
    }

    internal sealed class Replay(AgiChannel channel, FastAgiReader reader, Func<Task<string[]>> sentCommands)
    {
        public AgiChannel Channel { get; } = channel;

        /// <summary>The reader the channel reads from, to read the lines the capture holds after a reply.</summary>
        public FastAgiReader Reader { get; } = reader;

        /// <summary>The command lines the channel sent, in order.</summary>
        public Task<string[]> SentCommandsAsync() => sentCommands();
    }
}
