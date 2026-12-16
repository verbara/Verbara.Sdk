using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Verbara.Sdk.Ari.Audio;

namespace Verbara.Sdk.Ari.Tests.TestSupport;

/// <summary>
/// The Asterisk side of an ARI client on one loopback port: it answers an events upgrade and sends events when a test
/// says so, drops a connection when a test says so, and answers a REST request with what <see cref="Respond"/> says.
/// Every TCP connection counts in <see cref="Dials"/>, whatever it asked for, so a test that expects none sees any.
/// </summary>
internal sealed class AriFarEnd : IAsyncDisposable
{
    private static readonly TimeSpan FirstUpgradeLimit = TimeSpan.FromSeconds(10);
    private readonly TcpListener _server = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly List<TaskCompletionSource> _upgraded = [];
    private readonly List<string> _requests = [];
    private readonly Task _run;
    private Upgraded? _current;
    private int _dials;
    private int _upgrades;

    public AriFarEnd()
    {
        _server.Start();
        Port = ((IPEndPoint)_server.LocalEndpoint).Port;
        _run = Task.Run(RunAsync);
    }

    public int Port { get; }

    /// <summary>The address an <c>AriClientOptions.BaseUrl</c> reaches this far end on.</summary>
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    /// <summary>TCP connections accepted so far, of any kind.</summary>
    public int Dials => Volatile.Read(ref _dials);

    /// <summary>Events upgrades answered so far.</summary>
    public int Upgrades => Volatile.Read(ref _upgrades);

    /// <summary>The request line of every REST request so far, in arrival order.</summary>
    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (_gate)
                return [.. _requests];
        }
    }

    /// <summary>What a REST request is answered with, from its request line. Read for each request.</summary>
    public Func<string, (int Status, string Body)> Respond { get; set; } = _ => (200, "{}");

    /// <summary>
    /// How long this far end takes to answer an events upgrade, a close frame and a REST request, and then to send the
    /// answer's body after its head. <see cref="TimeSpan.Zero"/>, the default, answers at once. With a latency no answer can
    /// arrive before the client awaits it, so every await on the path of a call goes asynchronous.
    /// </summary>
    public TimeSpan AnswerLatency { get; init; }

    /// <summary>Completes once <paramref name="count"/> upgrades have been answered. The caller bounds the wait.</summary>
    public Task WhenUpgraded(int count) => UpgradeSignal(count - 1).Task;

    /// <summary>
    /// Sends one event of type <paramref name="type"/> on the current events connection. It first waits for the first
    /// upgrade to be recorded: the client's <c>ConnectAsync</c> returns once it reads the 101, which this far end writes
    /// before it records the connection, so a send right after the connect would otherwise find none.
    /// </summary>
    public async Task SendAsync(string type)
    {
        await UpgradeSignal(0).Task.WaitAsync(FirstUpgradeLimit, _stop.Token);
        var json = Encoding.UTF8.GetBytes($$"""{"type":"{{type}}","application":"test-app"}""");
        await Current().Socket.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, _stop.Token);
    }

    /// <summary>Resets the current events connection, with no close frame.</summary>
    public void Drop()
    {
        var current = Current();
        current.Tcp.Client.LingerState = new LingerOption(true, 0);
        current.Tcp.Close();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _server.Stop();
        await _run.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    private Upgraded Current() =>
        Volatile.Read(ref _current) ?? throw new InvalidOperationException("No events connection has been upgraded.");

    private TaskCompletionSource UpgradeSignal(int index)
    {
        lock (_gate)
        {
            while (_upgraded.Count <= index)
                _upgraded.Add(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            return _upgraded[index];
        }
    }

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        List<Task> serving = [];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var connection = await _server.AcceptTcpClientAsync(ct);
                Interlocked.Increment(ref _dials);
                serving.Add(Task.Run(() => ServeAsync(connection, ct), CancellationToken.None));
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
        catch (SocketException)
        {
            // The listener was stopped under the accept.
        }

        foreach (var task in serving)
            await task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task ServeAsync(TcpClient connection, CancellationToken ct)
    {
        using var held = connection;
        var stream = connection.GetStream();
        var request = await ReadHeadAsync(stream, ct);
        var lines = request.Split("\r\n");
        var key = lines
            .Where(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            .Select(line => line["Sec-WebSocket-Key:".Length..].Trim())
            .FirstOrDefault();

        if (key is null)
        {
            await DrainBodyAsync(stream, lines, ct);
            await AnswerRestAsync(stream, lines[0], ct);
            return;
        }

        await WaitToAnswerAsync(ct);
        await WebSocketAudioServer.SendUpgradeResponseAsync(stream, key, ct);
        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
        Volatile.Write(ref _current, new Upgraded(connection, socket));
        var answered = Interlocked.Increment(ref _upgrades);
        UpgradeSignal(answered - 1).TrySetResult();
        await AnswerCloseAsync(socket, ct);
    }

    private async Task AnswerRestAsync(Stream stream, string requestLine, CancellationToken ct)
    {
        lock (_gate)
            _requests.Add(requestLine);

        var (status, body) = Respond(requestLine);
        var content = Encoding.UTF8.GetBytes(body);
        var head = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {status} Status\r\nContent-Type: application/json\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n");
        await WaitToAnswerAsync(ct);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await WaitToAnswerAsync(ct);
        await stream.WriteAsync(content, ct);
        await stream.FlushAsync(ct);
    }

    private async Task WaitToAnswerAsync(CancellationToken ct)
    {
        if (AnswerLatency > TimeSpan.Zero)
        {
            // fence-allow: SIMULATED-WORK — the far end's answer latency, so the client's wait for the answer is pending when it comes
            await Task.Delay(AnswerLatency, ct);
        }
    }

    // A request's body is read before the answer: a connection closed over unread bytes is reset, and the client can then
    // lose an answer that was already on its way.
    private static async Task DrainBodyAsync(Stream stream, string[] head, CancellationToken ct)
    {
        const string ContentLength = "Content-Length:";
        var length = head
            .Where(line => line.StartsWith(ContentLength, StringComparison.OrdinalIgnoreCase))
            .Select(line => int.Parse(line.AsSpan(ContentLength.Length), NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture))
            .FirstOrDefault();
        await stream.ReadExactlyAsync(new byte[length], ct);
    }

    private async Task AnswerCloseAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[256];
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await WaitToAnswerAsync(ct);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct);
                    return;
                }
            }
        }
        catch (WebSocketException)
        {
            // The connection was dropped or aborted, by this far end or by the client.
        }
        catch (IOException)
        {
            // The same, seen from the stream.
        }
        catch (ObjectDisposedException)
        {
            // Dropped under the receive.
        }
    }

    // One byte at a time: an upgraded connection's first frames must stay in the stream for the WebSocket.
    private static async Task<string> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (head.Length < 8192)
        {
            if (await stream.ReadAsync(one, ct) == 0)
                break;

            head.Append((char)one[0]);
            if (head.Length >= 4 && head.ToString(head.Length - 4, 4) == "\r\n\r\n")
                break;
        }

        return head.ToString();
    }

    private sealed record Upgraded(TcpClient Tcp, WebSocket Socket);
}
