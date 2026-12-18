using Verbara.Sdk;
using Verbara.Sdk.Activities.Internal;

namespace Verbara.Sdk.Activities.Activities;

/// <summary>Bridge two channels together.</summary>
public sealed class BridgeActivity(IAgiChannel channel) : ActivityBase(channel)
{
    public required string TargetChannel { get; init; }

    protected override async ValueTask ExecuteAsync(CancellationToken cancellationToken)
    {
        await Channel.RunAsync("Bridge", TargetChannel, cancellationToken).ConfigureAwait(false);
    }
}
