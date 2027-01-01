using Verbara.Sdk.Enums;

namespace Verbara.Sdk;

/// <summary>
/// Represents an async FastAGI server that accepts AGI connections from Asterisk.
/// </summary>
public interface IAgiServer : IAsyncDisposable
{
    /// <summary>Port the server listens on (default: 4573).</summary>
    int Port { get; }

    /// <summary>Whether the server is currently running.</summary>
    bool IsRunning { get; }

    /// <summary>Current server lifecycle state.</summary>
    AgiServerState State { get; }

    /// <summary>
    /// Start accepting AGI connections. A start while the server is running completes and changes nothing.
    /// </summary>
    /// <param name="cancellationToken">
    /// Bounds only the start. Cancelling it after the start returned does not stop the server and does not
    /// end a script it is serving; call <see cref="StopAsync"/> or dispose the server for that.
    /// </param>
    ValueTask StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stop accepting connections and shutdown gracefully. A start made while the stop is ending is not undone: the server
    /// it starts goes on running, and <see cref="State"/> can read <see cref="AgiServerState.Listening"/> when the stop returns.
    /// The stop runs the callbacks that scripts registered on their cancellation token. One that throws does not make the stop
    /// throw: the server stops, and the failure is logged. Only an <see cref="OutOfMemoryException"/> reaches the caller, inside
    /// an <see cref="AggregateException"/>, once the server has stopped. An <c>async</c> callback that throws after its first
    /// <c>await</c> is not covered: .NET raises that exception on the thread pool, where it ends the process.
    /// </summary>
    ValueTask StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// An AGI script that handles incoming AGI requests.
/// </summary>
public interface IAgiScript
{
    /// <summary>Execute the AGI script logic.</summary>
    /// <remarks>
    /// <c>FastAgiServer</c> calls it on the thread pool, whatever thread started the server, and runs the scripts of
    /// different connections at the same moment: protect the state they share.
    /// </remarks>
    ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Represents an AGI channel for sending AGI commands.
/// </summary>
/// <remarks>
/// <para>
/// Each reply is matched with the command sent before it. <c>AgiChannel</c> runs one command at a time: a caller that sends
/// while another command waits for its reply waits its turn, then reads its own reply. An <see cref="IAgiChannel"/> of your
/// own must do the same.
/// </para>
/// <para>
/// A reply can leave the channel out of step with Asterisk: a <c>200</c> reply whose value in parentheses does not end
/// on its line (Asterisk does not escape a line feed in a value, so <c>a</c> LF <c>b</c> arrives as
/// <c>200 result=1 (a</c> and then <c>b)</c>). The rest of that value is still on the connection, ahead of every later
/// reply. <c>AgiChannel.SendCommandAsync</c>, which reads one line per reply, then throws <c>AgiException</c> instead of
/// returning the cut value, and throws it again, with nothing sent, for every later command on that channel. End the
/// script so the server closes the connection. <see cref="GetVariableAsync"/>, <see cref="GetFullVariableAsync"/>,
/// <see cref="DatabaseGetAsync"/>, <see cref="ReceiveTextAsync"/> and <see cref="SpeechRecognizeAsync"/> read such a reply
/// whole instead: see <see cref="GetVariableAsync"/>. So does <c>AgiChannel.SendCommandAsync</c> given a
/// <c>SpeechRecognizeCommand</c>, a <c>ReceiveTextCommand</c> or a <c>GetDataCommand</c>.
/// </para>
/// <para>
/// The call after a cancelled <see cref="GetDataAsync"/>, whichever method it is, first gets the channel back in step, as
/// that method describes. So, besides what each method lists, that call can throw
/// <c>AgiHangupException</c> when the connection ends meanwhile, or <c>AgiException</c> when Asterisk does not confirm in
/// time, with its own command not sent. Cancelled meanwhile, it may have sent a fence, or two, and nothing else.
/// </para>
/// </remarks>
public interface IAgiChannel
{
    /// <summary>Send ANSWER.</summary>
    ValueTask AnswerAsync(CancellationToken cancellationToken = default);

    /// <summary>Send HANGUP.</summary>
    ValueTask HangupAsync(CancellationToken cancellationToken = default);

