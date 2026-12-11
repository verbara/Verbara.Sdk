namespace Verbara.Sdk.Agi.Commands;

/// <summary>
/// AGI command: <c>EXEC "Bridge" "channel,options"</c> — bridges the current channel to another channel or endpoint.
/// The properties are joined with commas and sent as one quoted, escaped argument string, which <c>Bridge</c> reads by
/// its own rule.
/// </summary>
public sealed class BridgeCommand : AgiCommandBase
{
    public string? Channel { get; set; }
    public string? Options { get; set; }

    public override string BuildCommand() =>
        AgiArgument.Exec("Bridge", Options is not null ? $"{Channel},{Options}" : Channel ?? string.Empty);
}
