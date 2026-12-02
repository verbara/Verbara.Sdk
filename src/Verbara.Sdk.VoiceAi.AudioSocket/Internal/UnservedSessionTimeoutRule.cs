using System.Globalization;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Internal;

/// <summary>
/// The <see cref="AudioSocketOptions.UnservedSessionTimeout"/> an <see cref="AudioSocketServer"/> can arm its
/// unserved-session clock with: more than zero and at most <see cref="ConnectionTimeoutRule.MaxMilliseconds"/>, or
/// <see cref="Timeout.InfiniteTimeSpan"/> for no deadline. The same range as
/// <see cref="ConnectionTimeoutRule"/>: the clock is a timer on the server's <see cref="TimeProvider"/>, which
/// accepts no longer due time.
/// </summary>
internal static class UnservedSessionTimeoutRule
{
    /// <summary>The option the rule checks, as the constructor reports it.</summary>
    private static readonly string Member = nameof(AudioSocketOptions.UnservedSessionTimeout);

    /// <summary>
    /// Throws <see cref="ArgumentOutOfRangeException"/> whose <see cref="ArgumentException.ParamName"/> is
    /// <c>UnservedSessionTimeout</c>, naming the value and the accepted range, when the value cannot bound the wait.
    /// </summary>
    internal static void ThrowIfUnusable(TimeSpan value)
    {
        if (value == Timeout.InfiniteTimeSpan)
            return;

        if (value > TimeSpan.Zero && value.TotalMilliseconds <= ConnectionTimeoutRule.MaxMilliseconds)
            return;

        throw new ArgumentOutOfRangeException(
            Member,
            value,
            string.Create(CultureInfo.InvariantCulture,
                $"{Member} = {value.ToString("c", CultureInfo.InvariantCulture)} cannot bound the wait for a session's first read, write or hangup: it must be more than zero and at most {ConnectionTimeoutRule.MaxMilliseconds} ms, or Timeout.InfiniteTimeSpan for no deadline."));
    }
}
