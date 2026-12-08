using Verbara.Sdk.Agi.Server;

namespace Verbara.Sdk.Activities.Internal;

/// <summary>
/// How an activity reads the value its <c>EXEC</c> returned. Asterisk replies <c>-2</c> when it has no application by
/// that name, which fails the activity, and <c>-1</c> when the application ended the call's dialplan, as it does when
/// the channel hangs up while it runs: the activity then completes, as it did before the value was read, and sends
/// nothing more on the channel.
/// </summary>
internal static class AgiExec
{
    /// <summary>The application ended the call's dialplan; after a hangup the next line Asterisk sends is <c>HANGUP</c>.</summary>
    internal const int DialplanEnded = -1;

    private const int ApplicationNotFound = -2;

    /// <summary>
    /// Runs <paramref name="application"/> and returns its value. An application that does not exist throws
    /// <see cref="AgiApplicationNotFoundException"/>, whether the channel threw it or returned <c>-2</c>, so the
    /// activity fails whatever <see cref="IAgiChannel"/> it was given.
    /// </summary>
    internal static async ValueTask<int> RunAsync(
        this IAgiChannel channel, string application, string args, CancellationToken cancellationToken)
    {
        var result = await channel.ExecAsync(application, args, cancellationToken);
        if (result == ApplicationNotFound)
            throw new AgiApplicationNotFoundException(application);
        return result;
    }
}
