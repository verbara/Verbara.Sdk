using Verbara.Sdk.Agi.Server;

namespace Verbara.Sdk.Activities.Internal;

/// <summary>
/// How an activity reads the value its <c>EXEC</c> returned. Asterisk replies <c>-2</c> when it has no application by
/// that name, which fails the activity. Any other value is returned: <c>-1</c> says the application asked the dialplan
/// to stop, which is not the same as the channel hanging up (an answered <c>Dial</c> or <c>Queue</c> whose called
/// party hangs up first returns it with the caller still up), so an activity that reads a status variable after its
/// application goes by <see cref="IAgiChannel.HangupNoticeReceived"/>, not by the value.
/// </summary>
internal static class AgiExec
{
    private const int ApplicationNotFound = -2;

    /// <summary>
    /// Runs <paramref name="application"/> and returns its value. An application that does not exist throws
    /// <see cref="AgiApplicationNotFoundException"/>, whether the channel threw it or returned <c>-2</c>, so the
    /// activity fails whatever <see cref="IAgiChannel"/> it was given.
    /// </summary>
    internal static async ValueTask<int> RunAsync(
        this IAgiChannel channel, string application, string args, CancellationToken cancellationToken)
    {
        var result = await channel.ExecAsync(application, args, cancellationToken).ConfigureAwait(false);
        if (result == ApplicationNotFound)
            throw new AgiApplicationNotFoundException(application);
        return result;
    }
}
