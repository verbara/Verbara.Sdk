namespace Verbara.Sdk.Agi.Commands;

/// <summary>AGI command: CHANNEL STATUS [channelname]</summary>
public sealed class ChannelStatusCommand : AgiCommandBase
{
    public string? Channel { get; set; }

    public override string BuildCommand() =>
        Channel is not null ? $"CHANNEL STATUS {AgiArgument.Quote(Channel)}" : "CHANNEL STATUS";
}
