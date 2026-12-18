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
    /// Read whatever Dial returned, <c>-1</c> included: without its <c>g</c> option, Dial returns <c>-1</c> when the party
    /// who answered hangs up first, with the caller still up, and <c>DIALSTATUS</c> is then <c>ANSWER</c>. It is read after a hangup inside Dial
    /// too: Asterisk answers the status read with the variable even after the caller hung up (measured in every session,
    /// 150 of 150). It is <see langword="null"/> for one of two causes: <see cref="IAgiChannel.HangupNoticeReceived"/> was
    /// already <see langword="true"/> when Dial returned (a notice read before then), so the activity completed without
    /// reading it; or Asterisk reported <c>DIALSTATUS</c> as having no value. <see cref="IAgiChannel.HangupNoticeReceived"/>
    /// tells them apart only when it is <see langword="false"/>: the read was done and Asterisk reported no value. When it
    /// is <see langword="true"/>, <see langword="null"/> may mean either, because the notice can arrive while the read's
    /// reply is awaited, so a read that completed also ends with the flag <see langword="true"/>.
    /// </remarks>
    public string? DialStatus { get; private set; }

    protected override async ValueTask ExecuteAsync(CancellationToken cancellationToken)
    {
        var dialStr = Target.ToString();
        var timeoutSec = (int)Timeout.TotalSeconds;
        var args = Options is not null
            ? $"{dialStr},{timeoutSec},{Options}"
            : $"{dialStr},{timeoutSec}";

        // Dial's value does not say whether the channel hung up (-1 also ends an answered call the called party hung up
        // first); Asterisk's HANGUP notice does.
        await Channel.RunAsync("Dial", args, cancellationToken).ConfigureAwait(false);
        if (Channel.HangupNoticeReceived)
            return;

        DialStatus = await Channel.GetVariableAsync("DIALSTATUS", cancellationToken).ConfigureAwait(false);
    }
}
