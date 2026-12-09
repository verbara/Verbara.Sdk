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
    ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Represents an AGI channel for sending AGI commands.
/// </summary>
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
    /// <exception cref="System.ArgumentException">
    /// <paramref name="name"/> contains a line break (CR or LF), which would split the command into
    /// several on the wire. Nothing is sent.
    /// </exception>
    ValueTask<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Send SET VARIABLE.</summary>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="name"/> or <paramref name="value"/> contains a line break (CR or LF), which
    /// would split the command into several on the wire. Nothing is sent.
    /// </exception>
    ValueTask SetVariableAsync(string name, string value, CancellationToken cancellationToken = default);

    /// <summary>Send STREAM FILE and return the digit that stopped playback, if any.</summary>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="file"/> or <paramref name="escapeDigits"/> contains a line break (CR or LF),
    /// which would split the command into several on the wire. Nothing is sent.
    /// </exception>
    ValueTask<char> StreamFileAsync(string file, string escapeDigits = "", CancellationToken cancellationToken = default);

    /// <summary>Send GET DATA and return the digits received.</summary>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="file"/> contains a line break (CR or LF), which would split the command into
    /// several on the wire. Nothing is sent.
    /// </exception>
    ValueTask<string> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default);

    /// <summary>Send EXEC to run a dialplan application, and return the value the application returned.</summary>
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
