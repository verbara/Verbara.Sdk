using System.Net;
using System.Net.Sockets;
using System.Text;
using Verbara.Sdk.Agi.Mapping;

namespace Verbara.Sdk.Agi.Tests.TestSupport;

/// <summary>A script that only says it ran.</summary>
internal sealed class RecordingScript : IAgiScript, IMappingStrategy
{
    private readonly TaskCompletionSource _ran = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _runs;

    /// <summary>Completes on the first run. The caller bounds the wait.</summary>
    public Task Ran => _ran.Task;

    public int Runs => Volatile.Read(ref _runs);

    /// <summary>Every request maps to this script.</summary>
    public IAgiScript Resolve(IAgiRequest request) => this;

    public ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _runs);
        _ran.TrySetResult();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Asterisk's end of one AGI connection: it sends a whole request at once and then only reads.</summary>
internal sealed class AgiScriptPeer : IDisposable
{
    private const string Request =
        "agi_network: yes\nagi_network_script: probe\nagi_channel: SIP/test\nagi_uniqueid: 1.1\n\n";

    private readonly TcpClient _client;

    private AgiScriptPeer(TcpClient client)
    {
        _client = client;
        Closed = ReadUntilClosedAsync(client);
    }

    /// <summary>Completes when this end sees the connection closed, or reset. The caller bounds the wait.</summary>
    public Task Closed { get; }

    public static async Task<AgiScriptPeer> ConnectAsync(int port, CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Request), cancellationToken);
            return new AgiScriptPeer(client);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            client.Dispose();
            throw;
        }
    }

    public void Dispose() => _client.Dispose();

    private static async Task ReadUntilClosedAsync(TcpClient client)
    {
        var buffer = new byte[256];
        try
        {
            while (await client.GetStream().ReadAsync(buffer) > 0)
            {
                // Only the end matters.
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // A reset ends the connection as much as a close does: the server closed it with unread bytes.
        }
    }
}
