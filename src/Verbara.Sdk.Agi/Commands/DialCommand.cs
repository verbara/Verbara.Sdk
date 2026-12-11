using System.Globalization;

namespace Verbara.Sdk.Agi.Commands;

/// <summary>
/// AGI command: <c>EXEC "Dial" "target,timeout,options"</c> — dials a destination through the Dial application. The
/// properties are joined with commas and sent as one quoted, escaped argument string, which <c>Dial</c> reads by its
/// own rule.
/// </summary>
public sealed class DialCommand : AgiCommandBase
{
    public string? Target { get; set; }
    public int? Timeout { get; set; }
    public string? Options { get; set; }

    public override string BuildCommand()
    {
        var data = Target ?? string.Empty;

        if (Timeout.HasValue || Options is not null)
        {
            data += string.Create(CultureInfo.InvariantCulture, $",{Timeout ?? 0}");

            if (Options is not null)
            {
                data += $",{Options}";
            }
        }

        return AgiArgument.Exec("Dial", data);
    }
}
