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
    /// carries none of the values above and reads <see langword="null"/>. It is read after a hangup inside Queue too:
    /// Asterisk answers the status read with the variable even after the caller hung up (measured in every session, 150
    /// of 150). It is <see langword="null"/> for one of two causes: <see cref="IAgiChannel.HangupNoticeReceived"/> was
    /// already <see langword="true"/> when Queue returned (a notice read before then), so the activity completed without
    /// reading it; or Asterisk left <c>QUEUESTATUS</c> unset, as on a call a member answered.
    /// <see cref="IAgiChannel.HangupNoticeReceived"/> tells them apart only when it is <see langword="false"/>: the read was
    /// done and Asterisk left the variable unset. When it is <see langword="true"/>, <see langword="null"/> may mean
    /// either, because the notice can arrive while the read's reply is awaited, so a read that completed also ends with
    /// the flag <see langword="true"/> (a caller who hangs up while bridged inside Queue: the variable is unset and the
    /// notice comes ahead of the read's reply).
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
        await Channel.RunAsync("Queue", args, cancellationToken).ConfigureAwait(false);
        if (Channel.HangupNoticeReceived)
            return;

        QueueStatus = await Channel.GetVariableAsync("QUEUESTATUS", cancellationToken).ConfigureAwait(false);
    }
}
