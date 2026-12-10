namespace Verbara.Sdk.Agi.Commands;

/// <summary>AGI command: <c>SET VARIABLE "variablename" "value"</c>.</summary>
/// <remarks>
/// <para>
/// <see cref="Variable"/> and <see cref="Value"/> are each sent in double quotes, with every <c>\</c> written as
/// <c>\\</c> and every <c>"</c> as <c>\"</c>, so Asterisk reads the name and the value as given; a
/// <see langword="null"/> one is sent as <c>""</c>. Pass the text itself: a quote or backslash escaped by hand is
/// escaped again, so the escape becomes part of the text.
/// </para>
/// <para>
/// The reply is the caller's to read: <c>200 result=1</c> means Asterisk accepted the write. A write to a dialplan
/// function (for example <c>CDR(x)</c> or <c>CHANNEL(...)</c>) can fail and still be answered <c>200 result=1</c>.
/// Through
/// <see cref="Server.AgiChannel.SendCommandAsync(AgiCommandBase, CancellationToken)"/> a name or value with a line break
/// (CR or LF) or a NUL throws <see cref="ArgumentException"/> and nothing is sent, as does a command line longer than
/// 8191 bytes with its line feed, measured as sent: each <c>\</c> and <c>"</c> counts twice once escaped.
/// </para>
/// </remarks>
public sealed class SetVariableCommand : AgiCommandBase
{
    public string? Variable { get; set; }
    public string? Value { get; set; }

    public override string BuildCommand() => $"SET VARIABLE {AgiArgument.Quote(Variable)} {AgiArgument.Quote(Value)}";
}