    /// <summary>Send GET VARIABLE and return the variable's value, or <see langword="null"/> when it has none.</summary>
    /// <returns>
    /// The value Asterisk holds, whole, a closing parenthesis inside it included. An empty string when the variable is
    /// set to nothing, or when <paramref name="name"/> is a function that ran and found nothing. <see langword="null"/>
    /// when Asterisk reports no value (<c>200 result=0</c>): the variable was never set, or <paramref name="name"/> is
    /// a function that does not exist or failed. A variable whose value is the text <c>0</c> is returned as <c>"0"</c>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <paramref name="name"/> is sent in double quotes, with every <c>\</c> written as <c>\\</c> and every <c>"</c> as
    /// <c>\"</c>, so Asterisk reads the name as given, a space included. Pass the name itself: a quote or backslash escaped
    /// by hand is escaped again.
    /// </para>
    /// <para>
    /// A reply that is not a <c>200</c> success (for example <c>510</c>), or a <c>200</c> that is neither
    /// <c>result=0</c> nor <c>result=1 (…)</c>, is not returned as a value: <c>AgiChannel</c> throws
    /// <c>AgiException</c>, whose message carries the reply line as Asterisk sent it. A <c>511</c> reply is thrown
    /// as <c>AgiHangupException</c>, as for every command.
    /// </para>
    /// <para>
    /// A value can hold line feeds, which Asterisk sends unescaped, so it can arrive over several reply lines, and one
    /// of them can look like the reply to another command. <c>AgiChannel</c> therefore fences every value read: once the
    /// first line of the reply has been read, and before any other caller's command, it sends
    /// <c>GET FULL VARIABLE "N"</c>, where <c>N</c> is 32 hexadecimal characters drawn from a cryptographic random source
    /// for this read alone, and reads every line up to Asterisk's echo of it, <c>200 result=1 (N)</c>. The value is
    /// everything between <c>200 result=1 (</c> and the last <c>)</c> before the echo, its line feeds included, less the
    /// <c>HANGUP</c> notices after its last line. A value cannot forge the echo: <c>N</c> is drawn from a cryptographic
    /// random source, used for this read alone, and sent only after the value's reply line has been read. A read sends
    /// two commands, four for a value read again (below). A <c>HANGUP</c>
    /// notice that arrives after the value's last line is recorded in <c>AgiChannel.HangupNoticeReceived</c>, not
    /// returned. After a valueless <c>200</c> (<c>result=0</c>, <c>result=-1</c>) the echo is read too, and only
    /// <c>HANGUP</c> notices may come before it; any other line throws <c>AgiException</c>, with the channel in step. A
    /// reply that is not a <c>200</c> (for example <c>510</c>, <c>511</c> or a <c>520</c> block) is answered without the
    /// fence. Up to 2.11.x a value holding a line feed was returned cut, and its next line was read as the next
    /// command's reply.
    /// </para>
    /// <para>
    /// Cancelling <paramref name="cancellationToken"/> before the command is handed to the connection sends nothing of it and
    /// leaves the channel in step, except in the call after a cancelled <see cref="GetDataAsync"/>: that call gets the channel
    /// back in step first, so by then it may have sent a fence, or two, and the next call starts again. Cancelling once it has
    /// been handed over, its flush included, or the connection closing or failing before the echo arrives, leaves the channel
    /// out of step: the rest of the reply may still be on the connection, so every later command throws
    /// <c>AgiException</c> with nothing sent, and the script should end. Up to 2.11.x a read cancelled while it waited
    /// for its reply left the channel usable, and the next command read that reply as its own. When the connection
    /// closes or fails (a reset) after the value's last line and a <c>HANGUP</c> notice, <c>AgiHangupException</c> is
    /// thrown, carrying the failure, when there was one, as its inner exception.
    /// </para>
    /// <para>
    /// Known limits, measured on Asterisk 22, 23 and 24:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>GET VARIABLE</c> sends back at most the first 1023 bytes of a value, and nothing in the reply marks the cut:
    /// the line looks complete. The cut counts bytes, so it can fall inside a multi-byte UTF-8 character. When the value
    /// that arrives is exactly 1023 bytes, counted as received with its line feeds, and <paramref name="name"/> is a
    /// plain variable name, <c>AgiChannel</c> reads it again, fenced, with <c>GET FULL VARIABLE "${name}"</c>
    /// (<see cref="GetFullVariableAsync"/>), which returns it whole, and returns that. A function (a name ending in
    /// <c>)</c>) is not read twice, nor is a name holding <c>$</c>, <c>{</c>, <c>}</c>, <c>(</c>, <c>)</c>, <c>:</c>,
    /// <c>,</c>, <c>\</c>, <c>"</c>, <c>[</c>, <c>]</c>, a space or a tab, or a name longer than 8167 bytes in UTF-8,
    /// whose second read would not fit in one command line: their values still come back cut, and the part of a cut
    /// character that arrives reads as U+FFFD, the replacement character. The two reads are not atomic: the variable can
    /// change between them. Up to 2.11.x every value longer than 1023 bytes came back cut.
    /// </description></item>
    /// <item><description>
    /// A reply whose last line before the echo does not end in <c>)</c>, or whose echo arrives inside a line, was cut on
    /// its way: <c>AgiException</c> is thrown, the value is not returned, and the channel stays in step. A cut that falls
    /// right after a <c>)</c> cannot be told from a whole reply, and the text before it is returned.
    /// </description></item>
    /// <item><description>
    /// A first reply line that never ends is waited for until <paramref name="cancellationToken"/> is cancelled.
    /// </description></item>
    /// <item><description>
    /// The whole reply is held in memory until the echo arrives: a value of many megabytes, which a hostile dialplan or
    /// peer can send, is buffered whole before the fence ends the read. Nothing bounds its size.
    /// </description></item>
    /// <item><description>
    /// One CR right before the line feed that ends the reply's last line (the line that ends in the value's closing
    /// parenthesis), or the echo's line, is read as part of the line ending and dropped. Every other CR is returned, a CR before a line feed inside the value included (CR LF inside a
    /// value comes back as CR LF).
    /// </description></item>
    /// <item><description>
    /// <c>AgiChannel.SendCommandAsync</c> sends no fence for a value command: a <c>GET VARIABLE</c> sent through it, as
    /// text or as a command object, reads one line, with the limits described there.
    /// </description></item>
    /// </list>
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="name"/> contains a line break (CR or LF), which would split the command into
    /// several on the wire. Nothing is sent.
    /// Also thrown, before anything is sent, when the command holds a NUL character or its line (UTF-8, with the
    /// line feed) is longer than 8191 bytes, the longest line Asterisk reads as one command. Only the first command can
    /// throw it: <c>AgiChannel</c> sends the second read only for a name short enough that its line fits.
    /// </exception>
    ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Send GET FULL VARIABLE: have Asterisk expand <paramref name="expression"/> on this channel, or on the channel
    /// <paramref name="channel"/> names, and return the result whole.
    /// </summary>
    /// <param name="expression">
    /// Dialplan text Asterisk expands as it would in the dialplan, sent in double quotes with every <c>\</c> written as
    /// <c>\\</c> and every <c>"</c> as <c>\"</c>: write <c>${NAME}</c> to read a variable, <c>${FUNC(args)}</c> to run a
    /// function. Text outside <c>${…}</c> comes back as it is, so <c>NAME</c> alone returns the text <c>NAME</c>. Spaces and
    /// commas are part of the expression.
    /// </param>
    /// <param name="channel">
    /// The channel to read on, by its name or its uniqueid; <see langword="null"/> reads this channel.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the read. A cancel that lands once the command has been handed to the connection leaves the channel out of
    /// step, as <see cref="GetVariableAsync"/> describes.
    /// </param>
    /// <returns>
    /// The expanded text, whole: measured on Asterisk 22, 23 and 24 up to 65536 bytes, a closing parenthesis inside it
    /// included. An empty string when the expansion is empty, which it is both for a variable never set and for one set
    /// to nothing, and for a function that ran and found nothing: this read cannot tell those apart.
    /// <see cref="GetVariableAsync"/> can: it returns <see langword="null"/> for a variable with no value.
    /// </returns>
    /// <remarks>
    /// <para>
    /// When <paramref name="channel"/> is given and Asterisk replies <c>200 result=0</c>, <c>AgiChannel</c> throws
    /// <c>AgiChannelNotFoundException</c>, an <c>AgiException</c>. That reading is near-certain, not certain: Asterisk
    /// sends <c>result=0</c> when it has no channel by that name or uniqueid, and also when it cannot allocate the buffer
    /// for the expansion. Any other reply that is not
    /// <c>200 result=1 (…)</c> throws <c>AgiException</c>, whose message carries the reply line; a <c>511</c> reply throws
    /// <c>AgiHangupException</c>, as for every command.
    /// </para>
    /// <para>
    /// Nothing is cut, so a line feed anywhere in the value, at any length, splits the reply across lines. The read is
    /// fenced, as <see cref="GetVariableAsync"/> describes, so the value comes back whole, line feeds included, with the
    /// same handling of a <c>HANGUP</c> notice, a cut reply, a cancellation and a closed connection. When
    /// Asterisk replies <c>200 result=0</c> for a named channel, the echo is read before
    /// <c>AgiChannelNotFoundException</c> is thrown, so the channel stays in step.
    /// </para>
    /// <para>
    /// The default implementation throws <see cref="NotSupportedException"/> naming this method and sends nothing; the
    /// SDK's <c>AgiChannel</c> implements it. It is a default member so an implementation that does not declare it still
    /// compiles.
    /// </para>
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="channel"/> is empty or only white space, which names no channel: nothing is sent. Also thrown,
    /// before anything is sent, when <paramref name="expression"/> or <paramref name="channel"/> contains a line break
    /// (CR or LF) or a NUL character, or the command line (UTF-8, with the line feed, measured after quoting and
    /// escaping) is longer than 8191 bytes, the longest line Asterisk reads as one command.
    /// </exception>
    /// <exception cref="System.ArgumentNullException"><paramref name="expression"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The implementation does not override this default member.</exception>
    ValueTask<string> GetFullVariableAsync(
        string expression, string? channel = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            "GetFullVariableAsync is not implemented by this IAgiChannel; the SDK's AgiChannel implements it.");

