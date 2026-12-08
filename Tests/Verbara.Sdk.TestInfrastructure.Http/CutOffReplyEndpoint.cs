using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Verbara.Sdk.TestInfrastructure.Http;

/// <summary>
/// A server whose reply dies mid-body: for each request it sends a status line and headers that
/// promise <see cref="PromisedBodyLength"/> bytes, sends only <see cref="SentBodyLength"/> of them,
/// and closes the connection. It pins what a caller sees when the status arrived and the body did
/// not.
/// </summary>
/// <remarks>
/// Every address is the IPv4 literal <c>127.0.0.1</c>, never <c>localhost</c>, which resolves
/// <c>::1</c> first. The whole request is read before the reply is written, so the client meets the
/// cut while it reads the body, never while it still sends.
/// </remarks>
public sealed class CutOffReplyEndpoint : IAsyncDisposable
{
    /// <summary>The body length the headers announce.</summary>
    public const int PromisedBodyLength = 100_000;

    /// <summary>The body bytes actually sent before the connection is closed.</summary>
    public const int SentBodyLength = 10_000;

    private readonly TcpListener _listener;
    private readonly HttpStatusCode _status;
    private readonly ConcurrentBag<Task> _replies = [];
    private readonly Task _acceptLoop;

    private CutOffReplyEndpoint(HttpStatusCode status)
    {
        _status = status;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        BaseAddress = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _acceptLoop = AcceptAsync();
    }

    /// <summary>The origin of the server, with a trailing slash.</summary>
    public Uri BaseAddress { get; }

    /// <summary>Starts a server whose every reply carries <paramref name="status"/> and is then cut off.</summary>
    public static CutOffReplyEndpoint Start(HttpStatusCode status = HttpStatusCode.OK) => new(status);

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                _replies.Add(ReplyAsync(client));
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // The listener was stopped: the endpoint is being disposed.
        }
    }

    private async Task ReplyAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                await ReadRequestAsync(stream).ConfigureAwait(false);

                var head = string.Create(
                    CultureInfo.InvariantCulture,
                    $"HTTP/1.1 {(int)_status} Status\r\nContent-Type: application/octet-stream\r\nContent-Length: {PromisedBodyLength}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
                await stream.WriteAsync(new byte[SentBodyLength]).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // The client went away first: nothing left to cut.
            }
        }
    }

    /// <summary>Reads the request head and as many body bytes as its <c>Content-Length</c> says.</summary>
    private static async Task ReadRequestAsync(NetworkStream stream)
    {
        var received = new List<byte>();
        var buffer = new byte[8192];
        var headEnd = -1;
        while (headEnd < 0)
        {
            var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
                return;

            received.AddRange(buffer.AsSpan(0, read));
            headEnd = IndexOfHeadEnd(received);
        }

        var head = Encoding.ASCII.GetString(received.GetRange(0, headEnd).ToArray());
        const string lengthHeader = "Content-Length:";
        var lengthLine = Array.Find(
            head.Split("\r\n"), line => line.StartsWith(lengthHeader, StringComparison.OrdinalIgnoreCase));
        var contentLength = lengthLine is null
            ? 0
            : int.Parse(lengthLine[lengthHeader.Length..].Trim(), CultureInfo.InvariantCulture);

        var bodyRead = received.Count - (headEnd + 4);
        while (bodyRead < contentLength)
        {
            var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
                return;

            bodyRead += read;
        }
    }

    private static int IndexOfHeadEnd(List<byte> bytes)
    {
        for (var i = 0; i + 3 < bytes.Count; i++)
        {
            if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                return i;
        }

        return -1;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        _listener.Dispose();
        await _acceptLoop.ConfigureAwait(false);
        await Task.WhenAll(_replies).ConfigureAwait(false);
    }
}
