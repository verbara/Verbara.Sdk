namespace Verbara.Sdk.Activities.Internal;

/// <summary>
/// The ending of an activity: who announces it, once, and who completes the statuses after it. The execution,
/// <c>CancelAsync</c> and the disposal can each reach the ending, and the disposal does it without the activity's lock.
/// </summary>
/// <remarks>
/// A disposal that finds another announcement of the ending under way does not wait for it, because an observer in there may
/// be waiting for the disposing thread. It leaves the release of the activity to the announcer, so the completion never
/// overtakes the ending.
/// </remarks>
internal sealed class ActivityEnding
{
    private const int None = 0;
    private const int Announcing = 1;
    private const int Announced = 2;
    private const int ReleaseIsLeft = 3;

    private int _state;

    /// <summary>Claims the announcement. Only the caller that gets <see langword="true"/> announces an ending.</summary>
    internal bool TryClaim() => Interlocked.CompareExchange(ref _state, Announcing, None) == None;

    /// <summary>The announcement is over. <see langword="true"/> when a disposal left the release to this caller.</summary>
    internal bool EndAnnouncement() => Interlocked.Exchange(ref _state, Announced) == ReleaseIsLeft;

    /// <summary>Leaves the release to an announcement under way. <see langword="false"/> when there is none.</summary>
    internal bool TryLeaveRelease() => Interlocked.CompareExchange(ref _state, ReleaseIsLeft, Announcing) == Announcing;
}
