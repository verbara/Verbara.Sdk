using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Verbara.Sdk.TestInfrastructure.Http;

/// <summary>
/// Endpoints that never give a request/response provider an HTTP answer, for the suites that pin what
/// a caller sees when no status arrives: a refused connection, and a server that accepts the
/// connection and then says nothing until the client's own timeout ends the request.
/// </summary>
/// <remarks>
/// Every address is the IPv4 literal <c>127.0.0.1</c>, never <c>localhost</c>, which resolves
/// <c>::1</c> first (ADR-0044): a refused port on one address family could otherwise be answered on
/// the other.
/// </remarks>
public sealed class NoHttpAnswerEndpoint : IAsyncDisposable
{
    /// <summary>
    /// The <see cref="HttpClient.Timeout"/> a timeout test gives its client. Short, because the
    /// outcome does not depend on it: the endpoint never answers, so every request ends at the
    /// timeout whatever its length, and the length only sets how long the test takes.
    /// </summary>
    public static readonly TimeSpan ClientTimeout = TimeSpan.FromMilliseconds(250);

    private readonly TcpListener _listener;
    private readonly ConcurrentQueue<TcpClient> _held = new();
    private readonly TaskCompletionSource _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _acceptLoop;

    private NoHttpAnswerEndpoint()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        BaseAddress = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _acceptLoop = AcceptAsync();
    }

    /// <summary>The origin of the silent server, with a trailing slash.</summary>
    public Uri BaseAddress { get; }

    /// <summary>
    /// Completes once the server has accepted a connection, so a test can act knowing the request is
    /// in flight and waiting for an answer that will never come.
    /// </summary>
    public Task Accepted => _accepted.Task;

    /// <summary>Starts a server that accepts every connection and never reads or writes a byte.</summary>
    public static NoHttpAnswerEndpoint StartSilent() => new();

    /// <summary>
    /// An origin whose port refuses connections: the port is reserved from the OS by a listener
    /// that is stopped and disposed before this returns.
    /// </summary>
    public static Uri RefusedOrigin()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return new Uri($"http://127.0.0.1:{port}/");
    }

    /// <summary>A client whose own timeout is <see cref="ClientTimeout"/>.</summary>
    public static HttpClient ClientWithShortTimeout() => new() { Timeout = ClientTimeout };

    /// <summary>A client with no timeout of its own, so only the caller's token can end a request.</summary>
    public static HttpClient ClientWithoutTimeout() => new() { Timeout = Timeout.InfiniteTimeSpan };

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                _held.Enqueue(client);
                _accepted.TrySetResult();
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // The listener was stopped: the endpoint is being disposed.
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        _listener.Dispose();
        await _acceptLoop.ConfigureAwait(false);
        while (_held.TryDequeue(out var client))
            client.Dispose();
    }
}