    /// <summary>Send SET VARIABLE and check that Asterisk accepted the write.</summary>
    /// <remarks>
    /// <para>
    /// <paramref name="name"/> and <paramref name="value"/> are each sent in double quotes, with every <c>\</c> written
    /// as <c>\\</c> and every <c>"</c> as <c>\"</c>, so Asterisk reads <paramref name="value"/> as given and
    /// <paramref name="name"/> as given, spaces and an empty value included. Pass the text itself: a quote or
    /// backslash escaped by hand is escaped again, so the escape becomes part of the text.
    /// </para>
    /// <para>
    /// Asterisk answers a write it accepted <c>200 result=1</c>. Any other reply (for example the <c>520</c>
    /// usage-error block) is not taken as accepted: <c>AgiChannel</c> throws <c>AgiException</c>, whose
    /// message carries the reply as Asterisk sent it. A <c>511</c> reply is thrown as <c>AgiHangupException</c>, as for
    /// every command. Accepted is not the same as written: a write to a dialplan function (for example
    /// <c>CDR(x)</c> or <c>CHANNEL(...)</c>) can fail and still be answered <c>200 result=1</c>.
    /// </para>
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="name"/> or <paramref name="value"/> contains a line break (CR or LF), which
    /// would split the command into several on the wire. Nothing is sent.
    /// Also thrown, before anything is sent, when the command holds a NUL character or its line (UTF-8, with the
    /// line feed) is longer than 8191 bytes, the longest line Asterisk reads as one command. The line is measured
    /// as sent, quoted and escaped: each <c>\</c> and <c>"</c> in <paramref name="name"/> or <paramref name="value"/>
    /// takes two bytes.
    /// </exception>
    ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default);

