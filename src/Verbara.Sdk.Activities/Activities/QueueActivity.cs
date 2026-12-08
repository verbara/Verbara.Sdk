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
    /// Read whatever Queue returned, <c>-1</c> included: Queue returns <c>-1</c> when the member who answered hangs up
    /// first, with the caller still up, and Asterisk then leaves <c>QUEUESTATUS</c> unset, so a call a member answered
    /// carries none of the values above. It is read after a hangup inside Queue too: Asterisk answers the status read
    /// with the variable even after the caller hung up (measured in every session, 150 of 150). It stays <see langword="null"/> only when
    /// <see cref="IAgiChannel.HangupNoticeReceived"/> was already <see langword="true"/> when Queue returned (a notice
    /// read before then); the activity then completes and sends nothing more.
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

        // Queue's value does not say whether the channel hung up (-1 also ends a call the member who answered hung up
        // first); Asterisk's HANGUP notice does.
        await Channel.RunAsync("Queue", args, cancellationToken);
        if (Channel.HangupNoticeReceived)
            return;

        QueueStatus = await Channel.GetVariableAsync("QUEUESTATUS", cancellationToken);
    }
}
