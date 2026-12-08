using Verbara.Sdk;
using Verbara.Sdk.Activities.Internal;

namespace Verbara.Sdk.Activities.Activities;

/// <summary>Send the channel to a queue.</summary>
public sealed class QueueActivity(IAgiChannel channel) : ActivityBase(channel)
{
    public required string QueueName { get; init; }
    public string? Options { get; init; }
    public TimeSpan? Timeout { get; init; }

    /// <summary>QUEUESTATUS channel variable captured after Queue execution (TIMEOUT, FULL, JOINEMPTY, LEAVEEMPTY, JOINUNAVAIL, LEAVEUNAVAIL).</summary>
    /// <remarks>
    /// <see langword="null"/> when the channel hung up while Queue ran (Queue returned <c>-1</c>): the activity
    /// completes without reading the variable, because the channel is gone.
    /// </remarks>
    public string? QueueStatus { get; private set; }

    protected override async ValueTask ExecuteAsync(CancellationToken cancellationToken)
    {
        // Queue(queuename,options,URL,announceoverride,timeout)
        var args = QueueName;
        if (Options is not null || Timeout.HasValue)
        {
            args += $",{Options ?? string.Empty}";
            if (Timeout.HasValue)
            {
                // positions 3 and 4 (URL, announceoverride) are empty
                args += $",,,{(int)Timeout.Value.TotalSeconds}";
            }
        }

        // -1: the channel hung up while Queue ran. The next line Asterisk sends is then its HANGUP notice, which a
        // GET VARIABLE would read as its own reply.
        if (await Channel.RunAsync("Queue", args, cancellationToken) == AgiExec.DialplanEnded)
            return;

        QueueStatus = await Channel.GetVariableAsync("QUEUESTATUS", cancellationToken);
    }
}
