using System.Globalization;

namespace Verbara.Sdk.Agi.Commands;

/// <summary>AGI command: VERBOSE "message" [level]</summary>
public sealed class VerboseCommand : AgiCommandBase
{
    public string? Message { get; set; }
    public int? Level { get; set; }

    public override string BuildCommand() =>
        Level.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"VERBOSE {AgiArgument.Quote(Message)} {Level.Value}")
            : $"VERBOSE {AgiArgument.Quote(Message)}";
}