    /// <summary>Send STREAM FILE and return the digit that stopped playback, or <c>'\0'</c> when none did.</summary>
    /// <remarks>
    /// Asterisk replies <c>200 result=0</c> when the file played to its end with no key pressed, and the key's character
    /// code when one of <paramref name="escapeDigits"/> stopped it, so <c>'0'</c> means the caller pressed 0 and
    /// <c>'\0'</c> means no key. <c>'\0'</c> is also returned for <c>result=-1</c>, which Asterisk sends when the file
    /// cannot be opened or the channel went away; to tell those apart, send the command through
    /// <c>AgiChannel.SendCommandAsync</c> and read <c>AgiReply.ResultAsInt</c>. A <c>511</c> reply throws
    /// <c>AgiHangupException</c>, as for every command. Up to 2.11.x no key returned <c>'0'</c>.
    /// <para>
    /// <paramref name="file"/> and <paramref name="escapeDigits"/> are each sent in double quotes, with every <c>\</c>
    /// written as <c>\\</c> and every <c>"</c> as <c>\"</c>, so Asterisk opens the file named as given, a space or a quote
    /// included. Pass the name itself, without quotes or escapes of your own.
    /// </para>
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="file"/> or <paramref name="escapeDigits"/> contains a line break (CR or LF),
    /// which would split the command into several on the wire. Nothing is sent.
    /// Also thrown, before anything is sent, when the command holds a NUL character or its line (UTF-8, with the
    /// line feed) is longer than 8191 bytes, the longest line Asterisk reads as one command.
    /// </exception>
    ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default);

