namespace Verbara.Sdk.Agi.Commands;

/// <summary>
/// AGI command: <c>EXEC "ConfBridge" "conference,bridgeprofile,userprofile,menu"</c> — joins the current channel into a
/// ConfBridge conference. The properties are joined with commas and sent as one quoted, escaped argument string, which
/// <c>ConfBridge</c> reads by its own rule.
/// </summary>
public sealed class ConfbridgeCommand : AgiCommandBase
{
    public string? Conference { get; set; }
    public string? BridgeProfile { get; set; }
    public string? UserProfile { get; set; }
    public string? Menu { get; set; }

    public override string BuildCommand()
    {
        var data = Conference ?? string.Empty;

        if (BridgeProfile is not null || UserProfile is not null || Menu is not null)
        {
            data += $",{BridgeProfile}";

            if (UserProfile is not null || Menu is not null)
            {
                data += $",{UserProfile}";

                if (Menu is not null)
                {
                    data += $",{Menu}";
                }
            }
        }

        return AgiArgument.Exec("ConfBridge", data);
    }
}
