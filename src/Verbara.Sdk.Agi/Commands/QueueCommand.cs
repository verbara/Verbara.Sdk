namespace Verbara.Sdk.Agi.Commands;

/// <summary>
/// AGI command: <c>EXEC "Queue" "queuename,options"</c> — places the current channel into a queue. The properties are
/// joined with commas and sent as one quoted, escaped argument string, which <c>Queue</c> reads by its own rule.
/// </summary>
public sealed class QueueCommand : AgiCommandBase
{
    public string? QueueName { get; set; }
    public string? Options { get; set; }

    public override string BuildCommand() =>
        AgiArgument.Exec("Queue", Options is not null ? $"{QueueName},{Options}" : QueueName ?? string.Empty);
}
