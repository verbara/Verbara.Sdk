namespace Verbara.Sdk.Agi.Commands;

/// <summary>AGI command: GET FULL VARIABLE variablename [channelname]</summary>
public sealed class GetFullVariableCommand : AgiCommandBase
{
    public string? Variable { get; set; }
    public string? Channel { get; set; }

    public override string BuildCommand() =>
        Channel is not null
            ? $"GET FULL VARIABLE {AgiArgument.Quote(Variable)} {AgiArgument.Quote(Channel)}"
            : $"GET FULL VARIABLE {AgiArgument.Quote(Variable)}";
}
