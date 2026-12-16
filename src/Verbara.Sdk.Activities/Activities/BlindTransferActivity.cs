using Verbara.Sdk;
using Verbara.Sdk.Activities.Models;
using Verbara.Sdk.Activities.Internal;

namespace Verbara.Sdk.Activities.Activities;

/// <summary>Perform a blind (unattended) transfer to an extension.</summary>
public sealed class BlindTransferActivity(IAgiChannel channel) : ActivityBase(channel)
{
    public required DialPlanExtension Destination { get; init; }

    protected override async ValueTask ExecuteAsync(CancellationToken cancellationToken)
    {
        await Channel.RunAsync("BlindTransfer", $"{Destination.Extension}@{Destination.Context}", cancellationToken).ConfigureAwait(false);
    }
}
