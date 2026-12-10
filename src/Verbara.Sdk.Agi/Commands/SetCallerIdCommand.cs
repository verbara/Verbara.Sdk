namespace Verbara.Sdk.Agi.Commands;

/// <summary>AGI command: <c>SET CALLERID "callerid"</c>.</summary>
/// <remarks>
/// <see cref="CallerId"/> is sent as one quoted, escaped argument, so a caller ID such as <c>"Ana Q" &lt;123&gt;</c>
/// (with its own quotes around the name) sets the name <c>Ana Q</c> and the number <c>123</c>. Asterisk's caller-ID
/// parser drops a <c>\</c> from the name, whatever form it is sent in.
/// </remarks>
public sealed class SetCallerIdCommand : AgiCommandBase
{
    public string? CallerId { get; set; }

    public override string BuildCommand() => $"SET CALLERID {AgiArgument.Quote(CallerId)}";
}
