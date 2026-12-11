namespace Verbara.Sdk.Agi.Commands;

/// <summary>AGI command: DATABASE PUT family key value</summary>
public sealed class DatabasePutCommand : AgiCommandBase
{
    public string? Family { get; set; }
    public string? Key { get; set; }
    public string? Value { get; set; }

    public override string BuildCommand() => $"DATABASE PUT {AgiArgument.Quote(Family)} {AgiArgument.Quote(Key)} {AgiArgument.Quote(Value)}";
}
