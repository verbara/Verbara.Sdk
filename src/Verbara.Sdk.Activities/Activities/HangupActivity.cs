using Verbara.Sdk;
using Verbara.Sdk.Activities.Internal;

namespace Verbara.Sdk.Activities.Activities;

/// <summary>Hang up the current channel.</summary>
public sealed class HangupActivity(IAgiChannel channel) : ActivityBase(channel)
{
    public int? CauseCode { get; init; }

    protected override async ValueTask ExecuteAsync(CancellationToken cancellationToken)
    {
        if (CauseCode.HasValue)
            await Channel.RunAsync("Hangup", CauseCode.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        else
            await Channel.HangupAsync(cancellationToken).ConfigureAwait(false);
    }
}
