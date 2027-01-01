using System.Globalization;

namespace Verbara.Sdk.Agi.Commands;

/// <summary>AGI command: GET DATA file [timeout [maxdigits]]</summary>
/// <remarks>
/// <para>
/// A positive <see cref="MaxDigits"/> set without <see cref="Timeout"/> sends <c>0</c> as the timeout, so the maximum
/// reaches Asterisk (up to 2.11.x it was dropped). A <see cref="MaxDigits"/> of zero or less without
/// <see cref="Timeout"/> is not sent, as in 2.11.x, because Asterisk reads no key for a maximum of <c>0</c>. The reply
/// is <c>200 result=&lt;digits&gt;</c>, followed by <c> (timeout)</c> when the timeout ran out, or
/// <c>200 result=-1</c> when the file cannot be played or the channel hangs up.
/// </para>
/// <para>
/// Prefer <c>AgiChannel.GetDataAsync</c>, which returns the digits and whether the timeout ran out, and checks the reply.
/// Asterisk sends the digits back unescaped, so a line feed among them splits the reply. Sent through
/// <c>AgiChannel.SendCommandAsync</c> as this class, the command is followed by a fence, and every line of the reply comes
/// back in <c>AgiReply.RawLine</c>, joined by line feeds. The same command sent as text has no fence: only its first line
/// comes back, and the rest is read as the next command's reply.
/// </para>
/// <para>
/// A cancel returns at once and sends nothing to Asterisk, so it does not stop the prompt. Sent as this class, a cancel
/// once the command was handed to the connection makes the next call send a fence before its own command. That call can
/// wait up to 250 milliseconds and then 5 seconds for Asterisk's echo, and throws <c>AgiException</c> if it has not read it
/// by then. Keys typed before the cancel are lost; a later read may return later ones, which was not measured. This holds
/// for FastAGI, where it was measured, on Asterisk 22.12.0, 23.6.0 and 24.0.0, that a command arriving during the read ends
/// it with no reply and loses the keys already typed; nothing is promised for a channel over another transport. Sent as
/// text, the next command goes out with no fence.
/// </para>
/// </remarks>
public sealed class GetDataCommand : AgiCommandBase
{
    public string? File { get; set; }
    public long? Timeout { get; set; }
    public int? MaxDigits { get; set; }

    public override string BuildCommand()
    {
        if (!Timeout.HasValue)
        {
            // Asterisk honours the maximum with timeout 0, so a positive maximum set without a timeout is not dropped.
            return MaxDigits is > 0
                ? string.Create(CultureInfo.InvariantCulture, $"GET DATA {AgiArgument.Quote(File)} 0 {MaxDigits.Value}")
                : $"GET DATA {AgiArgument.Quote(File)}";
        }

        if (!MaxDigits.HasValue)
            return string.Create(CultureInfo.InvariantCulture, $"GET DATA {AgiArgument.Quote(File)} {Timeout.Value}");

        return string.Create(CultureInfo.InvariantCulture, $"GET DATA {AgiArgument.Quote(File)} {Timeout.Value} {MaxDigits.Value}");
    }
}
