using Verbara.Sdk;
using Verbara.Sdk.Activities.Models;
using Verbara.Sdk.Activities.Internal;

namespace Verbara.Sdk.Activities.Activities;

/// <summary>Dial an endpoint and wait for answer or timeout.</summary>
public sealed class DialActivity(IAgiChannel channel) : ActivityBase(channel)
{
    public required EndPoint Target { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    public string? Options { get; init; }

    /// <summary>DIALSTATUS channel variable captured after Dial execution (ANSWER, BUSY, NOANSWER, CANCEL, CONGESTION, CHANUNAVAIL).</summary>
    /// <remarks>
    /// <see langword="null"/> when the channel hung up while Dial ran (Dial returned <c>-1</c>): the activity completes
    /// without reading the variable, because the channel is gone. Read the call's outcome from its events instead.
    /// </remarks>
    public string? DialStatus { get; private set; }

    protected override async ValueTask ExecuteAsync(CancellationToken cancellationToken)
    {
        var dialStr = Target.ToString();
        var timeoutSec = (int)Timeout.TotalSeconds;
        var args = Options is not null
            ? $"{dialStr},{timeoutSec},{Options}"
            : $"{dialStr},{timeoutSec}";

        // -1: the channel hung up while Dial ran. The next line Asterisk sends is then its HANGUP notice, which a
        // GET VARIABLE would read as its own reply.
        if (await Channel.RunAsync("Dial", args, cancellationToken) == AgiExec.DialplanEnded)
            return;

        DialStatus = await Channel.GetVariableAsync("DIALSTATUS", cancellationToken);
    }
}
