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

    /// <summary>Start accepting AGI connections.</summary>
    /// <param name="cancellationToken">
    /// Bounds only the start. Cancelling it after the start returned does not stop the server and does not
    /// end a script it is serving; call <see cref="StopAsync"/> or dispose the server for that.
    /// </param>
    ValueTask StartAsync(CancellationToken cancellationToken = default);

    /// <summary>Stop accepting connections and shutdown gracefully.</summary>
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
/// reply. <c>AgiChannel</c> then throws <c>AgiException</c> instead of returning the cut value, and throws it again,
/// with nothing sent, for every later command on that channel. End the script so the server closes the connection.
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
    /// Known limits, measured on Asterisk 22, 23 and 24:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>GET VARIABLE</c> sends back at most the first 1023 bytes of a value, and nothing in the reply marks the cut:
    /// the line looks complete. The cut counts bytes, so it can fall inside a multi-byte UTF-8 character. When the value
    /// that arrives is exactly 1023 bytes and <paramref name="name"/> is a plain variable name, <c>AgiChannel</c> first
    /// asks Asterisk how many line-feed-separated fields the whole value has, marked with a leading <c>=</c> (one more
    /// command). Only when the answer is exactly <c>=1</c>, a value with no line feed, does it read the value again with
    /// <c>GET FULL VARIABLE</c>
    /// (<see cref="GetFullVariableAsync"/>), which returns it whole, and return that: a long read costs three commands.
    /// On any other answer it returns the 1023 bytes, as up to 2.11.x, and logs one warning that names the variable and
    /// carries none of its value. A function (a name ending in <c>)</c>) is not read twice, nor is a name holding
    /// <c>$</c>, <c>{</c>, <c>}</c>, <c>(</c>, <c>)</c>, <c>:</c>, <c>,</c>, <c>\</c>, <c>"</c>, <c>[</c>, <c>]</c>, a space
    /// or a tab, or a name longer than 8122 bytes in UTF-8, whose count would not fit in one command line: their values
    /// still come back cut, and the part of a cut character that arrives reads as U+FFFD, the replacement character. The
    /// commands are not atomic: a line feed written into the value between the count and the second read reaches the
    /// second read, which then follows the line-feed limit of <see cref="GetFullVariableAsync"/>. The count needs
    /// Asterisk's <c>func_strings</c> and <c>func_uri</c> modules; without either loaded, Asterisk 22, 23 and 24 were
    /// measured answering with no marked count (<c>(=)</c> without <c>func_strings</c>, <c>(1)</c> or <c>(0)</c> without
    /// <c>func_uri</c>), and the value comes back cut, in step. Up to 2.11.x every value longer than 1023 bytes came back
    /// cut.
    /// </description></item>
    /// <item><description>
    /// A value that contains a line feed arrives split across reply lines, which this method does not reassemble. When
    /// the first line does not close the value (<c>a</c> LF <c>b</c> arrives as <c>200 result=1 (a</c> and <c>b)</c>),
    /// <c>AgiChannel</c> throws <c>AgiException</c> and the channel refuses every later command: it is out of step, and
    /// the script must end so the connection closes.
    /// </description></item>
    /// <item><description>
    /// When the text before the line feed contains a <c>)</c>, the first line looks complete and cannot be told from a
    /// whole reply: the text up to that line's last <c>)</c> is returned, the rest of the line is dropped, and the text
    /// after the line feed is read as the next command's reply (<c>a)</c> LF <c>b</c> returns <c>a</c>, and <c>b)</c>
    /// is the next command's reply; <c>a)x</c> LF <c>b</c> also returns <c>a</c>). A value can even hold a line that is
    /// itself a well-formed reply (<c>a)</c> LF <c>200 result=1 (x</c> arrives as <c>200 result=1 (a)</c> and
    /// <c>200 result=1 (x)</c>), so a value someone else can set can forge the reply to the next command. Do not read
    /// over AGI a value that may hold a line feed; remove or encode line breaks where the value is set (for example
    /// with the dialplan function <c>URIENCODE</c>).
    /// </description></item>
    /// <item><description>
    /// Each reply line is read without the CR characters that end it, so a CR right before a line feed in the value
    /// (CR LF arrives as <c>200 result=1 (a</c> CR, then <c>b)</c>) is not in the reply line the exception carries. A CR
    /// elsewhere in the value is returned.
    /// </description></item>
    /// </list>
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="name"/> contains a line break (CR or LF), which would split the command into
    /// several on the wire. Nothing is sent.
    /// Also thrown, before anything is sent, when the command holds a NUL character or its line (UTF-8, with the
    /// line feed) is longer than 8191 bytes, the longest line Asterisk reads as one command. Only the first command can
    /// throw it: <c>AgiChannel</c> sends the count and the second read only for a name short enough that their lines fit.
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
    /// <param name="cancellationToken">Cancels the wait, as for every command.</param>
    /// <returns>
    /// The expanded text, whole: measured on Asterisk 22, 23 and 24 up to 65536 bytes, a closing parenthesis inside it
    /// included. An empty string when the expansion is empty, which it is both for a variable never set and for one set
    /// to nothing, and for a function that ran and found nothing: this read cannot tell those apart.
    /// <see cref="GetVariableAsync"/> can: it returns <see langword="null"/> for a variable with no value.
    /// </returns>
    /// <remarks>
    /// <para>
    /// When <paramref name="channel"/> names a channel Asterisk does not have, it replies <c>200 result=0</c>, and
    /// <c>AgiChannel</c> throws <c>AgiChannelNotFoundException</c>, an <c>AgiException</c>. Any other reply that is not
    /// <c>200 result=1 (…)</c> throws <c>AgiException</c>, whose message carries the reply line; a <c>511</c> reply throws
    /// <c>AgiHangupException</c>, as for every command.
    /// </para>
    /// <para>
    /// Nothing is cut, so a line feed anywhere in the value, at any length, splits the reply across lines, which this
    /// method does not reassemble, with the limits of <see cref="GetVariableAsync"/>: when the first line does not
    /// close the value, <c>AgiChannel</c> throws <c>AgiException</c> and the channel refuses every later command; when
    /// the text before the line feed contains a <c>)</c>, the text up to that line's last <c>)</c> is returned with no
    /// error, the rest of the line is dropped, and the text after the line feed is read as the next command's reply. Do
    /// not read a value that may hold a line feed with this method; to check first,
    /// <c>${URIDECODE(%3D)}${FIELDQTY(NAME,${URIDECODE(%0A)})}</c> reads <c>=1</c> for a set variable with no line
    /// feed. Without the <c>func_uri</c> module its answer carries no <c>=</c> (measured: <c>1</c> for any value that
    /// is not empty), so only <c>=1</c> means no line feed.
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
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="file"/> contains a line break (CR or LF), which would split the command into
    /// several on the wire. Nothing is sent.
    /// Also thrown, before anything is sent, when the command holds a NUL character or its line (UTF-8, with the
    /// line feed) is longer than 8191 bytes, the longest line Asterisk reads as one command.
    /// </exception>
    ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default);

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
    /// whole, on Asterisk 22.12.0, 23.6.0 and 24.0.0. A value that holds a line feed is not reassembled, with the
    /// limits of <see cref="GetVariableAsync"/>: the channel goes out of step when the reply line holds no <c>)</c>
    /// after the opening one, and otherwise the text up to that line's last <c>)</c> is returned, the rest of the line
    /// is dropped, and the text after the line feed is read as the next command's reply.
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
