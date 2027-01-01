using System.Net.Sockets;

namespace Verbara.Sdk.Tests.Shared.Sockets;

/// <summary>
/// What a server's accept seam answers, step by step: the first call gets the first step, and so on. The call after the
/// last step completes <see cref="AskedAgain"/> and never gets a connection: it ends only when the server's stop cancels
/// it, so the loop attempts nothing further.
/// </summary>
/// <remarks>Linked into each suite that needs it (<c>&lt;Compile Include=… Link=…&gt;</c>); one definition.</remarks>
internal sealed class AcceptScript(params Func<TcpClient>[] steps)
{
    private readonly TaskCompletionSource _askedAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;

    /// <summary>A step whose accept fails as it does for a process that has run out of descriptors.</summary>
    public static TcpClient OutOfDescriptors() => throw new SocketException((int)SocketError.TooManyOpenSockets);

    /// <summary>Completes when the server asks for one more connection after the last step. The caller bounds the wait.</summary>
    public Task AskedAgain => _askedAgain.Task;

    /// <summary>The seam itself.</summary>
    public ValueTask<TcpClient> AcceptAsync(CancellationToken token)
    {
        var call = Interlocked.Increment(ref _calls);
        if (call > steps.Length)
        {
            _askedAgain.TrySetResult();
            return ParkUntilCancelledAsync(token);
        }

        try
        {
            return ValueTask.FromResult(steps[call - 1]());
        }
        catch (SocketException ex)
        {
            return ValueTask.FromException<TcpClient>(ex);
        }
    }

    private static async ValueTask<TcpClient> ParkUntilCancelledAsync(CancellationToken token)
    {
        var parked = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => parked.TrySetCanceled(token));
        return await parked.Task.ConfigureAwait(false);
    }
}
