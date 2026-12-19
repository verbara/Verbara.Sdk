using System.Globalization;
using Verbara.Sdk;
using Verbara.Sdk.Agi.Commands;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.Agi.Server;

internal static partial class AgiChannelLog
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "[AGI_CMD] Sending: command={Command}")]
    public static partial void CommandSending(ILogger logger, string command);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[AGI_CMD] Reply: command={Command} status_code={StatusCode} result={Result} raw={RawLine}")]
    public static partial void ReplyReceived(ILogger logger, string command, int statusCode, string result, string rawLine);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AGI_CMD] Failed: command={Command} status_code={StatusCode} raw={RawLine}")]
    public static partial void CommandFailed(ILogger logger, string command, int statusCode, string rawLine);

    // Carries the variable's name and the field count only: never any part of the value.
    [LoggerMessage(Level = LogLevel.Warning, Message = "[AGI_CMD] GET VARIABLE {Name} returned 1023 bytes, the most Asterisk sends back, and is not read again: line_feed_fields={Fields} (-1: no marked count); the value may be cut")]
    public static partial void LongValueReturnedCut(ILogger logger, string name, int fields);
}

/// <summary>
/// AGI channel implementation. Sends commands via writer and reads replies via reader.
/// </summary>
/// <remarks>
/// The channel runs one command at a time. A command is sent only once the reply to the command before it has been
/// read, whole, so callers that send at the same time wait their turn and each reads the reply to its own command.
/// Asterisk needs this: it reads the next command while one is still running, and a command that arrives while
/// <c>STREAM FILE</c> plays cuts the playback, which then sends no result line. Callers are not served in a guaranteed
/// order.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The turn's SemaphoreSlim never creates its wait handle (AvailableWaitHandle is not read), so it holds nothing to release; making the channel disposable would change its public API.")]
public sealed class AgiChannel : IAgiChannel
{
    private readonly FastAgiWriter _writer;
    private readonly FastAgiReader _reader;
    private readonly ILogger? _logger;

    // Held from the write of a command until its reply has been read, so one exchange is on the connection at a time.
    private readonly SemaphoreSlim _turn = new(1, 1);

    public AgiChannel(FastAgiWriter writer, FastAgiReader reader, ILogger? logger = null)
    {
        _writer = writer;
        _reader = reader;
        _logger = logger;
    }

