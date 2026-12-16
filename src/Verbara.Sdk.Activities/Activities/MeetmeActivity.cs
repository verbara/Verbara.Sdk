using Verbara.Sdk;
using Verbara.Sdk.Activities.Internal;

namespace Verbara.Sdk.Activities.Activities;

/// <summary>
/// Join a conference room with ConfBridge. Deprecated: use <see cref="ConfBridgeActivity"/>, named for the application
/// it runs. <see cref="Options"/> is sent as ConfBridge's second argument, which ConfBridge reads as a bridge profile
/// name, not as option letters. To join an app_meetme room on an Asterisk that still builds it, call
/// <c>IAgiChannel.ExecAsync("MeetMe", args)</c>.
/// </summary>
[Obsolete(
    "Use ConfBridgeActivity, named for the ConfBridge application this activity runs; an Options value that named a bridge profile becomes BridgeProfile. Removed in Verbara.Sdk 2.13.0.",
    DiagnosticId = "VSDK0010",
    UrlFormat = "https://github.com/verbara/Verbara.Sdk/blob/main/docs/guides/migration-2.12.0.md#vsdk0010")]
public sealed class MeetmeActivity(IAgiChannel channel) : ActivityBase(channel)
{
    public required string RoomNumber { get; init; }
    public string? Options { get; init; }

    protected override async ValueTask ExecuteAsync(CancellationToken cancellationToken)
    {
        var args = Options is not null ? $"{RoomNumber},{Options}" : RoomNumber;
        await Channel.RunAsync("ConfBridge", args, cancellationToken).ConfigureAwait(false);
    }
}
