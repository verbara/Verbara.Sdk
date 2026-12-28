using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Verbara.Sdk.Cluster.Postgres.Tests;

/// <summary>
/// A TCP hop between one lock and Postgres that keeps the lock's <c>DELETE</c> back, as a stalled network does, until
/// <see cref="DeliverAsync"/>. The client's cancel requests are lost on the way, so the server never hears that the
/// caller gave up, and the server side of the connection outlives the client's.
/// </summary>
internal sealed partial class LateDeleteProxy : IAsyncDisposable
{
    private const string DeleteText = "DELETE FROM cluster_distributed_lock";
    private const int CancelRequestLength = 16;
    private const int CancelRequestCode = 80877102;

    private readonly IPEndPoint _server;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _deliver = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _deleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _accepting;

    public LateDeleteProxy(int serverPort)
    {
        _server = new IPEndPoint(IPAddress.Loopback, serverPort);
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Completes once a <c>DELETE</c> has left the client and is being kept from the server.</summary>
    public Task DeleteHeld => _held.Task;

    /// <summary>Lets the <c>DELETE</c> reach the server; returns the rows it deleted once the server has committed it.</summary>
    public Task<int> DeliverAsync()
    {
        _deliver.SetResult();
        return _deleted.Task;
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        _listener.Stop();
        await _accepting;
        _listener.Dispose();
        _lifetime.Dispose();
    }

    private async Task AcceptAsync()
    {
        var connections = new List<Task>();
        try
        {
            while (true)
                connections.Add(RelayAsync(await _listener.AcceptTcpClientAsync(_lifetime.Token)));
        }
        catch (OperationCanceledException)
        {
            await Task.WhenAll(connections);
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using var server = new TcpClient();
        using (client)
        {
            try
            {
                var first = new byte[64 * 1024];
                var length = await client.GetStream().ReadAsync(first, _lifetime.Token);
                if (IsCancelRequest(first.AsSpan(0, length)))
                    return;

                await server.ConnectAsync(_server, _lifetime.Token);
                await server.GetStream().WriteAsync(first.AsMemory(0, length), _lifetime.Token);
                await Task.WhenAll(ToServerAsync(client, server), ToClientAsync(server, client));
            }
            catch (OperationCanceledException)
            {
                // The test ended.
            }
        }
    }

    private async Task ToServerAsync(TcpClient client, TcpClient server)
    {
        var buffer = new byte[64 * 1024];
        while (await ReadOrEndAsync(client, buffer) is var length and > 0)
        {
            if (Encoding.Latin1.GetString(buffer, 0, length).Contains(DeleteText, StringComparison.Ordinal))
            {
                _held.TrySetResult();
                await _deliver.Task.WaitAsync(_lifetime.Token);
            }

            await server.GetStream().WriteAsync(buffer.AsMemory(0, length), _lifetime.Token);
        }
    }

    private async Task ToClientAsync(TcpClient server, TcpClient client)
    {
        var buffer = new byte[64 * 1024];
        var reply = new StringBuilder();
        while (await ReadOrEndAsync(server, buffer) is var length and > 0)
        {
            reply.Append(Encoding.Latin1.GetString(buffer, 0, length));
            if (DeleteCommitted().Match(reply.ToString()) is { Success: true } done)
                _deleted.TrySetResult(int.Parse(done.Groups[1].Value, CultureInfo.InvariantCulture));

            try
            {
                await client.GetStream().WriteAsync(buffer.AsMemory(0, length), _lifetime.Token);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // The client gave up on the connection; the server does not know, and its answer is still read.
            }
        }
    }

    private async Task<int> ReadOrEndAsync(TcpClient from, byte[] buffer)
    {
        try
        {
            return await from.GetStream().ReadAsync(buffer, _lifetime.Token);
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static bool IsCancelRequest(ReadOnlySpan<byte> packet) =>
        packet.Length == CancelRequestLength
        && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(packet[4..]) == CancelRequestCode;

    // CommandComplete with its row count, then ReadyForQuery (idle): the implicit transaction has ended.
    [GeneratedRegex(@"DELETE (\d+)\0Z\0\0\0\x05I", RegexOptions.CultureInvariant)]
    private static partial Regex DeleteCommitted();
}
