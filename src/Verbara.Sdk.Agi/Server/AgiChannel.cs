using System.Globalization;
using System.Net.Sockets;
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

    [LoggerMessage(Level = LogLevel.Debug, Message = "[AGI_CMD] Reply: command={Command} status_code={StatusCode}")]
    public static partial void ReplyStatusReceived(ILogger logger, string command, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AGI_CMD] Failed: command={Command} status_code={StatusCode} raw={RawLine}")]
    public static partial void CommandFailed(ILogger logger, string command, int statusCode, string rawLine);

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
/// <para>
/// The call after a cancelled <see cref="GetDataAsync"/> or <see cref="GetDataCommand"/>, whichever method it is, first gets
/// the channel back in step, as <see cref="GetDataAsync"/> describes. So, besides what each method lists, that call can throw
/// <see cref="AgiHangupException"/> when the connection ends meanwhile, or <see cref="AgiException"/> when Asterisk does
/// not confirm in time, with its own command not sent. Cancelled meanwhile, it may have sent a fence, or two, and nothing else.
/// </para>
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

    /// <summary>The clock of the two limits of a resynchronisation; a test replaces it.</summary>
    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Send an AGI command and wait for the reply. A <see cref="SpeechRecognizeCommand"/>, a
    /// <see cref="ReceiveTextCommand"/> and a <see cref="GetDataCommand"/> are sent with a fence; every other command is
    /// read as by <see cref="SendCommandAsync(string, CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One command runs at a time, and a call cancelled before its command is written sends nothing of it, as
    /// <see cref="SendCommandAsync(string, CancellationToken)"/> describes.
    /// </para>
    /// <para>
    /// Asterisk sends the text of <c>SPEECH RECOGNIZE</c>, <c>RECEIVE TEXT</c> and <c>GET DATA</c> back unescaped, so a line
    /// feed in it splits the reply. For those three classes the channel sends the command and then the fence
    /// <see cref="GetVariableAsync"/> describes, and reads every line up to its echo: two commands where 2.11.x sent one.
    /// The reply returned is all that came before the echo: <see cref="AgiReply.RawLine"/> holds every line, joined by line
    /// feeds, without the <c>HANGUP</c> notices at the end, which are recorded in <see cref="HangupNoticeReceived"/>.
    /// Nothing checks its shape, and a reply of more than one line does not throw. <see cref="SpeechRecognizeAsync"/>,
    /// <see cref="ReceiveTextAsync"/> and <see cref="GetDataAsync"/> do check it: prefer them. A reply that is not a
    /// <c>200</c> is answered without the fence and returned (<c>511</c> throws). A connection that closes or fails before
    /// the echo leaves the channel out of step, as for <see cref="GetVariableAsync"/>: every later call throws
    /// <see cref="AgiException"/> with nothing sent. So does cancelling a <see cref="SpeechRecognizeCommand"/> or a
    /// <see cref="ReceiveTextCommand"/> once it has been handed to the connection. After a cancelled
    /// <see cref="GetDataCommand"/> the next call gets the channel back in step first, as <see cref="GetDataAsync"/>
    /// describes; this call does the same when it is that next call.
    /// </para>
    /// <para>
    /// Every other command is read with no fence, a <see cref="GetVariableCommand"/>, a
    /// <see cref="GetFullVariableCommand"/> and a <see cref="DatabaseGetCommand"/> included: a value holding a line feed is
    /// read as <see cref="SendCommandAsync(string, CancellationToken)"/> describes, and so is a cancellation.
    /// </para>
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// The command text built by <paramref name="command"/> contains a line break (CR or LF), for
    /// example from one of its property values, which would split one command into several on the
    /// wire. Nothing is sent, no reply is awaited, and the channel stays usable.
    /// Also thrown, with nothing sent and no reply awaited, when the command holds a NUL character or its line
    /// (UTF-8, with the line feed) is longer than 8191 bytes, the longest line Asterisk reads as one command.
    /// </exception>
    /// <exception cref="AgiException">
    /// The reply to a command sent without the fence carries a value in parentheses that does not end on its line, as for
    /// <see cref="SendCommandAsync(string, CancellationToken)"/>; the connection closed before the reply, or the fence's
    /// echo, arrived; or, with the command not sent, the channel is out of step, or could not be put back in step after a
    /// cancelled digits read.
    /// </exception>
    /// <exception cref="AgiHangupException">
    /// Asterisk replied with status <c>511</c>; or, for a command sent with the fence, the connection closed or failed
    /// after the reply and a <c>HANGUP</c> notice, before the echo, which leaves the channel out of step; or, with the
    /// command not sent, the connection ended while the channel was getting back in step after a cancelled digits read.
    /// </exception>
    public async ValueTask<AgiReply> SendCommandAsync(AgiCommandBase command, CancellationToken cancellationToken = default)
    {
        ThrowIfOutOfStep();
        var cmd = command.BuildCommand();
        if (FencedReadOf(command) is { } read)
        {
            var sent = await SendFencedAsync(cmd, read, cancellationToken).ConfigureAwait(false);
            return JoinReply(in sent);
        }

        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Checked again under the turn: the command this call waited behind may have left the channel out of step.
            ThrowIfOutOfStep();
            if (_resyncOwed) await ResyncAsync(cmd, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// The fenced read of a command class <see cref="SendCommandAsync(AgiCommandBase, CancellationToken)"/> sends with the
    /// fence, or <see langword="null"/> for every other class.
    /// </summary>
    private static FencedRead? FencedReadOf(AgiCommandBase command) => command switch
    {
        SpeechRecognizeCommand => SpeechRead,
        ReceiveTextCommand => TextRead,
        GetDataCommand => DigitsRead,
        _ => null,
    };

    /// <summary>Send a raw command string and wait for the reply, read with no fence.</summary>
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
    /// step. The call after a cancelled digits read (below) is the exception: cancelled while it gets the channel back in
    /// step, it may have sent a fence, or two, but nothing of its command, and the call after it starts again.
    /// </para>
    /// <para>
    /// Cancelling once the command is being written stops the wait, not the command: the command still goes out (at
    /// the latest with the next command) and runs, and its reply can still come, which the next command reads as its own
    /// (a <c>GET DATA</c> that the next command interrupts sends none). Treat the channel as out of step after such a call;
    /// close the connection rather than send another command.
    /// </para>
    /// <para>
    /// The call after a cancelled <see cref="GetDataAsync"/>, or a cancelled <see cref="GetDataCommand"/>, first sends a
    /// fence and waits for its echo, as <see cref="GetDataAsync"/> describes, whatever this command is. A command refused
    /// with <see cref="System.ArgumentException"/> sends no fence either.
    /// </para>
    /// <para>
    /// The reply is read as one line (a <c>520</c> usage block as one block), with no fence, whatever the command: a reply
    /// that holds a line feed is read as more than one reply. A value sent back by a <c>GET VARIABLE</c>,
    /// <c>GET FULL VARIABLE</c> or <c>DATABASE GET</c>, or a text sent back by <c>RECEIVE TEXT</c>, throws when its first
    /// line does not close it (below), and, when the text before the line feed holds a <c>)</c>, is returned cut. The reply
    /// to <c>SPEECH RECOGNIZE</c> or <c>GET DATA</c> is returned cut with no error. After a cut reply is returned, its next
    /// line is read as the next command's reply, so whoever writes that text can forge the reply.
    /// </para>
    /// <para>
    /// This overload is the escape hatch, for a command the SDK has no method or class for. Read values with <see cref="GetVariableAsync"/>,
    /// <see cref="GetFullVariableAsync"/> or <see cref="DatabaseGetAsync"/>, and speech, texts and digits with
    /// <see cref="SpeechRecognizeAsync"/>, <see cref="ReceiveTextAsync"/> or <see cref="GetDataAsync"/>: they fence the read,
    /// so no line of the reply is left for the next command. <see cref="SendCommandAsync(AgiCommandBase, CancellationToken)"/>
    /// fences speech, texts and digits too, not values.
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
    /// Also thrown, with nothing sent, by every call after a reply left the channel out of step that way; and, with this
    /// command not sent, when the channel could not be put back in step after a cancelled digits read.
    /// </para>
    /// </exception>
    /// <exception cref="AgiHangupException">
    /// Asterisk replied with status <c>511</c>; or, with this command not sent, the connection closed or failed while the
    /// channel was getting back in step after a cancelled digits read.
    /// </exception>
    public async ValueTask<AgiReply> SendCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Checked under the turn: the command this call waited behind may have left the channel out of step.
            ThrowIfOutOfStep();
            if (_resyncOwed) await ResyncAsync(command, cancellationToken).ConfigureAwait(false);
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

    // Why the channel is out of step, once it is: a reply, or the rest of one, is still on the connection, ahead of
    // every later reply, so no later command could be matched with its own reply.
    private volatile string? _outOfStepCause;

    private void ThrowIfOutOfStep()
    {
        if (_outOfStepCause is { } cause)
            throw OutOfStep(cause);
    }

    private static AgiException OutOfStep(string cause) =>
        new($"The AGI channel is out of step with Asterisk and sends no more commands: {cause}. End the script so the connection closes.");

    // Whether a digits read was cancelled and its reply may still come: the next call gets the channel back in step before
    // it sends its own command (ResyncAsync). Read and written only under the turn.
    private bool _resyncOwed;

    // How long the first fence's echo is waited for, over five times the longest measured, and the second one's, about a
    // hundred times. Each counts from just before its fence is written, so a write that does not complete is covered.
    private static readonly TimeSpan FirstEchoLimit = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SecondEchoLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the channel back in step after a cancelled digits read, under the turn of the call about to send
    /// <paramref name="command"/>: sends a fence and drops every line up to its echo. Asterisk ends <c>GET DATA</c> when a
    /// command arrives, with no reply line, so one fence is enough unless Asterisk read it together with the
    /// <c>GET DATA</c> line: it then answers neither until something else arrives, which is what the second fence is for.
    /// </summary>
    /// <remarks>
    /// Returns only with the channel in step. A command the writer would refuse throws here, with nothing sent. When the
    /// call's own token is cancelled the resynchronisation is still owed, and the next call starts it again with a new
    /// fence. Any other way out leaves the channel out of step.
    /// </remarks>
    private async ValueTask ResyncAsync(string command, CancellationToken cancellationToken)
    {
        FastAgiWriter.CheckCommand(command);

        // Why the channel is out of step when this ends, or null when it is not.
        var cause = ErrorInResyncCause;
        try
        {
            if (!await SendFenceAndReadItsEchoAsync(FirstEchoLimit, cancellationToken).ConfigureAwait(false)
                && !await SendFenceAndReadItsEchoAsync(SecondEchoLimit, cancellationToken).ConfigureAwait(false))
            {
                cause = UnconfirmedCause;
                throw OutOfStep(cause);
            }

            _resyncOwed = false;
            cause = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cause = null;
            throw;
        }
        catch (AgiHangupException)
        {
            cause = ClosedInResyncCause;
            throw;
        }
        catch (IOException ex)
        {
            cause = ClosedInResyncCause;
            throw new AgiHangupException(FailedInResync, ex);
        }
        catch (SocketException ex)
        {
            cause = ClosedInResyncCause;
            throw new AgiHangupException(FailedInResync, ex);
        }
        finally
        {
            if (cause is not null)
                _outOfStepCause ??= cause;
        }
    }

    /// <summary>
    /// Sends a new fence and reads up to its echo; <see langword="false"/> when the echo did not come within
    /// <paramref name="limit"/>. The lines before it are dropped and never quoted: they may hold digits. Those that say the
    /// channel hung up are recorded.
    /// </summary>
    private async ValueTask<bool> SendFenceAndReadItsEchoAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        using var limitReached = new CancellationTokenSource(limit, TimeProvider);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limitReached.Token);
        try
        {
            var fence = NewFence();
            _writer.BufferCommand(FenceCommand(fence), stop.Token);
            await _writer.FlushAsync(stop.Token).ConfigureAwait(false);
            while (true)
            {
                var (line, _) = await ReadRawLineAsync(stop.Token).ConfigureAwait(false);
                if (line is null)
                    throw new AgiHangupException(ClosedInResync);

                var text = DropOneCr(line);
                if (IsEcho(text, fence, out _))
                    return true;

                if (text == HangupNotice || text.StartsWith(DeadChannelReplyStart, StringComparison.Ordinal))
                    _reader.RecordHangupNotice();
            }
        }
        catch (OperationCanceledException)
        {
            // The caller's cancel wins over the limit, and is thrown with the caller's token, not the linked one.
            cancellationToken.ThrowIfCancellationRequested();
            if (!limitReached.IsCancellationRequested)
                throw;

            return false;
        }
    }

    private void ThrowIfValueDoesNotEnd(string command, AgiReply reply)
    {
        if (!HasValueThatDoesNotEnd(reply))
            return;

        _outOfStepCause ??= $"an earlier reply's value did not end on its line ({reply.RawLine}), so the rest of that value is still on the connection and would be read as the next reply";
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

    private void LogReply(string command, AgiReply reply, bool quotesReply = true)
    {
        if (_logger is null) return;

        if (reply.IsSuccess && !quotesReply)
            AgiChannelLog.ReplyStatusReceived(_logger, command, reply.StatusCode);
        else if (reply.IsSuccess)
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
    /// The value is read from the reply itself, up to its last closing parenthesis before the fence's echo, because
    /// Asterisk sends it unescaped: <c>a)b</c> arrives as <c>200 result=1 (a)b)</c>. <see cref="AgiReply.Extra"/> keeps its
    /// cut at the first closing parenthesis for every command, so a <c>GET VARIABLE</c> sent through
    /// <see cref="SendCommandAsync(string, CancellationToken)"/> reads <c>a</c> there.
    /// </para>
    /// <para>
    /// The read is fenced: under the same turn, once the first line of the reply has been read, the channel sends
    /// <c>GET FULL VARIABLE "N"</c>, with <c>N</c> 32 hexadecimal characters from a cryptographic random source, new for
    /// each read, and reads every line up to the echo <c>200 result=1 (N)</c>. The lines before it are the value, joined
    /// by line feeds, without the trailing <c>HANGUP</c> notices, which are recorded in <see cref="HangupNoticeReceived"/>.
    /// A read so sends two commands.
    /// </para>
    /// <para>
    /// A value of exactly 1023 bytes, counted as received, its line feeds included, may be a longer one cut, the most
    /// <c>GET VARIABLE</c> sends back. When <paramref name="name"/> is a plain variable name, the channel reads it again,
    /// fenced, with <c>GET FULL VARIABLE "${name}"</c>, as <see cref="GetFullVariableAsync"/>, and returns that value: four
    /// commands. A name is plain when it is not empty, holds none of <c>$</c>, <c>{</c>, <c>}</c>, <c>(</c>, <c>)</c>,
    /// <c>:</c>, <c>,</c>, <c>\</c>, <c>"</c>, <c>[</c>, <c>]</c>, a space and a tab, and is at most 8167 bytes in UTF-8,
    /// so the second read's line fits in the 8191 bytes Asterisk reads as one command: a function (a name ending in
    /// <c>)</c>) is never run twice, and the other characters would read as syntax inside <c>${…}</c>. Those values are
    /// returned as <c>GET VARIABLE</c> sent them. The two reads are not atomic: another caller's command, or the
    /// dialplan, can change the variable between them.
    /// </para>
    /// </remarks>
    /// <exception cref="AgiHangupException">
    /// Asterisk replied with status <c>511</c>, to the first read or the second, as for every command; or the connection
    /// closed or failed (a reset, kept as <see cref="Exception.InnerException"/>) after the value's last line and a
    /// <c>HANGUP</c> notice, before the fence's echo, which leaves the channel out of step. A failure with no notice
    /// read is rethrown as the transport raised it, and also leaves the channel out of step. Also thrown, with this command
    /// not sent, when the connection closed or failed while the channel was getting back in step after a cancelled digits
    /// read.
    /// </exception>
    /// <exception cref="AgiException">
    /// The reply is not a <c>200</c> success, or is a <c>200</c> that is neither <c>result=0</c> nor
    /// <c>result=1 (…)</c>; a line other than a <c>HANGUP</c> notice came between a valueless reply and the echo; or the
    /// value's last line does not end in <c>)</c> (the reply was cut). The channel stays in step in each of these cases.
    /// Also thrown when the connection closed before the reply or the echo arrived, which leaves the channel out of step,
    /// and, with nothing sent, by every call once the channel is out of step; and, with this command not sent, when the
    /// channel could not be put back in step after a cancelled digits read.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled. Before the command was handed to the connection nothing of it was
    /// sent and the channel stays in step, or, after a cancelled digits read, is still to be put back in step by the next
    /// call, a fence or two perhaps sent; after it, its flush included, the channel is out of step.
    /// </exception>
    public async ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default)
    {
        var command = $"GET VARIABLE {AgiArgument.Quote(name)}";
        var read = ReadValue(command, ValueRead, await SendFencedAsync(command, ValueRead, cancellationToken).ConfigureAwait(false));
        if (!read.Reply.IsSuccess)
            throw new AgiException($"GET VARIABLE {name} failed: {read.Reply.RawLine}");

        if (read.Value is not { } value)
        {
            if (read.Reply.RawLine.AsSpan().TrimEnd().SequenceEqual(NoValueReply))
                return null;

            throw new AgiException($"GET VARIABLE {name}: the reply carries no value form: {read.Reply.RawLine}");
        }

        if (read.ValueBytes != GetVariableMaxValueBytes || !IsPlainVariableName(name))
            return value;

        return await GetFullVariableAsync(string.Concat("${", name, "}"), channel: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The longest plain name, in UTF-8 bytes, whose second read fits in one line Asterisk reads whole:
    /// <c>GET FULL VARIABLE "${</c>, the name, <c>}"</c> and the line feed, at most 8191 bytes. A plain name holds no
    /// <c>\</c> or <c>"</c>, so quoting adds nothing to it.
    /// </summary>
    private static readonly int MaxRereadNameBytes = FastAgiWriter.MaxLineBytes - "GET FULL VARIABLE \"${}\"\n".Length;

    /// <summary>The most bytes of a value Asterisk sends back to <c>GET VARIABLE</c>; a longer value arrives cut to them, unmarked.</summary>
    private const int GetVariableMaxValueBytes = 1023;

    /// <summary>
    /// Whether <paramref name="name"/> reads inside <c>${…}</c> as the same variable name: not a function (it would end
    /// in <c>)</c>) and holding no character that <c>${…}</c> reads as syntax (<c>$</c>, <c>{</c>, <c>}</c>, <c>(</c>,
    /// <c>)</c>, <c>:</c>), and none of <c>,</c>, <c>\</c>, <c>"</c>, <c>[</c>, <c>]</c>, a space or a tab; and short
    /// enough that the second read's command line is not refused as longer than Asterisk reads.
    /// </summary>
    private static bool IsPlainVariableName(string name) =>
        name.Length > 0 && name.AsSpan().IndexOfAny(NotInPlainName) < 0
        && System.Text.Encoding.UTF8.GetByteCount(name) <= MaxRereadNameBytes;

    private static readonly System.Buffers.SearchValues<char> NotInPlainName = System.Buffers.SearchValues.Create("${}():,\\\"[] \t");

    /// <summary>Asterisk's reply to <c>GET VARIABLE</c> when the variable has no value, or the function does not exist or failed.</summary>
    private const string NoValueReply = "200 result=0";

    /// <summary>
    /// What a fenced value read got: the first reply line, parsed as for every command, and, when that line opened a
    /// value form (<c>200 result=1 (</c>), the whole value and its length in bytes as received.
    /// </summary>
    private readonly record struct FencedReply(AgiReply Reply, string? Value, int ValueBytes);

    /// <summary>
    /// Whether the lines read, less the trailing <c>HANGUP</c> notices, are a whole reply to the command sent. Asked only
    /// when the echo will not be read (a cancel, a closed or a failed connection).
    /// </summary>
    private delegate bool ReplyIsComplete(in ReplyLines lines, AgiReply reply);

    /// <summary>What a fenced send takes from the read that asks for it.</summary>
    /// <param name="name">What the read is called when it leaves the channel out of step.</param>
    /// <param name="isComplete">Whether the lines read are a whole reply, by the command's own reply form.</param>
    /// <param name="quotesReply">
    /// Whether the log line of a <c>200</c> and the exceptions of a cut reply quote it; without it they name the command
    /// and the reason only.
    /// </param>
    /// <param name="resyncsAfterCancel">
    /// Whether the call after a cancelled read gets the channel back in step; without it the channel refuses every later
    /// call. Only for a command Asterisk ends as soon as another arrives: any other keeps the fence waiting until it ends.
    /// </param>
    private sealed class FencedRead(string name, ReplyIsComplete isComplete, bool quotesReply, bool resyncsAfterCancel = false)
    {
        public string Name { get; } = name;

        public ReplyIsComplete IsComplete { get; } = isComplete;

        public bool QuotesReply { get; } = quotesReply;

        public bool ResyncsAfterCancel { get; } = resyncsAfterCancel;
    }

    private static readonly FencedRead ValueRead = new("a value read", ValueCompleteBeforeNotices, quotesReply: true);
    private static readonly FencedRead DigitsRead = new("a digits read", OneLineBeforeNotices, quotesReply: false, resyncsAfterCancel: true);
    private static readonly FencedRead TextRead = new("a text read", ValueCompleteBeforeNotices, quotesReply: false);
    private static readonly FencedRead SpeechRead = new("a speech read", SpeechCompleteBeforeNotices, quotesReply: false);

    /// <summary>
    /// What a fenced send read: the first reply line, parsed as for every command, and, when the fence was sent and its
    /// echo read (<see cref="Echoed"/>), every line before the echo as received, the first included and any
    /// <c>HANGUP</c> notice after it.
    /// </summary>
    private readonly struct FencedLines(AgiReply reply, ReplyLines lines, bool echoed, string? gluedText)
    {
        public AgiReply Reply { get; } = reply;

        public ReplyLines Lines { get; } = lines;

        public bool Echoed { get; } = echoed;

        /// <summary>The text that came before the echo on the echo's own line, or <see langword="null"/> when none did.</summary>
        public string? GluedText { get; } = gluedText;
    }

    /// <summary>
    /// Sends <paramref name="command"/>, then, once the first line of its reply has been read and under the same turn,
    /// <c>GET FULL VARIABLE "N"</c> with <c>N</c> 32 hexadecimal characters drawn for this call, and reads every line up
    /// to Asterisk's echo of it, <c>200 result=1 (N)</c>. A first reply that is not a <c>200</c> is answered without the
    /// fence. The lines are returned as read: what they mean is the caller's to say, and
    /// <paramref name="read"/> says it when the echo will not come.
    /// </summary>
    private async ValueTask<FencedLines> SendFencedAsync(
        string command, FencedRead read, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        var isComplete = read.IsComplete;
        var handedOver = false;
        var settled = false;
        var cause = UnreadReplyCause;
        // The reply's lines read so far, once its first line was a 200: a cancel or a closed connection before the echo
        // still records the HANGUP notices already read after the reply's last line.
        var lines = default(ReplyLines);
        AgiReply? firstReply = null;
        // Whether a HANGUP notice came before the reply's first line.
        var noticed = false;
        try
        {
            ThrowIfOutOfStep();
            if (_resyncOwed) await ResyncAsync(command, cancellationToken).ConfigureAwait(false);
            if (_logger is not null) AgiChannelLog.CommandSending(_logger, command);

            // Every exception before the line is handed over leaves nothing on the connection: the channel stays in step.
            _writer.BufferCommand(command, cancellationToken);
            handedOver = true;
            await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);

            string first;
            int firstBytes;
            while (true)
            {
                var (line, bytes) = await ReadRawLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    cause = ClosedCause;
                    throw new AgiException("Connection closed while waiting for reply");
                }

                var text = DropOneCr(line);
                if (text == HangupNotice)
                {
                    _reader.RecordHangupNotice();
                    noticed = true;
                    continue;
                }

                if (text.StartsWith(InterimReplyStart, StringComparison.Ordinal))
                    continue;

                if (text.StartsWith(UsageBlockStart, StringComparison.Ordinal))
                {
                    var block = await _reader.ReadUsageBlockAsync(text, cancellationToken).ConfigureAwait(false);
                    if (block is null)
                    {
                        cause = ClosedCause;
                        throw new AgiException("Connection closed while waiting for reply");
                    }

                    settled = true;
                    LogReply(command, block);
                    return new FencedLines(block, default, echoed: false, gluedText: null);
                }

                first = line;
                firstBytes = bytes;
                break;
            }

            var firstText = DropOneCr(first);
            var reply = AgiReply.Parse(firstText, firstBytes - (first.Length - firstText.Length));
            LogReply(command, reply, read.QuotesReply);
            if (!reply.IsSuccess)
            {
                // No value follows a refusal, so no fence is sent.
                settled = true;
                ThrowIfHangup(reply);
                return new FencedLines(reply, default, echoed: false, gluedText: null);
            }

            // The first line, and a list only once a second one arrives: a one-line reply, the common case, needs none.
            lines = new ReplyLines(first, firstBytes);
            firstReply = reply;

            var fence = NewFence();
            _writer.BufferCommand(FenceCommand(fence), cancellationToken);
            await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var (line, bytes) = await ReadRawLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    cause = ClosedCause;
                    var held = RecordHeldNotices(in lines, reply, isComplete);
                    if (isComplete(in lines, reply) && (noticed || held))
                        throw new AgiHangupException($"{command}: the channel hung up and the connection closed after the reply");

                    throw new AgiException("Connection closed while waiting for reply");
                }

                var text = DropOneCr(line);
                if (IsEcho(text, fence, out var gluedLength))
                {
                    // The echo was read: whatever the caller throws from here on leaves the channel in step.
                    settled = true;
                    return new FencedLines(reply, lines, echoed: true, gluedLength == 0 ? null : text[..gluedLength]);
                }

                lines.Add(line, bytes);
            }
        }
        catch (OperationCanceledException) when (handedOver && !settled)
        {
            cause = CancelledCause;
            if (firstReply is not null)
                RecordHeldNotices(in lines, firstReply, isComplete);
            if (read.ResyncsAfterCancel)
            {
                // The next call settles it: the channel does not refuse.
                _resyncOwed = true;
                settled = true;
            }

            throw;
        }
        catch (IOException ex) when (handedOver && !settled)
        {
            cause = ClosedCause;
            if (HangupOnFailedConnection(command, in lines, firstReply, isComplete, noticed, ex) is { } hangup)
                throw hangup;
            throw;
        }
        catch (SocketException ex) when (handedOver && !settled)
        {
            cause = ClosedCause;
            if (HangupOnFailedConnection(command, in lines, firstReply, isComplete, noticed, ex) is { } hangup)
                throw hangup;
            throw;
        }
        finally
        {
            if (handedOver && !settled)
                _outOfStepCause ??= cause.Replace(ReadName, read.Name, StringComparison.Ordinal);
            _turn.Release();
        }
    }

    /// <summary>
    /// Reads the value of a value read from the lines a fenced send returned: everything between the value's first line
    /// and the echo, line feeds included, except <c>HANGUP</c> notices after its last line. No value for a refusal or for a
    /// reply that opened no value form; throws when the reply was cut or a line that is not a notice followed a valueless
    /// reply. The channel is in step in every case.
    /// </summary>
    private FencedReply ReadValue(string command, FencedRead read, in FencedLines sent)
    {
        var reply = sent.Reply;
        if (!sent.Echoed)
            return new FencedReply(reply, null, -1);

        var lines = sent.Lines;
        var glued = sent.GluedText is not null;
        var hasValueForm = reply.RawLine.StartsWith(ValueReplyStart, StringComparison.Ordinal);
        var notices = TrailingNotices(in lines);
        // HANGUP lines count as notices only after a complete value, as on a close or a cancel: before a cut
        // value's last line they are value text.
        if (notices > 0 && !(hasValueForm && (glued || !ValueCompleteBeforeNotices(in lines, reply))))
            _reader.RecordHangupNotice();
        lines.RemoveLast(notices);

        if (!hasValueForm)
        {
            if (lines.Count > 1)
            {
                // Only notices may follow a valueless reply: each HANGUP among the lines is one, wherever it falls.
                var stray = FirstLineNotANotice(in lines, out var strayNoticed);
                if (strayNoticed)
                    _reader.RecordHangupNotice();
                throw new AgiException(read.QuotesReply
                    ? $"{command}: a line that is neither a reply nor a HANGUP notice came between the reply ({reply.RawLine}) and the fence's echo: {stray}"
                    : $"{command}: a line that is neither a reply nor a HANGUP notice came between the reply and the fence's echo");
            }

            if (glued)
                throw new AgiException($"{command}: the reply was cut: the fence's echo arrived inside a line");

            return new FencedReply(reply, null, -1);
        }

        if (glued || !ValueCompleteBeforeNotices(in lines, reply))
            throw new AgiException(
                $"{command}: the reply was cut: its value's last line does not end in ')'. The value is not returned; the channel is in step.");

        return Assemble(reply, in lines);
    }

    /// <summary>
    /// Ends the read of a reply that is one line: records the <c>HANGUP</c> notices after it, and throws when anything
    /// else came before the echo, which means a line feed split the reply. The channel is in step in both cases.
    /// </summary>
    private void EndOneLineReply(string command, in FencedLines sent)
    {
        var notices = RecordNoticesBeforeEcho(in sent);
        if (sent.GluedText is not null || sent.Lines.Count - notices > 1)
            throw new AgiException(
                $"{command}: the reply was split: more text came between its first line and the fence's echo. The reply is not returned; the channel is in step.");
    }

    /// <summary>
    /// Records the <c>HANGUP</c> notices at the end of the lines before the echo and returns how many there are. None when
    /// other text came right before the echo, on its line: what came earlier is then not at the end.
    /// </summary>
    private int RecordNoticesBeforeEcho(in FencedLines sent)
    {
        var lines = sent.Lines;
        var notices = sent.GluedText is null ? TrailingNotices(in lines) : 0;
        if (notices > 0)
            _reader.RecordHangupNotice();
        return notices;
    }

    /// <summary>
    /// Every line a fenced send read before the echo as one reply, joined by line feeds, the text that came before the echo
    /// on its line last, without the <c>HANGUP</c> notices at the end, which are recorded. A refusal is returned as it is.
    /// </summary>
    private AgiReply JoinReply(in FencedLines sent)
    {
        if (!sent.Echoed)
            return sent.Reply;

        var lines = sent.Lines;
        lines.RemoveLast(RecordNoticesBeforeEcho(in sent));
        if (lines.Count == 1 && sent.GluedText is null)
            return sent.Reply;

        var joined = new System.Text.StringBuilder(lines[0].Line);
        for (var i = 1; i < lines.Count; i++)
            joined.Append('\n').Append(lines[i].Line);
        if (sent.GluedText is { } glued)
            joined.Append('\n').Append(glued);

        // A CR that ends the last line is part of the line ending; before an echo on the same line it is text.
        var text = joined.ToString();
        return AgiReply.Parse(sent.GluedText is null ? DropOneCr(text) : text);
    }

    /// <summary>
    /// When the connection fails (a reset, an I/O error) before the fence's echo: records the <c>HANGUP</c> notices
    /// already read after a complete reply, and returns the <see cref="AgiHangupException"/> a clean end of the stream
    /// would have thrown there, carrying <paramref name="failure"/>, when the reply's last line was read and a notice
    /// came before the reply or after it; otherwise <see langword="null"/>, and the failure is rethrown as is.
    /// </summary>
    private AgiHangupException? HangupOnFailedConnection(string command, in ReplyLines lines, AgiReply? firstReply,
        ReplyIsComplete isComplete, bool noticed, Exception failure)
    {
        if (firstReply is null)
            return null;

        var held = RecordHeldNotices(in lines, firstReply, isComplete);
        return isComplete(in lines, firstReply) && (noticed || held)
            ? new AgiHangupException($"{command}: the channel hung up and the connection failed after the reply", failure)
            : null;
    }

    private ValueTask<(string? Line, int ByteCount)> ReadRawLineAsync(CancellationToken cancellationToken) =>
        _reader.ReadRawLineAsync(cancellationToken);

    /// <summary>
    /// The lines of one reply as read: the first, and a list of the others only once there is one, so a one-line reply
    /// allocates nothing for them.
    /// </summary>
    private struct ReplyLines(string first, int firstBytes)
    {
        private List<(string Line, int Bytes)>? _more;

        public readonly int Count => 1 + (_more?.Count ?? 0);

        public readonly (string Line, int Bytes) this[int index] => index == 0 ? (first, firstBytes) : _more![index - 1];

        public void Add(string line, int bytes) => (_more ??= []).Add((line, bytes));

        public readonly void RemoveLast(int count)
        {
            if (count > 0)
                _more!.RemoveRange(_more.Count - count, count);
        }
    }

    /// <summary>
    /// Whether <paramref name="text"/> ends with the echo <c>200 result=1 (N)</c> of <paramref name="fence"/>, and how
    /// many characters came before it on the line (<paramref name="gluedLength"/>), without building the echo's text.
    /// </summary>
    private static bool IsEcho(string text, string fence, out int gluedLength)
    {
        var span = text.AsSpan();
        gluedLength = 0;
        if (!span.EndsWith(')') || !span[..^1].EndsWith(fence, StringComparison.Ordinal))
            return false;

        var before = span[..^(fence.Length + 1)];
        if (!before.EndsWith(ValueReplyStart, StringComparison.Ordinal))
            return false;

        gluedLength = before.Length - ValueReplyStart.Length;
        return true;
    }

    /// <summary>
    /// Whether the lines of a value read's reply, less the trailing <c>HANGUP</c> notices, end it: a value's last line
    /// ends in <c>)</c>; a reply with no value form is one line.
    /// </summary>
    private static bool ValueCompleteBeforeNotices(in ReplyLines lines, AgiReply reply)
    {
        var end = lines.Count - TrailingNotices(in lines);
        if (!reply.RawLine.StartsWith(ValueReplyStart, StringComparison.Ordinal))
            return end == 1;

        var last = DropOneCr(lines[end - 1].Line);
        return last.EndsWith(')') && (end > 1 || last.Length > ValueReplyStart.Length);
    }

    /// <summary>Whether the lines of a one-line reply, less the trailing <c>HANGUP</c> notices, are that one line.</summary>
    private static bool OneLineBeforeNotices(in ReplyLines lines, AgiReply reply) =>
        lines.Count - TrailingNotices(in lines) == 1;

    /// <summary>
    /// Whether the lines of a <c>SPEECH RECOGNIZE</c> reply, less the trailing <c>HANGUP</c> notices, are a whole one: the
    /// first line is in one of the command's forms, and only <c>(speech)</c>, which nothing closes, goes on over later
    /// lines.
    /// </summary>
    private static bool SpeechCompleteBeforeNotices(in ReplyLines lines, AgiReply reply) =>
        TryReadSpeechForm(reply.RawLine, out var outcome, out _)
        && (outcome == AgiSpeechOutcome.Speech || OneLineBeforeNotices(in lines, reply));

    /// <summary>
    /// When the echo will not be read (a closed connection, a cancel), records the <c>HANGUP</c> notices already read
    /// after a complete reply's last line, as the echo would have; returns whether there were any.
    /// </summary>
    private bool RecordHeldNotices(in ReplyLines lines, AgiReply reply, ReplyIsComplete isComplete)
    {
        if (TrailingNotices(in lines) == 0 || !isComplete(in lines, reply))
            return false;

        _reader.RecordHangupNotice();
        return true;
    }

    /// <summary>
    /// The first line after the reply that is not an exact <c>HANGUP</c> notice, line end dropped, and whether a notice
    /// came among those lines; <paramref name="lines"/> holds at least two lines and is not all notices.
    /// </summary>
    private static string FirstLineNotANotice(in ReplyLines lines, out bool noticed)
    {
        noticed = false;
        for (var i = 1; i < lines.Count; i++)
        {
            var text = DropOneCr(lines[i].Line);
            if (text != HangupNotice)
                return text;
            noticed = true;
        }

        return string.Empty;
    }

    /// <summary>The number of exact <c>HANGUP</c> lines at the end of <paramref name="lines"/>, the first line excluded.</summary>
    private static int TrailingNotices(in ReplyLines lines)
    {
        var count = 0;
        for (var i = lines.Count - 1; i > 0 && DropOneCr(lines[i].Line) == HangupNotice; i--)
            count++;
        return count;
    }

    /// <summary>
    /// The value of a reply whose lines end in <c>)</c>: the text after <c>200 result=1 (</c>, then each later line after
    /// a line feed, without the last line's one CR before its line feed and its closing <c>)</c>; and its length in bytes
    /// as received, line feeds included.
    /// </summary>
    private static FencedReply Assemble(AgiReply reply, in ReplyLines lines)
    {
        var last = lines.Count - 1;
        var (lastLine, lastBytes) = lines[last];
        var lastText = DropOneCr(lastLine);
        var bytes = -ValueReplyStart.Length - 1 - (lastLine.Length - lastText.Length);
        if (last == 0)
            return new FencedReply(reply, lastText[ValueReplyStart.Length..^1], bytes + lastBytes);

        var value = new System.Text.StringBuilder();
        for (var i = 0; i <= last; i++)
        {
            var (line, lineBytes) = lines[i];
            var text = i == last ? lastText[..^1] : line;
            if (i == 0)
                value.Append(text, ValueReplyStart.Length, text.Length - ValueReplyStart.Length);
            else
                value.Append('\n').Append(text);
            bytes += lineBytes + (i == 0 ? 0 : 1);
        }

        return new FencedReply(reply, value.ToString(), bytes);
    }

    private static string DropOneCr(string line) => line.EndsWith('\r') ? line[..^1] : line;

    /// <summary>
    /// 32 lowercase hexadecimal characters from a cryptographic random source, new for each read. The random bytes of
    /// <see cref="FencesPerDraw"/> fences are drawn at once: one draw costs about as much as the rest of a fenced read in
    /// process. Each fence's bytes are used once and cleared. Called only under the turn, so the buffer needs no lock.
    /// </summary>
    private string NewFence()
    {
        var pool = _fenceRandom ??= new byte[FenceRandomBytes * FencesPerDraw];
        if (_fenceRandomUsed == FencesPerDraw)
        {
            System.Security.Cryptography.RandomNumberGenerator.Fill(pool);
            _fenceRandomUsed = 0;
        }

        var random = pool.AsSpan(_fenceRandomUsed++ * FenceRandomBytes, FenceRandomBytes);
        var fence = Convert.ToHexStringLower(random);
        random.Clear();
        return fence;
    }

    private static string FenceCommand(string fence) => string.Concat("GET FULL VARIABLE \"", fence, "\"");

    private const int FenceRandomBytes = 16;
    private const int FencesPerDraw = 16;

    // The random bytes of the next fences; null until the first value read. Read and written only under the turn.
    private byte[]? _fenceRandom;
    private int _fenceRandomUsed = FencesPerDraw;

    private const string HangupNotice = "HANGUP";
    private const string InterimReplyStart = "100 ";
    private const string UsageBlockStart = "520-";
    private const string DeadChannelReplyStart = "511 ";

    /// <summary>Where a cause names the read that left the channel out of step (<see cref="FencedRead.Name"/>).</summary>
    private const string ReadName = "{read}";

    private const string UnreadReplyCause =
        ReadName + " stopped before Asterisk's echo of its fence was read, so the rest of its reply may still be on the connection and would be read as the next reply";

    private const string CancelledCause =
        ReadName + " was cancelled after its command was handed to the connection, so its reply, or the rest of it, is still on the connection and would be read as the next reply";

    private const string ClosedCause = "the connection closed during " + ReadName;

    private const string UnconfirmedCause =
        "a digits read was cancelled and Asterisk did not confirm in time that nothing of it was left on the connection, so its reply could be read as the next reply";

    private const string ErrorInResyncCause =
        "an error stopped the channel from getting back in step after a digits read was cancelled, so that read's reply could be read as the next reply";

    private const string ClosedInResyncCause = "the connection closed after a digits read was cancelled, before the channel was back in step";

    private const string ClosedInResync =
        "The connection closed while the channel was getting back in step after a cancelled digits read. The command was not sent.";

    private const string FailedInResync =
        "The connection failed while the channel was getting back in step after a cancelled digits read. The command was not sent.";

    /// <summary>The start of Asterisk's reply to <c>GET VARIABLE</c> when it has a value, which follows in parentheses.</summary>
    private const string ValueReplyStart = "200 result=1 (";

    /// <inheritdoc />
    /// <remarks>
    /// Sends <c>GET FULL VARIABLE "expression"</c>, or <c>GET FULL VARIABLE "expression" "channel"</c>, each part in
    /// double quotes with every <c>\</c> written as <c>\\</c> and every <c>"</c> as <c>\"</c>, then the fence, and reads
    /// the value up to its last closing parenthesis before the echo, as <see cref="GetVariableAsync"/> does, line feeds
    /// included.
    /// </remarks>
    /// <exception cref="AgiChannelNotFoundException">
    /// <paramref name="channel"/> was given and Asterisk replied <c>200 result=0</c>: almost certainly it has no channel
    /// by that name or uniqueid, though Asterisk sends the same reply when it cannot allocate the buffer for the
    /// expansion. The echo has been read, so the channel stays in step.
    /// </exception>
    /// <exception cref="AgiHangupException">
    /// Asterisk replied with status <c>511</c>, as for every command; or the connection closed or failed after the value
    /// and a <c>HANGUP</c> notice, as for <see cref="GetVariableAsync"/>.
    /// </exception>
    /// <exception cref="AgiException">
    /// The reply is not a <c>200</c> success, is a <c>200</c> that is not <c>result=1 (…)</c> (other than the
    /// <c>result=0</c> above), or was cut, as for <see cref="GetVariableAsync"/>, with the channel in step; or the
    /// connection closed before the reply or the echo arrived, which leaves the channel out of step.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled, with the channel in step or out of step as for
    /// <see cref="GetVariableAsync"/>.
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
        var read = ReadValue(command, ValueRead, await SendFencedAsync(command, ValueRead, cancellationToken).ConfigureAwait(false));
        var reply = read.Reply;
        if (!reply.IsSuccess)
            throw new AgiException($"GET FULL VARIABLE {expression} failed: {reply.RawLine}");

        if (read.Value is { } value)
            return value;

        // Asterisk sends result=0 to GET FULL VARIABLE when the channel named does not exist, and also when it cannot
        // allocate the expansion's buffer (res_agi); the first is by far the likely reading. The script's own channel
        // always exists.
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
    /// guessed at and throws. The read is fenced, as <see cref="GetVariableAsync"/> describes: it sends <c>GET DATA</c> and
    /// then the fence, and only <c>HANGUP</c> notices may come between the reply and the echo.
    /// <para>
    /// After a cancelled digits read, the next call to any method that sends a command first sends a fence and drops every
    /// line up to its echo. A <c>HANGUP</c> notice or a <c>511</c> among them is recorded in
    /// <see cref="HangupNoticeReceived"/>. When this read is that next call, it does the same before it sends its own
    /// <c>GET DATA</c>. If the connection ends instead, the call throws <see cref="AgiHangupException"/>, with the
    /// connection's failure as its <see cref="Exception.InnerException"/> when there is one: the connections of
    /// <see cref="FastAgiServer"/> report a failure as a clean close, so there it has none.
    /// </para>
    /// </remarks>
    /// <exception cref="AgiHangupException">
    /// Asterisk replied with status <c>511</c>, as for every command; or the connection closed or failed after the reply
    /// and a <c>HANGUP</c> notice, before the fence's echo, which leaves the channel out of step.
    /// </exception>
    /// <exception cref="AgiException">
    /// Asterisk replied <c>200 result=-1</c>, which it sends when it cannot play <paramref name="file"/> and when the
    /// channel hangs up during the read; or the reply is not a <c>200</c> success, or carries anything but digits and an
    /// optional <c>(timeout)</c>: the message carries the reply line. Also thrown when more text came between the reply
    /// and the echo, because a line feed split the reply: the message says so and does not quote it. The channel stays in
    /// step in each of these cases. Also thrown when the connection closed before the reply or the echo arrived, which
    /// leaves the channel out of step, and, with nothing sent, by every call once the channel is out of step.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled. Before the command was handed to the connection nothing of it was
    /// sent. After it, the read throws without waiting for Asterisk, and the next call gets the channel back in step.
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
        var sent = await SendFencedAsync(cmd, DigitsRead, cancellationToken).ConfigureAwait(false);
        var reply = sent.Reply;
        if (!reply.IsSuccess)
            throw new AgiException($"GET DATA {file} failed: {reply.RawLine}");

        EndOneLineReply(cmd, in sent);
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
    /// <exception cref="AgiHangupException">
    /// Asterisk replied with status <c>511</c>, as for every command; or the connection closed or failed after the reply
    /// and a <c>HANGUP</c> notice, before the fence's echo, which leaves the channel out of step.
    /// </exception>
    /// <exception cref="AgiException">
    /// The reply is not a <c>200</c> success, is a <c>200</c> that is neither <c>result=1 (…)</c> nor <c>result=-1</c>, or
    /// was cut, with the channel in step; or the connection closed before the reply or the echo arrived, which leaves the
    /// channel out of step. The message names the command and the reason and does not quote the reply. Also thrown, with
    /// nothing sent, by every call once the channel is out of step.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled, with the channel in step or out of step as for
    /// <see cref="GetVariableAsync"/>.
    /// </exception>
    public async ValueTask<string?> ReceiveTextAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var command = string.Create(CultureInfo.InvariantCulture, $"RECEIVE TEXT {WholeUnits(timeout, TimeSpan.TicksPerMillisecond)}");
        var read = ReadValue(command, TextRead, await SendFencedAsync(command, TextRead, cancellationToken).ConfigureAwait(false));
        var reply = read.Reply;
        if (!reply.IsSuccess)
            throw new AgiException(string.Create(CultureInfo.InvariantCulture, $"{command} failed: Asterisk replied with status {reply.StatusCode}"));

        if (read.Value is { } text)
            return text;

        if (reply.RawLine.AsSpan().TrimEnd().SequenceEqual(NoTextReply))
            return null;

        throw new AgiException($"{command}: the reply is neither a text nor result=-1");
    }

    /// <summary>Asterisk's reply to <c>RECEIVE TEXT</c> when no text came: the timeout ran out, or the channel hung up.</summary>
    private const string NoTextReply = "200 result=-1";

    /// <inheritdoc />
    /// <exception cref="AgiHangupException">
    /// Asterisk replied with status <c>511</c>, as for every command; or the connection closed or failed after the reply
    /// and a <c>HANGUP</c> notice, before the fence's echo, which leaves the channel out of step.
    /// </exception>
    /// <exception cref="AgiException">
    /// The reply is not a <c>200</c> success, is a <c>200</c> in none of the command's forms, or was split or cut, with the
    /// channel in step; or the connection closed before the reply or the echo arrived, which leaves the channel out of
    /// step. The message names the command and the reason and does not quote the reply. Also thrown, with nothing sent, by
    /// every call once the channel is out of step.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled, with the channel in step or out of step as for
    /// <see cref="GetVariableAsync"/>.
    /// </exception>
    public async ValueTask<AgiSpeechResult> SpeechRecognizeAsync(string prompt, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        var command = string.Create(CultureInfo.InvariantCulture, $"SPEECH RECOGNIZE {AgiArgument.Quote(prompt)} {WholeUnits(timeout, TimeSpan.TicksPerSecond)}");
        var sent = await SendFencedAsync(command, SpeechRead, cancellationToken).ConfigureAwait(false);
        var reply = sent.Reply;
        if (!reply.IsSuccess)
            throw new AgiException(string.Create(CultureInfo.InvariantCulture, $"{command} failed: Asterisk replied with status {reply.StatusCode}"));

        if (!TryReadSpeechForm(reply.RawLine, out var outcome, out var fieldsStart))
        {
            RecordNoticesBeforeEcho(in sent);
            throw new AgiException($"{command}: the reply is in none of the forms of a speech reply");
        }

        if (outcome != AgiSpeechOutcome.Speech)
            EndOneLineReply(command, in sent);
        else if (sent.GluedText is not null)
            throw new AgiException($"{command}: the reply was cut: the fence's echo arrived inside a line. The reply is not returned; the channel is in step.");

        return new AgiSpeechResult { Outcome = outcome, Fields = JoinReply(in sent).RawLine[fieldsStart..] };
    }

    /// <summary>
    /// The form of the first line of a <c>SPEECH RECOGNIZE</c> reply, and where the text after it and its one separating
    /// space starts (<paramref name="fieldsStart"/>); <see langword="false"/> when the line is in none of the forms.
    /// </summary>
    private static bool TryReadSpeechForm(string line, out AgiSpeechOutcome outcome, out int fieldsStart)
    {
        foreach (var (start, formOutcome) in SpeechForms)
        {
            if (!line.StartsWith(start, StringComparison.Ordinal) || (line.Length > start.Length && line[start.Length] != ' '))
                continue;

            outcome = formOutcome;
            fieldsStart = Math.Min(start.Length + 1, line.Length);
            return true;
        }

        outcome = default;
        fieldsStart = 0;
        return false;
    }

    /// <summary>How each reply to <c>SPEECH RECOGNIZE</c> starts (res_agi).</summary>
    private static readonly (string Start, AgiSpeechOutcome Outcome)[] SpeechForms =
    [
        ("200 result=1 (speech)", AgiSpeechOutcome.Speech),
        ("200 result=1 (digit)", AgiSpeechOutcome.Digit),
        ("200 result=1 (timeout)", AgiSpeechOutcome.Timeout),
        ("200 result=1 (hangup)", AgiSpeechOutcome.Hangup),
        ("200 result=0", AgiSpeechOutcome.NotAttempted),
    ];

    /// <summary>
    /// <paramref name="timeout"/> in the unit a command reads, rounded up to the whole unit; throws when it is negative or
    /// past <see cref="int.MaxValue"/> units.
    /// </summary>
    private static long WholeUnits(TimeSpan timeout, long ticksPerUnit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, TimeSpan.FromTicks(int.MaxValue * ticksPerUnit));
        return (timeout.Ticks + ticksPerUnit - 1) / ticksPerUnit;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Sends <c>DATABASE GET "family" "key"</c>, each part in double quotes with every <c>\</c> written as <c>\\</c> and
    /// every <c>"</c> as <c>\"</c>, and reads the value from the reply line up to its last closing parenthesis, as
    /// <see cref="GetVariableAsync"/> does. <see cref="AgiReply.Extra"/> keeps its cut at the first closing parenthesis, so
    /// a <c>DATABASE GET</c> sent through <see cref="SendCommandAsync(string, CancellationToken)"/> reads <c>a</c> for
    /// <c>a)b</c> there.
    /// <para>
    /// The read is fenced, as <see cref="GetVariableAsync"/> describes, so a value holding line feeds comes back whole:
    /// <c>a)x</c> LF <c>b</c> returns <c>a)x</c> LF <c>b</c>. For a key that does not exist the echo is read before
    /// <see langword="null"/> is returned.
    /// </para>
    /// </remarks>
    /// <exception cref="AgiHangupException">
    /// Asterisk replied with status <c>511</c>, as for every command; or the connection closed or failed after the value
    /// and a <c>HANGUP</c> notice, as for <see cref="GetVariableAsync"/>.
    /// </exception>
    /// <exception cref="AgiException">
    /// Asterisk replied <c>200 result=-1</c> (it could not allocate room for the value), or the reply is not a
    /// <c>200</c> success, is a <c>200</c> that is neither <c>result=0</c> nor <c>result=1 (…)</c>, or was cut, as for
    /// <see cref="GetVariableAsync"/>, with the channel in step; or the connection closed before the reply or the echo
    /// arrived, which leaves the channel out of step. The message carries the reply's first line.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled, with the channel in step or out of step as for
    /// <see cref="GetVariableAsync"/>.
    /// </exception>
    public async ValueTask<string?> DatabaseGetAsync(string family, string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(family);
        ArgumentNullException.ThrowIfNull(key);

        var command = $"DATABASE GET {AgiArgument.Quote(family)} {AgiArgument.Quote(key)}";
        var read = ReadValue(command, ValueRead, await SendFencedAsync(command, ValueRead, cancellationToken).ConfigureAwait(false));
        var reply = read.Reply;
        if (!reply.IsSuccess)
            throw new AgiException($"DATABASE GET {family} {key} failed: {reply.RawLine}");

        if (read.Value is { } value)
            return value;

        if (reply.RawLine.AsSpan().TrimEnd().SequenceEqual(NoValueReply))
            return null;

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
