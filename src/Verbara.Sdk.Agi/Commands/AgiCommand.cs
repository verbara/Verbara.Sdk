namespace Verbara.Sdk.Agi.Commands;

/// <summary>Sends <c>AGI &lt;Command&gt; &lt;Args&gt;</c>, with both sent as given.</summary>
/// <remarks>
/// Asterisk 22, 23 and 24 have no AGI command named <c>AGI</c> and answer
/// <c>510 Invalid or unknown command</c>, whatever the arguments.
/// </remarks>
public sealed class AgiCommand : AgiCommandBase
{
    public string? Command { get; set; }
    public string? Args { get; set; }

    public override string BuildCommand() =>
        Args is not null ? $"AGI {Command} {Args}" : $"AGI {Command}";
}
