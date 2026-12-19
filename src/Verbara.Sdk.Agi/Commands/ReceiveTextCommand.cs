using System.Globalization;

namespace Verbara.Sdk.Agi.Commands;

/// <summary>AGI command: RECEIVE TEXT timeout</summary>
/// <remarks>
/// <para>
/// Asterisk replies <c>200 result=1 (text)</c> when the channel received a text, and <c>200 result=-1</c> when it did not
/// or cannot. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0 over PJSIP: the reply was <c>200 result=-1</c> when the
/// timeout ran out, and also when a SIP <c>MESSAGE</c> reached the channel and was answered <c>202</c> during the wait,
/// so over PJSIP this command is not known to return a text.
/// </para>
/// <para>
/// The timeout is always sent, because Asterisk refuses <c>RECEIVE TEXT</c> without it (a <c>520</c> usage block):
/// with <see cref="Timeout"/> not set the command is <c>RECEIVE TEXT 0</c>. With <c>0</c> Asterisk does not wait: it
/// replies <c>200 result=-1</c> at once (read from Asterisk's source for 22.12.0, 23.6.0 and 24.0.0, not measured).
/// Set <see cref="Timeout"/> to wait for a text. Up to 2.11.x, <see cref="Timeout"/> not set sent the bare command.
/// </para>
/// </remarks>
public sealed class ReceiveTextCommand : AgiCommandBase
{
    /// <summary>How long to wait for a text, in milliseconds. Not set sends <c>0</c>, which does not wait.</summary>
    public int? Timeout { get; set; }

    public override string BuildCommand() =>
        string.Create(CultureInfo.InvariantCulture, $"RECEIVE TEXT {Timeout ?? 0}");
}