    /// <summary>Send an AGI command and wait for the reply.</summary>
    /// <exception cref="System.ArgumentException">
    /// The command text built by <paramref name="command"/> contains a line break (CR or LF), for
    /// example from one of its property values, which would split one command into several on the
    /// wire. Nothing is sent, no reply is awaited, and the channel stays usable.
    /// Also thrown, with nothing sent and no reply awaited, when the command holds a NUL character or its line
    /// (UTF-8, with the line feed) is longer than 8191 bytes, the longest line Asterisk reads as one command.
    /// </exception>
    /// <inheritdoc cref="SendCommandAsync(string, CancellationToken)" path="/remarks"/>
    /// <exception cref="AgiException">
    /// The reply carries a value in parentheses that does not end on its line, or an earlier reply did, as for
    /// <see cref="SendCommandAsync(string, CancellationToken)"/>.
    /// </exception>
    public async ValueTask<AgiReply> SendCommandAsync(AgiCommandBase command, CancellationToken cancellationToken = default)
    {
        ThrowIfOutOfStep();
        var cmd = command.BuildCommand();

        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Checked again under the turn: the command this call waited behind may have left the channel out of step.
            ThrowIfOutOfStep();
            if (_logger is not null) AgiChannelLog.CommandSending(_logger, cmd);

            await _writer.SendCommandAsync(cmd, cancellationToken).ConfigureAwait(false);
            var reply = await _reader.ReadReplyAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new AgiException("Connection closed while waiting for reply");

            LogReply(cmd, reply);
            ThrowIfValueDoesNotEnd(cmd, reply);
            ThrowIfHangup(reply);
            return reply;
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Send a raw command string and wait for the reply.</summary>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="command"/> contains a line break (CR or LF), which would split one command into
    /// several on the wire. Nothing is sent, no reply is awaited, and the channel stays usable.
    /// Also thrown, with nothing sent and no reply awaited, when the command holds a NUL character or its line
    /// (UTF-8, with the line feed) is longer than 8191 bytes, the longest line Asterisk reads as one command.
    /// </exception>
    /// <remarks>
    /// <para>
    /// One command runs at a time: while another caller's command is still waiting for its reply, this call waits its
    /// turn and sends nothing. A call whose <paramref name="cancellationToken"/> is cancelled before its turn comes, or
    /// by the time it comes, throws <see cref="OperationCanceledException"/> and sends nothing: the token is checked
    /// once more right before the command is written, and the turn passes on without a write. The channel stays in
    /// step.
    /// </para>
    /// <para>
    /// Cancelling once the command is being written stops the wait, not the command: the command still goes out (at
    /// the latest with the next command) and runs, and Asterisk still sends its reply, which the next command reads as
    /// its own. After such a call the channel
    /// is out of step; close the connection rather than send another command.
    /// </para>
    /// </remarks>
    /// <exception cref="AgiException">
    /// <para>
    /// The reply is a <c>200</c> whose value in parentheses does not end on its line, for example
    /// <c>200 result=1 (a</c>: Asterisk does not escape a line feed in a value, so the value went on over the next line,
    /// which is still on the connection ahead of every later reply. The cut value is not returned. From then on the
    /// channel is out of step: every later call throws this exception with nothing sent. End the script so the server
    /// closes the connection.
    /// </para>
    /// <para>
    /// Also thrown, with nothing sent, by every call after a reply left the channel out of step that way.
    /// </para>
    /// </exception>
    public async ValueTask<AgiReply> SendCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Checked under the turn: the command this call waited behind may have left the channel out of step.
            ThrowIfOutOfStep();
            if (_logger is not null) AgiChannelLog.CommandSending(_logger, command);

            await _writer.SendCommandAsync(command, cancellationToken).ConfigureAwait(false);
            var reply = await _reader.ReadReplyAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new AgiException("Connection closed while waiting for reply");

            LogReply(command, reply);
            ThrowIfValueDoesNotEnd(command, reply);
            ThrowIfHangup(reply);
            return reply;
        }
        finally
        {
            _turn.Release();
        }
    }

    // The reply line whose value did not end on it, once one has been read: the rest of that value is still on the
    // connection, ahead of every later reply, so no later command could be matched with its own reply.
    private volatile string? _outOfStepReply;

    private void ThrowIfOutOfStep()
    {
        if (_outOfStepReply is { } reply)
            throw new AgiException(
                $"The AGI channel is out of step with Asterisk and sends no more commands: an earlier reply's value did not end on its line ({reply}), so the rest of that value is still on the connection and would be read as the next reply. End the script so the connection closes.");
    }

    private void ThrowIfValueDoesNotEnd(string command, AgiReply reply)
    {
        if (!HasValueThatDoesNotEnd(reply))
            return;

        _outOfStepReply = reply.RawLine;
        throw new AgiException(
            $"{command}: the reply's value does not end on its line ({reply.RawLine}): it holds a line feed, and the rest of it is still on the connection. The channel is out of step and refuses every later command; end the script so the connection closes.");
    }

    /// <summary>
    /// Whether <paramref name="reply"/> is a <c>200</c> whose value form, the <c>(</c> right after the
    /// <c>result=</c> field, has no <c>)</c> after it on the line.
    /// </summary>
    private static bool HasValueThatDoesNotEnd(AgiReply reply)
    {
        if (!reply.IsSuccess)
            return false;

        var line = reply.RawLine.AsSpan();
        var result = line.IndexOf(ResultField, StringComparison.Ordinal);
        if (result < 0)
            return false;

        var fieldEnd = line[result..].IndexOf(' ');
        if (fieldEnd < 0)
            return false;

        var form = line[(result + fieldEnd + 1)..];
        return form.Length > 0 && form[0] == '(' && form.IndexOf(')') < 0;
    }

    private const string ResultField = "result=";

    private static void ThrowIfHangup(AgiReply reply)
    {
        if (reply.StatusCode == 511)
            throw new AgiHangupException("Channel hung up (AGI status 511)");
    }

    private void LogReply(string command, AgiReply reply)
    {
        if (_logger is null) return;

        if (reply.IsSuccess)
            AgiChannelLog.ReplyReceived(_logger, command, reply.StatusCode, reply.Result, reply.RawLine);
        else
            AgiChannelLog.CommandFailed(_logger, command, reply.StatusCode, reply.RawLine);
    }

    /// <inheritdoc />
    public bool HangupNoticeReceived => _reader.HangupNoticeReceived;

    /// <inheritdoc />
    public async ValueTask AnswerAsync(CancellationToken cancellationToken = default)
    {
        var reply = await SendCommandAsync("ANSWER", cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccess) throw new AgiException($"ANSWER failed: {reply.RawLine}");
    }

    /// <inheritdoc />
    public async ValueTask HangupAsync(CancellationToken cancellationToken = default)
    {
        await SendCommandAsync("HANGUP", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// The value is read from the reply line itself, up to its last closing parenthesis, because Asterisk sends it
    /// unescaped: <c>a)b</c> arrives as <c>200 result=1 (a)b)</c>. <see cref="AgiReply.Extra"/> keeps its cut at the
    /// first closing parenthesis for every command, so a <c>GET VARIABLE</c> sent through <see cref="SendCommandAsync(string, CancellationToken)"/>
    /// reads <c>a</c> there.
    /// </para>
    /// <para>
    /// A value of exactly 1023 bytes, the most <c>GET VARIABLE</c> sends back, may be a longer one cut. When
    /// <paramref name="name"/> is a plain variable name, this method first asks how many line-feed-separated fields the
    /// whole value has, marked with a leading <c>=</c>, with
    /// <c>GET FULL VARIABLE "${URIDECODE(%3D)}${FIELDQTY(name,${URIDECODE(%0A)})}"</c>. Only on the exact reply
    /// <c>200 result=1 (=1)</c>, a value with no line feed, does it read the value again with
    /// <c>GET FULL VARIABLE "${name}"</c> and return that reply, whole. On any other reply (two or more fields, a count
    /// with no <c>=</c>, a reply with no count, <c>result=0</c>, a failure status) it returns the 1023 bytes, as releases
    /// up to 2.11.x did, and logs one warning that names the variable and carries no part of its value: a second read of
    /// a value holding a line feed would split across reply lines. A long read so costs two more commands than a short
    /// one.
    /// </para>
    /// <para>
    /// A name is plain when it is not empty, holds none of <c>$</c>, <c>{</c>, <c>}</c>, <c>(</c>, <c>)</c>, <c>:</c>,
    /// <c>,</c>, <c>\</c>, <c>"</c>, <c>[</c>, <c>]</c>, a space and a tab, and is at most 8122 bytes in UTF-8, so the
    /// count's command line fits in the 8191 bytes Asterisk reads as one command: a function (a name ending in <c>)</c>)
    /// is never run twice, and the other characters would read as syntax inside <c>${…}</c>, or would split, escape or
    /// nest <c>FIELDQTY</c>'s arguments (Asterisk does not split arguments at a comma that follows an unmatched <c>[</c>,
    /// so the count would read one field whatever the value holds). Those values are returned as <c>GET VARIABLE</c> sent
    /// them, with no further command.
    /// </para>
    /// <para>
    /// The three commands are not atomic: another caller's command, or the dialplan, can change the variable between
    /// them. A line feed written into the value after the count was read reaches the second read, which then follows the
    /// line-feed rule of <see cref="GetFullVariableAsync"/>. The count relies on Asterisk's <c>func_strings</c> and
    /// <c>func_uri</c> modules, and the <c>=</c> comes from <c>func_uri</c> like the line feed, so a count that reads
    /// <c>=1</c> was taken with the line feed as its delimiter. Measured on Asterisk 22, 23 and 24: with
    /// <c>func_strings</c> unloaded the count reads <c>200 result=1 (=)</c>, and with <c>func_uri</c> not loaded it reads
    /// <c>200 result=1 (1)</c> for a value that is not empty, a line feed in it or not, and <c>200 result=1 (0)</c> for an
    /// empty one. Neither is the marked one field, so the 1023 bytes are returned, in step, as 2.11.x returned them.
    /// </para>
    /// <para>
    /// A value shorter than 1023 bytes that contains a line feed is not reassembled: when the reply line holds no
    /// <c>)</c> after the opening one, this method throws and the channel refuses every later command; when it holds
    /// one (the text before the line feed contains a <c>)</c>), the text up to the line's last <c>)</c> is returned
    /// with no exception, the rest of that line is dropped, and the text after the line feed is read as the next
    /// command's reply.
    /// </para>
    /// </remarks>
    /// <exception cref="AgiHangupException">
    /// Asterisk replied with status <c>511</c>, to the first read, the count or the second read, as for every command.
    /// </exception>
    /// <exception cref="AgiException">
    /// The reply is not a <c>200</c> success, is a <c>200</c> that is neither <c>result=0</c> nor <c>result=1 (…)</c>, or
    /// the connection closed before it arrived; or the value does not end on the reply line (it holds a line feed), which
    /// leaves the channel out of step, as for <see cref="SendCommandAsync(string, CancellationToken)"/>. The reply to the
    /// second read of a 1023-byte value is held to the rule of <see cref="GetFullVariableAsync"/>.
    /// </exception>
    public async ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default)
    {
        var reply = await SendCommandAsync($"GET VARIABLE {AgiArgument.Quote(name)}", cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccess)
            throw new AgiException($"GET VARIABLE {name} failed: {reply.RawLine}");

        var line = reply.RawLine.AsSpan().TrimEnd();
        if (line.SequenceEqual(NoValueReply))
            return null;

        if (!TryReadValue(reply, out var value, out var valueBytes))
            throw new AgiException($"GET VARIABLE {name}: the reply carries no value form: {reply.RawLine}");

        if (valueBytes != GetVariableMaxValueBytes || !IsPlainVariableName(name))
            return value;

        var fields = await CountLineFeedFieldsAsync(name, cancellationToken).ConfigureAwait(false);
        if (fields == 1)
            return await GetFullVariableAsync(string.Concat("${", name, "}"), channel: null, cancellationToken).ConfigureAwait(false);

        if (_logger is not null) AgiChannelLog.LongValueReturnedCut(_logger, name, fields);
        return value;
    }

    /// <summary>
    /// Asks Asterisk how many line-feed-separated fields the whole value of the plain variable <paramref name="name"/>
    /// has, marked with a leading <c>=</c>: the count, <c>1</c> only for the exact reply <c>200 result=1 (=1)</c>, or
    /// <c>-1</c> when the reply carries no marked count (a failure status, <c>result=0</c>, a value with no leading
    /// <c>=</c> or no digits after it). <c>${URIDECODE(%0A)}</c> spells the line feed with no backslash, which AGI's
    /// argument parser would otherwise consume; <c>${URIDECODE(%3D)}</c>, the <c>=</c>, comes from the same module, so a
    /// server without <c>func_uri</c>, where the line feed expands to nothing and every non-empty value counts one field,
    /// replies with no <c>=</c>.
    /// </summary>
    private async ValueTask<int> CountLineFeedFieldsAsync(string name, CancellationToken cancellationToken)
    {
        var expression = string.Concat(CountPrefix, name, CountSuffix);
        var reply = await SendCommandAsync($"GET FULL VARIABLE {AgiArgument.Quote(expression)}", cancellationToken).ConfigureAwait(false);
        if (string.Equals(reply.RawLine, MarkedOneFieldReply, StringComparison.Ordinal))
            return 1;

        if (!reply.IsSuccess || !TryReadValue(reply, out var count, out _) || !count.StartsWith('='))
            return -1;

        // Any other count is only logged: a value with no line feed is read again on the exact reply alone.
        return int.TryParse(count.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var fields) && fields != 1 ? fields : -1;
    }

    /// <summary>The count's expression up to the variable name: the <c>=</c> marker, then <c>FIELDQTY(</c>.</summary>
    private const string CountPrefix = "${URIDECODE(%3D)}${FIELDQTY(";

    /// <summary>The count's expression after the variable name: the line feed as <c>FIELDQTY</c>'s delimiter.</summary>
    private const string CountSuffix = ",${URIDECODE(%0A)})}";

    /// <summary>Asterisk's reply to the count of a value with no line feed, on a server with <c>func_strings</c> and <c>func_uri</c>.</summary>
    private const string MarkedOneFieldReply = "200 result=1 (=1)";

    /// <summary>
    /// The longest plain name, in UTF-8 bytes, whose count command fits in one line Asterisk reads whole:
    /// <c>GET FULL VARIABLE "</c>, the expression, <c>"</c> and the line feed, at most 8191 bytes. A plain name holds no
    /// <c>\</c> or <c>"</c>, so quoting adds nothing to it.
    /// </summary>
    private static readonly int MaxCountedNameBytes =
        FastAgiWriter.MaxLineBytes - ("GET FULL VARIABLE \"\"\n".Length + CountPrefix.Length + CountSuffix.Length);

    /// <summary>The most bytes of a value Asterisk sends back to <c>GET VARIABLE</c>; a longer value arrives cut to them, unmarked.</summary>
    private const int GetVariableMaxValueBytes = 1023;

    /// <summary>
    /// Whether <paramref name="name"/> reads inside <c>${…}</c>, and as the first argument of <c>FIELDQTY</c>, as the same
    /// variable name: not a function (it would end in <c>)</c>) and holding no character that <c>${…}</c> reads as
    /// syntax or that splits, escapes or nests a function argument (<c>,</c>, <c>\</c>, <c>"</c>, <c>[</c>, <c>]</c>),
    /// and no space or tab; and short enough that the count's command line is not refused as longer than Asterisk reads.
    /// </summary>
    private static bool IsPlainVariableName(string name) =>
        name.Length > 0 && name.AsSpan().IndexOfAny(NotInPlainName) < 0
        && System.Text.Encoding.UTF8.GetByteCount(name) <= MaxCountedNameBytes;

    private static readonly System.Buffers.SearchValues<char> NotInPlainName = System.Buffers.SearchValues.Create("${}():,\\\"[] \t");

    /// <summary>
    /// Reads the value of a <c>200 result=1 (…)</c> reply, from the <c>(</c> after <c>result=1 </c> to the line's last
    /// <c>)</c>, and its length in bytes as received (<c>-1</c> when the reply does not carry it).
    /// </summary>
    private static bool TryReadValue(AgiReply reply, out string value, out int valueBytes)
    {
        var raw = reply.RawLine;
        var line = raw.AsSpan().TrimEnd();
        value = string.Empty;
        valueBytes = -1;
        if (!line.StartsWith(ValueReplyStart, StringComparison.Ordinal))
            return false;

        // Asterisk neither escapes nor balances the value's parentheses: the value ends at the line's last ')'.
        var end = line.LastIndexOf(')');
        if (end < ValueReplyStart.Length)
            return false;

        value = line[ValueReplyStart.Length..end].ToString();
        if (reply.RawLineByteCount >= 0)
            valueBytes = reply.RawLineByteCount - ValueReplyStart.Length - System.Text.Encoding.UTF8.GetByteCount(raw.AsSpan(end));
        return true;
    }

    /// <summary>Asterisk's reply to <c>GET VARIABLE</c> when the variable has no value, or the function does not exist or failed.</summary>
    private const string NoValueReply = "200 result=0";

    /// <summary>The start of Asterisk's reply to <c>GET VARIABLE</c> when it has a value, which follows in parentheses.</summary>
    private const string ValueReplyStart = "200 result=1 (";

    /// <inheritdoc />
    /// <remarks>
    /// Sends <c>GET FULL VARIABLE "expression"</c>, or <c>GET FULL VARIABLE "expression" "channel"</c>, each part in
    /// double quotes with every <c>\</c> written as <c>\\</c> and every <c>"</c> as <c>\"</c>, and reads the value
    /// from the reply line up to its last closing parenthesis, as <see cref="GetVariableAsync"/> does.
    /// </remarks>
    /// <exception cref="AgiChannelNotFoundException">
    /// <paramref name="channel"/> was given and Asterisk replied <c>200 result=0</c>: it has no channel by that name or
    /// uniqueid.
    /// </exception>
    /// <exception cref="AgiHangupException">Asterisk replied with status <c>511</c>, as for every command.</exception>
    /// <exception cref="AgiException">
    /// The reply is not a <c>200</c> success, is a <c>200</c> that is not <c>result=1 (…)</c> (other than the
    /// <c>result=0</c> above), or the connection closed before it arrived; or the value does not end on the reply line
    /// (it holds a line feed anywhere: nothing is cut), which leaves the channel out of step, as for
    /// <see cref="SendCommandAsync(string, CancellationToken)"/>. When the text before that line feed contains a
    /// <c>)</c>, nothing is thrown: the text up to the line's last <c>)</c> is returned, the rest of that line is
    /// dropped, and the text after the line feed is read as the next command's reply.
    /// </exception>
    public async ValueTask<string> GetFullVariableAsync(
        string expression, string? channel = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (channel is not null && string.IsNullOrWhiteSpace(channel))
            throw new ArgumentException(
                "The channel is empty or blank, which names no channel; pass null to read the script's own channel.", nameof(channel));

        var command = channel is null
            ? $"GET FULL VARIABLE {AgiArgument.Quote(expression)}"
            : $"GET FULL VARIABLE {AgiArgument.Quote(expression)} {AgiArgument.Quote(channel)}";
        var reply = await SendCommandAsync(command, cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccess)
            throw new AgiException($"GET FULL VARIABLE {expression} failed: {reply.RawLine}");

        if (TryReadValue(reply, out var value, out _))
            return value;

        // Asterisk sends result=0 to GET FULL VARIABLE only when the channel named does not exist (res_agi); the
        // script's own channel always does.
        if (channel is not null && reply.RawLine.AsSpan().TrimEnd().SequenceEqual(NoValueReply))
            throw new AgiChannelNotFoundException(channel);

        throw new AgiException($"GET FULL VARIABLE {expression}: the reply carries no value form: {reply.RawLine}");
    }

    /// <inheritdoc />
    /// <exception cref="AgiHangupException">Asterisk replied with status <c>511</c>, as for every command.</exception>
    /// <exception cref="AgiException">
    /// The reply is not exactly <c>200 result=1</c>, for example a <c>520</c> usage-error block, whose lines the message
    /// carries, or the connection closed before the reply arrived. Asterisk is not known to have accepted the write.
    /// </exception>
    public async ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default)
    {
        var reply = await SendCommandAsync(
            $"SET VARIABLE {AgiArgument.Quote(name)} {AgiArgument.Quote(value)}", cancellationToken).ConfigureAwait(false);

        if (!reply.RawLine.AsSpan().TrimEnd().SequenceEqual(AcceptedReply))
            throw new AgiException($"SET VARIABLE {name} failed: {reply.RawLine}");
    }

    /// <summary>
    /// Asterisk's reply to a <c>SET VARIABLE</c> it accepted. A write to a dialplan function (for example
    /// <c>CDR(x)</c> or <c>CHANNEL(...)</c>) can fail and still be answered this way.
    /// </summary>
    private const string AcceptedReply = "200 result=1";

    /// <inheritdoc />
    public async ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default)
    {
        var cmd = $"STREAM FILE {AgiArgument.Quote(file)} {AgiArgument.Quote(escapeDigits)}";
        var reply = await SendCommandAsync(cmd, cancellationToken).ConfigureAwait(false);
        return reply.ResultAsChar;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The reply is read from <see cref="AgiReply.RawLine"/>: <c>200 result=</c>, then the digits (<c>0</c>-<c>9</c>,
    /// <c>*</c>, <c>#</c>, <c>A</c>-<c>D</c>, possibly none), then nothing or <c> (timeout)</c>. Any other line is not
    /// guessed at and throws.
    /// </remarks>
    /// <exception cref="AgiHangupException">Asterisk replied with status <c>511</c>, as for every command.</exception>
    /// <exception cref="AgiException">
    /// Asterisk replied <c>200 result=-1</c>, which it sends when it cannot play <paramref name="file"/> and when the
    /// channel hangs up during the read; or the reply is not a <c>200</c> success, carries anything but digits and an
    /// optional <c>(timeout)</c>, or the connection closed before it arrived. The message carries the reply line.
    /// </exception>
    public async ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default)
    {
        var cmd = (timeout > 0, maxDigits > 0) switch
        {
            (true, true) => string.Create(CultureInfo.InvariantCulture, $"GET DATA {AgiArgument.Quote(file)} {timeout} {maxDigits}"),
            (true, false) => string.Create(CultureInfo.InvariantCulture, $"GET DATA {AgiArgument.Quote(file)} {timeout}"),
            // Asterisk honours the maximum with timeout 0, so the maximum is not dropped when no timeout is given.
            (false, true) => string.Create(CultureInfo.InvariantCulture, $"GET DATA {AgiArgument.Quote(file)} 0 {maxDigits}"),
            (false, false) => $"GET DATA {AgiArgument.Quote(file)}",
        };
        var reply = await SendCommandAsync(cmd, cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccess)
            throw new AgiException($"GET DATA {file} failed: {reply.RawLine}");

        var line = reply.RawLine.AsSpan().TrimEnd();
        if (!line.StartsWith(GetDataReplyStart, StringComparison.Ordinal))
            throw new AgiException($"GET DATA {file}: the reply carries no digits: {reply.RawLine}");

        var rest = line[GetDataReplyStart.Length..];
        var timedOut = rest.EndsWith(TimeoutSuffix, StringComparison.Ordinal);
        var digits = timedOut ? rest[..^TimeoutSuffix.Length] : rest;

        if (digits.SequenceEqual("-1"))
            throw new AgiException($"GET DATA {file} failed: Asterisk could not play the file, or the channel hung up: {reply.RawLine}");

        if (digits.ContainsAnyExcept(DigitKeys))
            throw new AgiException($"GET DATA {file}: the reply carries no digits: {reply.RawLine}");

        return new AgiDigitsResult(digits.ToString(), timedOut);
    }

    private const string GetDataReplyStart = "200 result=";

    /// <summary>What Asterisk sends after the digits when <c>GET DATA</c> ended on its timeout.</summary>
    private const string TimeoutSuffix = " (timeout)";

    /// <summary>The keys a <c>GET DATA</c> reply can carry as digits.</summary>
    private static readonly System.Buffers.SearchValues<char> DigitKeys = System.Buffers.SearchValues.Create("0123456789*#ABCD");

    /// <inheritdoc />
    /// <remarks>
    /// Sends <c>DATABASE GET "family" "key"</c>, each part in double quotes with every <c>\</c> written as <c>\\</c> and
    /// every <c>"</c> as <c>\"</c>, and reads the value from the reply line up to its last closing parenthesis, as
    /// <see cref="GetVariableAsync"/> does. <see cref="AgiReply.Extra"/> keeps its cut at the first closing parenthesis, so
    /// a <c>DATABASE GET</c> sent through <see cref="SendCommandAsync(string, CancellationToken)"/> reads <c>a</c> for
    /// <c>a)b</c> there.
    /// <para>
    /// A value that contains a line feed is not reassembled: when the reply line holds no <c>)</c> after the opening
    /// one, this method throws and the channel refuses every later command; when it holds one (the text before the line
    /// feed contains a <c>)</c>), the text up to the line's last <c>)</c> is returned with no exception, the rest of
    /// that line is dropped, and the text after the line feed is read as the next command's reply: <c>a)x</c> LF
    /// <c>b)</c> returns <c>a</c>, and <c>b)</c> is the next command's reply.
    /// </para>
    /// </remarks>
    /// <exception cref="AgiHangupException">Asterisk replied with status <c>511</c>, as for every command.</exception>
    /// <exception cref="AgiException">
    /// Asterisk replied <c>200 result=-1</c> (it could not allocate room for the value), or the reply is not a
    /// <c>200</c> success, is a <c>200</c> that is neither <c>result=0</c> nor <c>result=1 (…)</c>, or the connection
    /// closed before it arrived; or the value holds a line feed and the reply line holds no <c>)</c> after the opening
    /// one to close it, which leaves the channel out of step, as for
    /// <see cref="SendCommandAsync(string, CancellationToken)"/>. The message carries the reply line.
    /// </exception>
    public async ValueTask<string?> DatabaseGetAsync(string family, string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(family);
        ArgumentNullException.ThrowIfNull(key);

        var reply = await SendCommandAsync(
            $"DATABASE GET {AgiArgument.Quote(family)} {AgiArgument.Quote(key)}", cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccess)
            throw new AgiException($"DATABASE GET {family} {key} failed: {reply.RawLine}");

        if (reply.RawLine.AsSpan().TrimEnd().SequenceEqual(NoValueReply))
            return null;

        if (TryReadValue(reply, out var value, out _))
            return value;

        throw new AgiException($"DATABASE GET {family} {key}: the reply carries no value form: {reply.RawLine}");
    }

    /// <inheritdoc />
    /// <remarks>
    /// Sends <c>EXEC "application" "args"</c>: the application and the whole argument string, each as one argument in
    /// double quotes with every <c>\</c> written as <c>\\</c> and every <c>"</c> as <c>\"</c>. <paramref name="args"/>
    /// left empty is left out.
    /// </remarks>
    /// <exception cref="AgiApplicationNotFoundException">
    /// Asterisk replied <c>200 result=-2</c>: it has no application named <paramref name="application"/>, and ran
    /// nothing. An empty name, or one holding a space or other text after the name, names no application.
    /// </exception>
    /// <exception cref="AgiHangupException">
    /// Asterisk replied with status <c>511</c>, which it sends to a command that needs a live channel once the channel
    /// has hung up. After a hangup an <c>EXEC</c> of an application was measured returning <c>0</c>, not <c>511</c>; a
    /// <c>511</c> reply throws this exception, as it does for every command.
    /// </exception>
    /// <exception cref="AgiException">
    /// The reply is not a <c>200</c> success (for example <c>520</c>, a usage error), carries no integer result, or the
    /// connection closed before it arrived.
    /// </exception>
    public async ValueTask<int> ExecAsync(string application, string args = "", CancellationToken cancellationToken = default)
    {
        var cmd = AgiArgument.Exec(application, string.IsNullOrEmpty(args) ? null : args);
        var reply = await SendCommandAsync(cmd, cancellationToken).ConfigureAwait(false);

        if (!reply.IsSuccess)
            throw new AgiException($"EXEC {application} failed: {reply.RawLine}");

        if (!int.TryParse(reply.Result, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var result))
            throw new AgiException($"EXEC {application}: the reply carries no integer result: {reply.RawLine}");

        // -2 is Asterisk's own "no such application" (res_agi); -1 is the application ending the dialplan, which is
        // returned, never read as a missing application.
        if (result == ApplicationNotFoundResult)
            throw new AgiApplicationNotFoundException(application);

        return result;
    }

    private const int ApplicationNotFoundResult = -2;
}