    /// <summary>
    /// Send GET DATA: play <paramref name="file"/>, read the keys the caller types, and return them with whether the
    /// read ended on its timeout.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="file"/> is sent in double quotes, with every <c>\</c> written as <c>\\</c> and every <c>"</c> as
    /// <c>\"</c>, so Asterisk plays the file named as given, a space or a quote included. Pass the name itself, without
    /// quotes or escapes of your own.
    /// </para>
    /// <para>
    /// <paramref name="timeout"/> (milliseconds) is sent when positive. <paramref name="maxDigits"/> is sent when
    /// positive, with a timeout of <c>0</c> when <paramref name="timeout"/> is not positive: Asterisk stops at the maximum
    /// then too. With neither, the command is <c>GET DATA "file"</c>.
    /// </para>
    /// <para>
    /// The result tells the three endings apart (<see cref="AgiDigitsResult"/>): the timeout ran out, with or without
    /// digits (<see cref="AgiDigitsResult.TimedOut"/> is <see langword="true"/>); the maximum was reached; or <c>#</c> was
    /// pressed, which is not returned, so <c>#</c> alone reads as no digits and no timeout. Asterisk replies
    /// <c>200 result=-1</c> when it cannot play the file and when the channel hangs up during the read (its
    /// <c>HANGUP</c> notice follows): that reply carries no digits, and <c>AgiChannel</c> throws <c>AgiException</c>.
    /// Up to 2.11.x this method returned <c>ValueTask&lt;string&gt;</c>, the text after <c>result=</c>, so a timeout read
    /// like typed digits and an error read as <c>"-1"</c>.
    /// </para>
    /// <para>
    /// Asterisk sends the digits back unescaped, so a line feed among them splits the reply. <c>AgiChannel</c> fences the
    /// read, as <see cref="GetVariableAsync"/> describes: it sends <c>GET DATA</c> and, once its reply line has been read,
    /// <c>GET FULL VARIABLE "N"</c>, and reads up to the echo. A <c>HANGUP</c> notice between the two is recorded; any other
    /// text there means the reply was split, and <c>AgiException</c> is thrown with the channel in step. A reply that is
    /// not a <c>200</c> is answered without the fence. Up to 2.11.x a read sent one command, and the rest of a split reply
    /// was read as the next command's reply.
    /// </para>
    /// <para>
    /// Cancelling <paramref name="cancellationToken"/> before the command is handed to the connection sends nothing of it.
    /// After that the read throws at once and nothing tells Asterisk to stop: its <c>GET DATA</c>, the prompt and the wait
    /// for keys, goes on until the next command arrives or the read ends by itself. So the next call on the channel that
    /// sends a command, whatever it is, first sends a fence of its own, drops every line up to its echo, and only then
    /// sends its command. It waits up to 250 milliseconds for the echo and then, with a second fence, up to 5 seconds; if
    /// it has not read the echo by then, that call and every later one throw <c>AgiException</c> and their commands are not
    /// sent. If the connection closes or fails instead, that call throws <c>AgiHangupException</c> and every later one
    /// <c>AgiException</c>. That call's own token ends its wait sooner, and the call after it starts again.
    /// </para>
    /// <para>
    /// The keys the caller typed before the cancel are lost. A later read may return those typed after it, which was not
    /// measured. To bound the wait and keep the keys, use <paramref name="timeout"/> instead. This holds for FastAGI, where
    /// it was measured, on Asterisk 22.12.0, 23.6.0 and 24.0.0, that a command arriving during the read ends it with no
    /// reply and loses its keys. The echo always came in time there, so the <c>AgiException</c> after 5 seconds is covered
    /// by unit tests only. Nothing is promised for a channel over another transport. Up to 2.11.x the next command was sent
    /// at once, and could read as its own the reply of a read that had just ended.
    /// </para>
    /// <para>
    /// The connection closing or failing during the read itself, before the echo arrives, leaves the channel out of step, as
    /// for <see cref="GetVariableAsync"/>: every later command throws <c>AgiException</c> with nothing sent.
    /// </para>
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="file"/> contains a line break (CR or LF), which would split the command into
    /// several on the wire. Nothing is sent.
    /// Also thrown, before anything is sent, when the command holds a NUL character or its line (UTF-8, with the
    /// line feed) is longer than 8191 bytes, the longest line Asterisk reads as one command.
    /// </exception>
    ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// Send RECEIVE TEXT: wait for a text on the channel and return it whole, or <see langword="null"/> when none came.
    /// </summary>
    /// <param name="timeout">
    /// How long Asterisk is told to wait, sent in whole milliseconds, the command's unit, rounded up: 1.5 ms sends
    /// <c>2</c>. <see cref="TimeSpan.Zero"/> sends <c>0</c>, with which Asterisk does not wait: it replies that no text came
    /// at once. The value sent is all that is promised: Asterisk ends the wait, and no minimum elapsed wait is promised.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the read. A cancel that lands once the command has been handed to the connection leaves the channel out of
    /// step, as <see cref="GetVariableAsync"/> describes; to bound the wait and go on, use <paramref name="timeout"/>.
    /// </param>
    /// <returns>
    /// The text, its line feeds and carriage returns kept: everything between <c>200 result=1 (</c> and the last <c>)</c>
    /// of the reply. An empty string for an empty text. <see langword="null"/> when Asterisk replied
    /// <c>200 result=-1</c>, which it sends both when the timeout ran out and when the channel hung up; after a hang-up
    /// <see cref="HangupNoticeReceived"/> is <see langword="true"/>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Asterisk sends the text back unescaped, so a line feed in it splits the reply. <c>AgiChannel</c> fences the read, as
    /// <see cref="GetVariableAsync"/> describes: it sends <c>RECEIVE TEXT</c>, then <c>GET FULL VARIABLE "N"</c>, and reads
    /// up to the echo, with the same handling of a <c>HANGUP</c> notice, a cut reply, a cancellation and a closed
    /// connection. A reply that is not a <c>200</c> is answered without the fence and throws <c>AgiException</c>
    /// (<c>AgiHangupException</c> for a <c>511</c>), and so does a <c>200</c> of another form. The exceptions name the
    /// command and the reason, not the text.
    /// </para>
    /// <para>
    /// Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0 over PJSIP, a SIP <c>MESSAGE</c> that reached the channel during the
    /// wait was not returned: the reply was <c>200 result=-1</c>.
    /// </para>
    /// <para>
    /// The default implementation throws <see cref="NotSupportedException"/> naming this method and sends nothing; the
    /// SDK's <c>AgiChannel</c> implements it. It is a default member so an implementation that does not declare it still
    /// compiles.
    /// </para>
    /// </remarks>
    /// <exception cref="System.ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative, or longer than <see cref="int.MaxValue"/> milliseconds. Nothing is sent.
    /// </exception>
    /// <exception cref="NotSupportedException">The implementation does not override this default member.</exception>
    ValueTask<string?> ReceiveTextAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            "ReceiveTextAsync is not implemented by this IAgiChannel; the SDK's AgiChannel implements it.");

    /// <summary>
    /// Send SPEECH RECOGNIZE: play <paramref name="prompt"/>, listen for speech or a key, and return how the read ended
    /// with the text of Asterisk's reply, whole.
    /// </summary>
    /// <param name="prompt">
    /// The sound file to play, sent in double quotes with every <c>\</c> written as <c>\\</c> and every <c>"</c> as
    /// <c>\"</c>. Pass the name itself, without quotes or escapes of your own.
    /// </param>
    /// <param name="timeout">
    /// <para>
    /// How long Asterisk is told to wait, sent in whole seconds, the command's unit, rounded up: 2.5 s sends <c>3</c>.
    /// <see cref="TimeSpan.Zero"/> sends <c>0</c>, with which Asterisk waits with no time limit. The value sent is all that
    /// is promised: Asterisk ends the wait, and no minimum elapsed wait is promised.
    /// </para>
    /// <para>
    /// The time-out reply can come up to about a second before or after the whole-second value sent, counted from the
    /// prompt's end. That is on top of the rounding: the value sent, not the <see cref="TimeSpan"/> given, is what the
    /// second is counted from. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0, a sent value of <c>4</c> ended between
    /// about 3.7 and 4.7 seconds after the prompt's nominal end. The early side follows from Asterisk counting whole
    /// seconds of the clock; the late side was measured, not explained.
    /// </para>
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the read. A cancel that lands once the command has been handed to the connection leaves the channel out of
    /// step, as <see cref="GetVariableAsync"/> describes; to bound the wait and go on, use <paramref name="timeout"/>.
    /// </param>
    /// <returns>
    /// The outcome (<see cref="AgiSpeechResult.Outcome"/>) and the text that follows it in the reply
    /// (<see cref="AgiSpeechResult.Fields"/>), line feeds kept and not split into fields. With no <c>SPEECH CREATE</c>
    /// before the read the outcome is <see cref="AgiSpeechOutcome.NotAttempted"/>, not an exception.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Asterisk sends the engine's text and grammar back unescaped, so a line feed in them splits the reply.
    /// <c>AgiChannel</c> fences the read, as <see cref="GetVariableAsync"/> describes: it sends <c>SPEECH RECOGNIZE</c>,
    /// then <c>GET FULL VARIABLE "N"</c>, and reads up to the echo. For <see cref="AgiSpeechOutcome.Speech"/> every line
    /// before the echo is part of <see cref="AgiSpeechResult.Fields"/>; the other outcomes are one line, and any other line
    /// after it throws <c>AgiException</c>, with the channel in step, as an echo that arrives inside a line does.
    /// A cancellation and a closed connection are handled as in <see cref="GetVariableAsync"/>.
    /// </para>
    /// <para>
    /// A line that is exactly <c>HANGUP</c>, right before the echo, is read as Asterisk's notice that the channel hung up: it
    /// is recorded in <see cref="HangupNoticeReceived"/> and is not in <see cref="AgiSpeechResult.Fields"/>. That is so also
    /// when the engine wrote it, as the last line of a grammar: on the connection the two are the same bytes.
    /// </para>
    /// <para>
    /// A reply that is not a <c>200</c> is answered without the fence and throws <c>AgiException</c>
    /// (<c>AgiHangupException</c> for a <c>511</c>), and so does a <c>200</c> in none of the command's forms. The exceptions
    /// name the command and the reason, not the reply.
    /// </para>
    /// <para>
    /// The command's offset argument is not sent. <c>SpeechRecognizeCommand.Offset</c>, through
    /// <c>AgiChannel.SendCommandAsync</c>, sends it, with the same fence.
    /// </para>
    /// <para>
    /// The default implementation throws <see cref="NotSupportedException"/> naming this method and sends nothing; the
    /// SDK's <c>AgiChannel</c> implements it. It is a default member so an implementation that does not declare it still
    /// compiles.
    /// </para>
    /// </remarks>
    /// <exception cref="System.ArgumentNullException"><paramref name="prompt"/> is <see langword="null"/>. Nothing is sent.</exception>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="prompt"/> contains a line break (CR or LF) or a NUL character, or the command line (UTF-8, with the
    /// line feed, measured after quoting and escaping) is longer than 8191 bytes. Nothing is sent.
    /// </exception>
    /// <exception cref="System.ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative, or longer than <see cref="int.MaxValue"/> seconds. Nothing is sent.
    /// </exception>
    /// <exception cref="NotSupportedException">The implementation does not override this default member.</exception>
    ValueTask<AgiSpeechResult> SpeechRecognizeAsync(string prompt, TimeSpan timeout, CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            "SpeechRecognizeAsync is not implemented by this IAgiChannel; the SDK's AgiChannel implements it.");

    /// <summary>
    /// Send DATABASE GET and return the value stored under <paramref name="family"/> and <paramref name="key"/> in
    /// Asterisk's database, or <see langword="null"/> when there is none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="family"/> and <paramref name="key"/> are each sent in double quotes, with every <c>\</c> written as
    /// <c>\\</c> and every <c>"</c> as <c>\"</c>. Asterisk replies <c>200 result=0</c> for a key that does not exist
    /// (<see langword="null"/>) and <c>200 result=1 (value)</c> otherwise. The value is read up to the reply line's last
    /// closing parenthesis, because Asterisk sends it unescaped (<c>a)b</c> arrives as <c>200 result=1 (a)b)</c>), so an
    /// empty value reads <c>""</c> and a value holding <c>)</c> reads whole. A 4096-byte value was measured arriving
    /// whole, on Asterisk 22.12.0, 23.6.0 and 24.0.0. The read is fenced, as <see cref="GetVariableAsync"/> describes, so
    /// a value that holds line feeds comes back whole, with the same handling of a <c>HANGUP</c> notice, a cut reply, a
    /// cancellation and a closed connection; for a key that does not exist the echo is read before
    /// <see langword="null"/> is returned.
    /// </para>
    /// <para>
    /// The default implementation throws <see cref="NotSupportedException"/> naming this method and sends nothing; the
    /// SDK's <c>AgiChannel</c> implements it. It is a default member so an implementation that does not declare it still
    /// compiles.
    /// </para>
    /// </remarks>
    /// <exception cref="System.ArgumentNullException"><paramref name="family"/> or <paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="family"/> or <paramref name="key"/> contains a line break (CR or LF) or a NUL character, or the
    /// command line (UTF-8, with the line feed, measured after quoting and escaping) is longer than 8191 bytes. Nothing is
    /// sent.
    /// </exception>
    /// <exception cref="NotSupportedException">The implementation does not override this default member.</exception>
    ValueTask<string?> DatabaseGetAsync(string family, string key, CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            "DatabaseGetAsync is not implemented by this IAgiChannel; the SDK's AgiChannel implements it.");

    /// <summary>Send EXEC to run a dialplan application, and return the value the application returned.</summary>
    /// <remarks>
    /// The application receives <paramref name="args"/> as given, as one argument string, and reads the commas, quotes
    /// and backslashes in it by its own rule, as it would read <c>Application(args)</c> in the dialplan: pass the
    /// argument string as written there, without quoting or escaping it by hand. <c>AgiChannel</c> sends
    /// <c>EXEC "application" "args"</c>, each part in double quotes with every <c>\</c> written as <c>\\</c> and every
    /// <c>"</c> as <c>\"</c>, and leaves out an empty <paramref name="args"/>. An application name that is empty or
    /// holds a space names no application: nothing runs. Unlike the dialplan, <c>EXEC</c> does not substitute
    /// <c>${...}</c>: the application receives it as text. Read the value first, for example with
    /// <see cref="GetVariableAsync"/>, and pass the value.
    /// </remarks>
    /// <returns>
    /// The integer of Asterisk's <c>200 result=</c> reply, which is the application's own return value:
    /// <list type="bullet">
    /// <item><description>
    /// <c>0</c> means only that the application ran and asked the dialplan to go on. It does not mean the application
    /// did what was asked: a <c>Dial</c> that reaches no one returns <c>0</c>, and its outcome is in the
    /// <c>DIALSTATUS</c> channel variable (<c>Queue</c> sets <c>QUEUESTATUS</c>, and so on).
    /// </description></item>
    /// <item><description>
    /// <c>-1</c> means the application asked the dialplan to stop. It does not by itself mean the channel hung up:
    /// <c>Dial</c> (without its <c>g</c> option) and <c>Queue</c> return <c>-1</c> when the party who answered hangs up
    /// first, with the caller still up (<c>DIALSTATUS</c> is then <c>ANSWER</c>). When the channel itself hung up while the application ran (the
    /// application, as <c>Hangup</c> does, the far end, or an AMI <c>Hangup</c>), Asterisk sends its <c>HANGUP</c>
    /// notice after the reply, and <see cref="HangupNoticeReceived"/> reports it once the first reply that follows the
    /// notice has been read.
    /// </description></item>
    /// </list>
    /// An application that does not exist is not returned: Asterisk replies <c>-2</c> and runs nothing, and the
    /// implementation throws instead (<c>AgiChannel</c> throws <c>AgiApplicationNotFoundException</c>, an
    /// <c>AgiException</c>). <c>-1</c> is never reported as a missing application.
    /// </returns>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="application"/> or <paramref name="args"/> contains a line break (CR or LF),
    /// which would split the command into several on the wire. Nothing is sent.
    /// Also thrown, before anything is sent, when the command holds a NUL character or its line (UTF-8, with the
    /// line feed, measured after quoting and escaping) is longer than 8191 bytes, the longest line Asterisk reads as
    /// one command.
    /// </exception>
    ValueTask<int> ExecAsync(string application, string args = "", CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether Asterisk has sent its <c>HANGUP</c> notice on this AGI session: a line it sends on its own when the
    /// channel hangs up, which answers no command.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The notice is read while a reply is awaited, so this turns <see langword="true"/> when the first reply that
    /// follows the notice is read, not when Asterisk sends it. After a hangup inside <c>EXEC</c> the notice follows the
    /// <c>-1</c> reply, and a command sent at once after that reply can go out before the notice arrives: the notice
    /// then comes ahead of that command's reply, and this turns <see langword="true"/> when that reply is read. Asterisk
    /// still answers a <c>GET VARIABLE</c> sent then with the variable's value, so a status read after the reply works.
    /// </para>
    /// <para>
    /// Asterisk goes on answering commands after the notice: <c>GET VARIABLE</c> returns the variable's value and
    /// <c>EXEC</c> runs its application, while a command that needs a live channel (for example <c>CHANNEL STATUS</c>
    /// or <c>STREAM FILE</c>) is refused with status <c>511</c>, which <c>AgiChannel</c> throws as
    /// <c>AgiHangupException</c>.
    /// </para>
    /// <para>
    /// This also turns <see langword="true"/> when a <c>511</c> is dropped by the call after a cancelled
    /// <see cref="GetDataAsync"/>: that refusal answers the cancelled read, so it is not thrown, and it says the same.
    /// </para>
    /// <para>
    /// The default implementation returns <see langword="false"/>, for an implementation that does not read the
    /// notice.
    /// </para>
    /// </remarks>
    bool HangupNoticeReceived => false;
}

/// <summary>
/// Represents an incoming AGI request from Asterisk.
/// </summary>
public interface IAgiRequest
{
    string? Script { get; }
    string? Channel { get; }
    string? UniqueId { get; }
    string? CallerId { get; }
    string? CallerIdName { get; }
    string? Context { get; }
    string? Extension { get; }
    int Priority { get; }
    string? Language { get; }
    bool IsNetwork { get; }
}
