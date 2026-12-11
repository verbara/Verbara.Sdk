namespace Verbara.Sdk.Agi.Commands;

/// <summary>
/// Base class for all AGI commands.
/// </summary>
/// <remarks>
/// <para>
/// Every text argument of a command (each <see langword="string"/> property) is sent as one AGI argument: wrapped in
/// double quotes, with every <c>\</c> written as <c>\\</c> and every <c>"</c> as <c>\"</c>, so Asterisk reads the text
/// as given, spaces included. A required text left <see langword="null"/> is sent as <c>""</c>; an optional one left
/// <see langword="null"/> is left out. Numbers and fixed keywords are sent as they are. Pass the text itself: a quote
/// or backslash escaped by hand is escaped again, so the escape becomes part of the text, and each argument goes in its
/// own property.
/// </para>
/// <para>
/// The commands that run a dialplan application (<see cref="ExecCommand"/>, <see cref="DialCommand"/>,
/// <see cref="QueueCommand"/>, <see cref="BridgeCommand"/>, <see cref="ConfbridgeCommand"/>) send the application and
/// their whole argument string (their properties joined with commas) the same way, each as one argument, so the
/// application receives the argument string as given. The application reads the commas, quotes and backslashes in it
/// by its own rule, as it would read <c>Application(arguments)</c> in the dialplan; the commands do not escape them for
/// it. Each property is put into that string as given, so a comma, quote or backslash in a property is read by the
/// application as its own syntax. Unlike the dialplan, <c>EXEC</c> does not substitute <c>${...}</c>: the application
/// receives it as text. <see cref="AgiCommand"/> sends its command and argument string as given.
/// </para>
/// </remarks>
public abstract class AgiCommandBase
{
    /// <summary>Build the AGI command string to send to Asterisk.</summary>
    public abstract string BuildCommand();
}
