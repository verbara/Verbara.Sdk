namespace Verbara.Sdk.Agi.Commands;

/// <summary>
/// AGI command: <c>EXEC "application" "options"</c> — runs a dialplan application. <see cref="Application"/> and
/// <see cref="Options"/> are each sent as one quoted, escaped argument, so the application receives
/// <see cref="Options"/> as given, as one argument string; it reads the commas, quotes and backslashes in it by its own
/// rule, as in <c>Application(options)</c> in the dialplan. <see cref="Options"/> left <see langword="null"/> is left
/// out; an empty string is sent as <c>""</c>.
/// </summary>
public sealed class ExecCommand : AgiCommandBase
{
    public string? Application { get; set; }
    public string? Options { get; set; }

    public override string BuildCommand() => AgiArgument.Exec(Application, Options);
}
