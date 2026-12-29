using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;

namespace Verbara.Sdk.TestInfrastructure.Ami;

/// <summary>
/// An AMI session with no SDK in between, for a test that measures Asterisk itself: it writes text exactly as given,
/// in UTF-8, and reads every message Asterisk sends, in order.
/// </summary>
/// <remarks>
/// <para>
/// A background read takes messages off the socket as they arrive, numbers them and queues them, so <see cref="Seen"/>
/// and the sequence numbers do not depend on when the test reads. The methods that return messages take them from that
/// queue, on the caller's task.
/// </para>
/// <para>
/// The token given to <see cref="OpenAsync"/>, and the deadline when there is one, bound every wait of the session: a
/// hung Asterisk ends the test with <see cref="OperationCanceledException"/>. A session Asterisk ended throws
/// <see cref="IOException"/> once every message received before the end has been read.
/// </para>
/// </remarks>
public sealed class RawAmiSession : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly RawAmiArrivalOrder _order;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _bound;
    private readonly CancellationTokenSource _stopped = new();
    private readonly TaskCompletionSource<string?> _banner = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<RawAmiMessage> _unread = Channel.CreateUnbounded<RawAmiMessage>();
    private readonly Lock _gate = new();
    private readonly List<RawAmiMessage> _seen = [];
    private readonly Task _reading;
    private int _lastId;

    private RawAmiSession(TcpClient client, RawAmiArrivalOrder? order, Action<string>? log, TimeSpan? deadline,
        CancellationToken cancellationToken)
    {
        _client = client;
        _order = order ?? new RawAmiArrivalOrder();
        _log = log;
        _bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (deadline is { } limit)
            _bound.CancelAfter(limit);
        _reading = ReadAsync(_stopped.Token);
    }

    /// <summary>Every message received so far, in order, whether or not the test has read it.</summary>
    public IReadOnlyList<RawAmiMessage> Seen
    {
        get
        {
            lock (_gate)
            {
                return [.. _seen];
            }
        }
    }

    /// <summary>Connects, and sends nothing.</summary>
    /// <param name="host">The host to dial.</param>
    /// <param name="port">The port to dial.</param>
    /// <param name="cancellationToken">Bounds the connect and every later wait of the session.</param>
    /// <param name="order">Numbers the messages; share one between sessions to compare their arrivals.</param>
    /// <param name="log">Receives a transcript line for each write and each message read, but never a login's text.</param>
    /// <param name="deadline">One overall limit for the session, counted from the connect.</param>
    public static async Task<RawAmiSession> OpenAsync(string host, int port, CancellationToken cancellationToken,
        RawAmiArrivalOrder? order = null, Action<string>? log = null, TimeSpan? deadline = null)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(host, port, cancellationToken);
            return new RawAmiSession(client, order, log, deadline, cancellationToken);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>A fresh ActionID.</summary>
    public string NextId() => "raw" + (++_lastId).ToString(CultureInfo.InvariantCulture);

    /// <summary>The first line Asterisk sent. Reading it is optional, and it is never part of a message.</summary>
    public async Task<string> ReadBannerAsync()
    {
        var banner = await _banner.Task.WaitAsync(_bound.Token) ?? throw Ended();
        _log?.Invoke("<< " + banner);
        return banner;
    }

    /// <summary>
    /// Logs in with the plain-text secret, without waiting for the banner first; returns Asterisk's answer. A refused
    /// login throws.
    /// </summary>
    public async Task<RawAmiMessage> LoginAsync(string user, string secret, bool events = true)
    {
        (string, string)[] fields = events
            ? [("Username", user), ("Secret", secret)]
            : [("Username", user), ("Secret", secret), ("Events", "off")];
        var answer = await AskAsync("Login", "login", log: false, fields);
        return string.Equals(answer.Response.Get("Response"), "Success", StringComparison.OrdinalIgnoreCase)
            ? answer.Response
            : throw new InvalidOperationException($"Asterisk refused the login of {user}: {answer.Response.Get("Message")}");
    }

    /// <summary>Writes the text as given, in one write.</summary>
    public Task WriteAsync(string text) => WriteAsync(text, log: true);

    /// <summary>
    /// Sends the action and reads until its answer is complete: the response, and when the response opens a list, every
    /// event up to the list's completion event. Messages for anything else are skipped, and kept in <see cref="Seen"/>.
    /// </summary>
    public Task<RawAmiAnswer> AskAsync(string action, string actionId, params (string Key, string Value)[] fields) =>
        AskAsync(action, actionId, log: true, fields);

    /// <summary>
    /// Writes the text as given and returns the first message that carries <paramref name="actionId"/>; earlier ones are
    /// skipped.
    /// </summary>
    public async Task<RawAmiMessage> SendAsync(string text, string actionId)
    {
        await WriteAsync(text);
        while (true)
        {
            var message = await NextAsync();
            if (string.Equals(message.Get("ActionID"), actionId, StringComparison.Ordinal))
                return message;
        }
    }

    /// <summary>
    /// Writes a <c>Ping</c> with a fresh ActionID and returns every response that arrived before its <c>Pong</c>, in
    /// order; the <c>Pong</c> itself is checked and not returned, and events are skipped.
    /// </summary>
    public async Task<IReadOnlyList<RawAmiMessage>> ReadUntilFenceAsync()
    {
        var fence = "fence-" + NextId();
        await WriteAsync($"Action: Ping\r\nActionID: {fence}\r\n\r\n");
        var before = new List<RawAmiMessage>();
        while (true)
        {
            var message = await NextAsync();
            if (!message.IsResponse)
                continue;

            if (!string.Equals(message.Get("ActionID"), fence, StringComparison.Ordinal))
            {
                before.Add(message);
                continue;
            }

            return string.Equals(message.Get("Ping"), "Pong", StringComparison.Ordinal)
                ? before
                : throw new InvalidOperationException($"The fence Ping was not answered with a Pong: {message}");
        }
    }

    /// <summary>The first event named <paramref name="name"/> this session received, already or from now on.</summary>
    public async Task<RawAmiMessage> WaitForEventAsync(string name)
    {
        while (true)
        {
            if (Seen.FirstOrDefault(message => message.IsEvent(name)) is { } found)
                return found;

            await NextAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopped.CancelAsync();
        _client.Dispose();
        await _reading;
        _stopped.Dispose();
        _bound.Dispose();
    }

    private static IOException Ended(Exception? cause = null) => new("Asterisk ended the raw AMI session.", cause);

    private async Task WriteAsync(string text, bool log)
    {
        if (log)
            _log?.Invoke(">> " + RawAmiMessage.Clip(text));
        await _client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(text), _bound.Token);
    }

    private async Task<RawAmiAnswer> AskAsync(string action, string actionId, bool log, (string Key, string Value)[] fields)
    {
        var text = new StringBuilder();
        text.Append("Action: ").Append(action).Append("\r\nActionID: ").Append(actionId).Append("\r\n");
        foreach (var (key, value) in fields)
            text.Append(key).Append(": ").Append(value).Append("\r\n");

        text.Append("\r\n");
        await WriteAsync(text.ToString(), log);

        RawAmiMessage? response = null;
        var events = new List<RawAmiMessage>();
        while (true)
        {
            var message = await NextAsync();
            if (!string.Equals(message.Get("ActionID"), actionId, StringComparison.Ordinal))
                continue;

            if (message.Get("Response") is { } status)
            {
                response = message;
                var opensAList = string.Equals(status, "Success", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(message.Get("EventList"), "start", StringComparison.OrdinalIgnoreCase);
                if (!opensAList)
                    return new RawAmiAnswer(response, events);
            }
            else if (response is not null && message.Get("Event") is { } name)
            {
                events.Add(message);
                if (name.EndsWith("Complete", StringComparison.OrdinalIgnoreCase))
                    return new RawAmiAnswer(response, events);
            }
        }
    }

    private async Task<RawAmiMessage> NextAsync()
    {
        try
        {
            var message = await _unread.Reader.ReadAsync(_bound.Token);
            _log?.Invoke("<< " + message);
            return message;
        }
        catch (ChannelClosedException ex)
        {
            // The background read completes the queue when Asterisk ends the session.
            throw Ended(ex);
        }
    }

    private async Task ReadAsync(CancellationToken stopped)
    {
        var pending = new List<byte>();
        var lines = new List<string>();
        var buffer = new byte[64 * 1024];
        try
        {
            while (await _client.GetStream().ReadAsync(buffer, stopped) is var count and > 0)
            {
                pending.AddRange(buffer.AsSpan(0, count));
                var consumed = 0;
                while (CollectionsMarshal.AsSpan(pending)[consumed..].IndexOf("\r\n"u8) is var end and >= 0)
                {
                    // Decoded a whole line at a time, so a character split between two reads stays one character.
                    var line = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(pending).Slice(consumed, end));
                    consumed += end + 2;
                    ReceiveLine(line, lines);
                }

                pending.RemoveRange(0, consumed);
            }
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested)
        {
            // The session was disposed.
        }
        catch (IOException)
        {
            // Asterisk reset the session: it has ended, which the queue's completion reports.
        }
        catch (ObjectDisposedException)
        {
            // The session was disposed under a pending read.
        }
        finally
        {
            _banner.TrySetResult(null);
            _unread.Writer.TryComplete();
        }
    }

    private void ReceiveLine(string line, List<string> lines)
    {
        if (_banner.TrySetResult(line))
            return;

        if (line.Length > 0)
        {
            lines.Add(line);
            return;
        }

        if (lines.Count == 0)
            return;

        var message = new RawAmiMessage(_order.Next(), [.. lines]);
        lines.Clear();
        lock (_gate)
        {
            _seen.Add(message);
        }

        _unread.Writer.TryWrite(message);
    }
}
