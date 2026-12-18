using Verbara.Sdk;
using Verbara.Sdk.Activities.Internal;

namespace Verbara.Sdk.Activities.Activities;

/// <summary>
/// Join a ConfBridge conference: runs <c>ConfBridge(conference[,bridge_profile[,user_profile[,menu]]])</c>.
/// </summary>
/// <remarks>
/// <para>ConfBridge takes profile and menu names, not option letters: behaviour such as joining muted, quiet entry or
/// music on hold is set in a user or bridge profile of <c>confbridge.conf</c> (or with the <c>CONFBRIDGE()</c>
/// dialplan function) and named here.</para>
/// <para>A slot left <see langword="null"/> or empty uses ConfBridge's default for it. A name that does not exist is
/// not replaced by the default: ConfBridge logs a warning, sets <c>CONFBRIDGE_RESULT</c> to <c>FAILED</c> and the
/// channel does not join.</para>
/// </remarks>
public sealed class ConfBridgeActivity(IAgiChannel channel) : ActivityBase(channel)
{
    /// <summary>The conference to join (ConfBridge's first argument).</summary>
    public required string RoomNumber { get; init; }

    /// <summary>
    /// The bridge profile from <c>confbridge.conf</c>. Unset, ConfBridge uses a dynamic profile built with
    /// <c>CONFBRIDGE()</c> on the channel, or else <c>default_bridge</c>.
    /// </summary>
    public string? BridgeProfile { get; init; }

    /// <summary>The user profile from <c>confbridge.conf</c>. Unset, ConfBridge uses <c>default_user</c>.</summary>
    public string? UserProfile { get; init; }

    /// <summary>The menu from <c>confbridge.conf</c>. Unset, ConfBridge uses <c>default_menu</c>.</summary>
    public string? Menu { get; init; }

    protected override async ValueTask ExecuteAsync(CancellationToken cancellationToken)
    {
        await Channel.RunAsync("ConfBridge", BuildArguments(), cancellationToken).ConfigureAwait(false);
    }

    // Trailing unset slots are cut; an inner unset slot is sent empty, which ConfBridge reads as that slot's default.
    private string BuildArguments()
    {
        string?[] slots = [BridgeProfile, UserProfile, Menu];
        var last = Array.FindLastIndex(slots, static s => !string.IsNullOrEmpty(s));
        if (last < 0)
            return RoomNumber;

        return RoomNumber + "," + string.Join(',', slots.Take(last + 1).Select(static s => s ?? string.Empty));
    }
}
