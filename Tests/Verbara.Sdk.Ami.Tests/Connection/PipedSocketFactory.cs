using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Verbara.Sdk.Ami.Transport;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// Hands the connection a fresh <see cref="PipedSocket"/> on every <see cref="Create"/>, so a test can
/// play the Asterisk peer of each connect — including the ones the reconnect loop makes on its own.
/// </summary>
internal sealed class PipedSocketFactory : ISocketConnectionFactory
{
    /// <summary>
    /// The <c>ConnectionTimeout</c> and <c>DefaultResponseTimeout</c> of a connection whose timing is not what the test
    /// measures: a limit, never a wait. The SDK's defaults are wall-clock: 5 s for the dial and the whole login, and 2 s for
    /// each answer of that login. On a machine that is swapping, the test process can make almost no progress for longer than
    /// that, and the login over an in-process pipe is then cancelled although nothing is wrong with it. A test of either
    /// timeout sets its own value. A token that bounds a whole test, its login included, uses this limit too.
    /// </summary>
    public static readonly TimeSpan ConnectLimit = TimeSpan.FromMinutes(1);

    /// <summary>One of the short waits <see cref="NextWithinAsync"/> divides its window into.</summary>
    private static readonly TimeSpan WindowSlice = TimeSpan.FromMilliseconds(50);

    private readonly Channel<PipedSocket> _created = Channel.CreateUnbounded<PipedSocket>();
    private readonly Lock _gate = new();
    private readonly List<PipedSocket> _all = [];
    private TaskCompletionSource<PipedSocket> _nextCreated = NewCreatedSignal();
    private bool _refuseConnects;
    private bool _holdConnects;

    /// <summary>
    /// How many sockets accept their connect. Every socket created after them refuses it, as a peer that
    /// is down does, so a test can make every reconnect fail. Unlimited by default.
    /// </summary>
    public int ConnectsAccepted { get; init; } = int.MaxValue;

    /// <summary>
    /// While <see langword="true"/>, every socket created refuses its connect, whatever <see cref="ConnectsAccepted"/>
    /// says. Unlike <see cref="ConnectsAccepted"/> it can be switched back, so a test can refuse the reconnect loop's
    /// attempts and then accept the caller's own connect.
    /// </summary>
    public bool RefuseConnects
    {
        get => Volatile.Read(ref _refuseConnects);
        set => Volatile.Write(ref _refuseConnects, value);
    }

    /// <summary>
    /// While <see langword="true"/>, every socket created holds its connect: the connect completes only when its token is
    /// cancelled or the socket is closed, as a dial to a host that never answers does. A test switches it on once the
    /// sockets it needs connected have been created.
    /// </summary>
    public bool HoldConnects
    {
        get => Volatile.Read(ref _holdConnects);
        set => Volatile.Write(ref _holdConnects, value);
    }

    /// <summary>
    /// Runs inside <see cref="Create"/> for every socket, before the connection receives it, so a test can arm a socket
    /// (<see cref="PipedSocket.DuringFirstDispose"/>) that the connection creates and releases with no pause in between.
    /// </summary>
    public Action<PipedSocket>? OnCreated { get; set; }

    /// <summary>Every socket handed out so far, in creation order.</summary>
    public IReadOnlyList<PipedSocket> Created
    {
        get
        {
            lock (_gate)
            {
                return [.. _all];
            }
        }
    }

    public ISocketConnection Create()
    {
        PipedSocket socket;
        TaskCompletionSource<PipedSocket> created;
        lock (_gate)
        {
            socket = new PipedSocket(refusesConnect: _all.Count >= ConnectsAccepted || RefuseConnects)
            {
                HoldsConnect = HoldConnects,
            };
            _all.Add(socket);
            created = _nextCreated;
            _nextCreated = NewCreatedSignal();
        }

        OnCreated?.Invoke(socket);

        _created.Writer.TryWrite(socket);
        created.TrySetResult(socket);
        return socket;
    }

    public ISocketConnection FromStream(Stream stream) =>
        throw new NotSupportedException("The AMI client only dials out.");

    /// <summary>The next socket the connection creates, in order; waits until it has been created.</summary>
    public ValueTask<PipedSocket> NextAsync(CancellationToken cancellationToken) =>
        _created.Reader.ReadAsync(cancellationToken);

    /// <summary>
    /// The first socket the connection creates after this call, if it creates one within
    /// <paramref name="window"/>; else <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The window is what is being observed, not a hang bound: a socket created inside it is returned,
    /// and <see langword="null"/> means none was. A test that asserts the connection stopped dialling
    /// pairs the window with a positive control, the same setup with nothing ending the connection,
    /// which does see a socket inside the same window.
    /// </para>
    /// <para>
    /// It only watches. It takes nothing from the queue <see cref="NextAsync"/> reads, so a peer task
    /// draining <see cref="NextAsync"/> at the same time still receives every socket. A socket created
    /// before the call is not returned, however long it has waited in that queue.
    /// </para>
    /// <para>
    /// The window is time this process has been running, counted in short waits one after the other. While the process makes
    /// no progress at most one of them runs out, so a stop longer than the whole window does not end it before the
    /// connection has had its share of running time to dial.
    /// </para>
    /// </remarks>
    public async Task<PipedSocket?> NextWithinAsync(TimeSpan window)
    {
        Task<PipedSocket> next;
        lock (_gate)
        {
            next = _nextCreated.Task;
        }

        for (var ran = TimeSpan.Zero; ran < window; ran += WindowSlice)
        {
            try
            {
                return await next.WaitAsync(WindowSlice);
            }
            catch (TimeoutException)
            {
                // Nothing in this slice of the window.
            }
        }

        return null;
    }

    private static TaskCompletionSource<PipedSocket> NewCreatedSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// An in-memory socket whose far end the test drives as the Asterisk peer. It counts its disposals, so
/// a test can assert that the connection released it exactly once.
/// </summary>
/// <remarks>
/// <see cref="CloseAsync"/> and <see cref="DisposeAsync"/> end the stream the connection reads, as
/// <see cref="PipelineSocketConnection"/> does, so the connection's reader loop ends exactly as it does
/// when a real transport is torn down. The peer's writes and that ending share one lock: a peer that
/// answers while the socket closes loses the answer instead of racing the pipe.
/// </remarks>
internal sealed class PipedSocket(bool refusesConnect = false) : ISocketConnection
{
    private readonly Pipe _toConnection = new();
    private readonly Pipe _toPeer = new();
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _connectHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeCount;
    private TaskCompletionSource? _peerReading;
    private bool _outputClosed;
    private IReadOnlyList<string> _unreadAtClose = [];
    private readonly Lock _advanceGate = new();
    private int _advances;
    private TaskCompletionSource _advanced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PipeReader? _input;

    public bool IsConnected => !_closed.IsCancellationRequested;

    /// <summary>Whether this socket refuses its connect, as a peer that is down does.</summary>
    public bool RefusesConnect => refusesConnect;

    /// <summary>
    /// The connection's side of the stream. Every <see cref="PipeReader.AdvanceTo(SequencePosition, SequencePosition)"/>
    /// the connection makes on it is counted, so <see cref="WriteAndAwaitReadAsync"/> can tell when the connection has
    /// examined what the peer wrote.
    /// </summary>
    public PipeReader Input => _input ??= new AdvanceSignalingReader(_toConnection.Reader, this);

    public PipeWriter Output => _toPeer.Writer;

    /// <summary>How many times the connection has disposed this socket.</summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>Completes the first time the connection disposes this socket.</summary>
    public Task Disposed => _disposed.Task;

    /// <summary>
    /// Runs inside the first disposal, before it returns, so a test can make something happen while
    /// the connection is in the middle of releasing this socket. It is not awaited.
    /// </summary>
    public Action? DuringFirstDispose { get; set; }

    /// <summary>
    /// Whether this socket holds its connect until the connect's token is cancelled or the socket is closed, as a dial
    /// to a host that never answers does. Set by <see cref="PipedSocketFactory.HoldConnects"/>.
    /// </summary>
    public bool HoldsConnect { get; init; }

    /// <summary>Completes once the connection is waiting in this socket's held connect.</summary>
    public Task ConnectHeld => _connectHeld.Task;

    public ValueTask ConnectAsync(string hostname, int port, bool useSsl = false,
        CancellationToken cancellationToken = default) =>
        refusesConnect
            ? ValueTask.FromException(new SocketException((int)SocketError.ConnectionRefused))
            : HoldsConnect ? HoldConnectAsync(cancellationToken) : ValueTask.CompletedTask;

    private async ValueTask HoldConnectAsync(CancellationToken cancellationToken)
    {
        using var held = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        _connectHeld.TrySetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, held.Token); // fence-allow: SIMULATED-WORK — a dial that never answers; only its token or the socket's close ends it
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Closed under the dial, as a socket disposed mid-connect is.
            throw new SocketException((int)SocketError.OperationAborted);
        }
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        Close();
        Task reading;
        lock (_gate)
        {
            reading = _peerReading?.Task ?? Task.CompletedTask;
        }

        // Closing cancelled the peer's read. Join it before taking its unread actions and completing
        // its reader: a pipe permits only one reader at a time, including during shutdown.
        await reading;
        lock (_gate)
        {
            if (_outputClosed)
                return;

            _unreadAtClose = TakeUnreadActions();
            _toPeer.Reader.Complete();
            _outputClosed = true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        var first = Interlocked.Increment(ref _disposeCount) == 1;
        await CloseAsync();
        _disposed.TrySetResult();
        if (first)
            DuringFirstDispose?.Invoke();
    }

    private void Close()
    {
        lock (_gate)
        {
            if (_closed.IsCancellationRequested)
                return;

            _closed.Cancel();
            _toConnection.Writer.Complete();
        }
    }

    // ── The peer's side ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The peer closes the socket: the connection's reader sees the stream end, as it does when Asterisk
    /// goes away. The connection still owns the socket and must dispose it.
    /// </summary>
    public void CloseFromPeer() => Close();

    /// <summary>
    /// The stream the connection reads fails with <paramref name="error"/>, as a transport that breaks mid-read does:
    /// the connection's next read throws it instead of seeing the stream end. The socket is closed as by
    /// <see cref="CloseFromPeer"/>; the connection still owns it and must dispose it.
    /// </summary>
    public void FaultFromPeer(Exception error)
    {
        lock (_gate)
        {
            if (_closed.IsCancellationRequested)
                return;

            _closed.Cancel();
            _toConnection.Writer.Complete(error);
        }
    }

    /// <summary>
    /// Reads the next action the connection wrote. Returns <see langword="null"/> once the socket has
    /// been closed; throws <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/>
    /// fires first.
    /// </summary>
    public async Task<string?> ReadActionAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource reading;
        lock (_gate)
        {
            if (_closed.IsCancellationRequested)
                return null;

            reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _peerReading = reading;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        var reader = _toPeer.Reader;
        try
        {
            while (true)
            {
                var result = await reader.ReadAsync(linked.Token);
                var buffer = result.Buffer;
                var text = Encoding.UTF8.GetString(buffer);
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0)
                {
                    reader.AdvanceTo(buffer.GetPosition(end + 4));
                    return text[..(end + 4)];
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
                if (result.IsCompleted)
                    return null;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            lock (_gate)
            {
                _peerReading = null;
                reading.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Takes, without waiting, every complete action the connection wrote that the peer has not read.
    /// </summary>
    /// <remarks>
    /// Once the socket is closed, <see cref="ReadActionAsync"/> returns <see langword="null"/> without reading, so
    /// this is how a test sees what the connection still sent on a session that had already ended. It must not run
    /// while a <see cref="ReadActionAsync"/> is in flight: call it once the peer has stopped reading.
    /// </remarks>
    public IReadOnlyList<string> TakeUnreadActions()
    {
        lock (_gate)
        {
            if (_outputClosed)
            {
                var unread = _unreadAtClose;
                _unreadAtClose = [];
                return unread;
            }
        }

        var reader = _toPeer.Reader;
        if (!reader.TryRead(out var result))
            return [];

        var buffer = result.Buffer;
        var text = Encoding.UTF8.GetString(buffer);
        var actions = new List<string>();
        var consumed = 0;
        while (text.IndexOf("\r\n\r\n", consumed, StringComparison.Ordinal) is var end and >= 0)
        {
            actions.Add(text[consumed..(end + 4)]);
            consumed = end + 4;
        }

        reader.AdvanceTo(buffer.GetPosition(consumed), buffer.End);
        return actions;
    }

    /// <summary>
    /// Reads the next action if one arrives within <paramref name="window"/>, else <see langword="null"/>.
    /// The window is what is being observed: an action that arrives inside it is returned.
    /// </summary>
    public async Task<string?> ReadActionWithinAsync(TimeSpan window)
    {
        using var windowCts = new CancellationTokenSource(window);
        try
        {
            return await ReadActionAsync(windowCts.Token);
        }
        catch (OperationCanceledException) when (windowCts.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Answers an action. Returns <see langword="false"/> when the socket was already closed.</summary>
    public async Task<bool> RespondAsync(string status, string actionId,
        IEnumerable<KeyValuePair<string, string>>? fields = null)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Response: {status}\r\n");
        sb.Append(CultureInfo.InvariantCulture, $"ActionID: {actionId}\r\n");
        foreach (var kv in fields ?? [])
            sb.Append(CultureInfo.InvariantCulture, $"{kv.Key}: {kv.Value}\r\n");
        sb.Append("\r\n");
        return await WriteAsync(sb.ToString());
    }

    /// <summary>
    /// Sends an unsolicited event, as Asterisk does, for example <c>WriteEventAsync("FullyBooted")</c>.
    /// Returns <see langword="false"/> when the socket was already closed.
    /// </summary>
    public Task<bool> WriteEventAsync(string eventType, IEnumerable<KeyValuePair<string, string>>? fields = null)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Event: {eventType}\r\n");
        foreach (var kv in fields ?? [])
            sb.Append(CultureInfo.InvariantCulture, $"{kv.Key}: {kv.Value}\r\n");
        sb.Append("\r\n");
        return WriteAsync(sb.ToString());
    }

    /// <summary>Writes raw text to the connection. Returns <see langword="false"/> when the socket was already closed.</summary>
    public async Task<bool> WriteAsync(string text)
    {
        ValueTask<FlushResult> flush;
        lock (_gate)
        {
            if (_closed.IsCancellationRequested)
                return false;

            _toConnection.Writer.Write(Encoding.UTF8.GetBytes(text));
            flush = _toConnection.Writer.FlushAsync();
        }

        await flush;
        return true;
    }

    /// <summary>
    /// Writes raw text to the connection, then waits until the connection has read and examined it: its next
    /// <c>AdvanceTo</c> after the write. The next piece the peer writes therefore reaches a later read, which is how a
    /// line split by TCP arrives. Call it only while no read of earlier bytes is still being examined (the first write,
    /// or after another call of this method). Returns <see langword="false"/> when the socket was already closed.
    /// </summary>
    public async Task<bool> WriteAndAwaitReadAsync(string text, CancellationToken cancellationToken)
    {
        int before;
        lock (_advanceGate)
        {
            before = _advances;
        }

        if (!await WriteAsync(text))
            return false;

        while (true)
        {
            Task advanced;
            lock (_advanceGate)
            {
                if (_advances > before)
                    return true;

                advanced = _advanced.Task;
            }

            await advanced.WaitAsync(cancellationToken);
        }
    }

    private void OnAdvanced()
    {
        TaskCompletionSource advanced;
        lock (_advanceGate)
        {
            _advances++;
            advanced = _advanced;
            _advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        advanced.TrySetResult();
    }

    /// <summary>Passes every call to the pipe's reader and reports each <c>AdvanceTo</c> to the socket.</summary>
    private sealed class AdvanceSignalingReader(PipeReader inner, PipedSocket socket) : PipeReader
    {
        public override void AdvanceTo(SequencePosition consumed)
        {
            inner.AdvanceTo(consumed);
            socket.OnAdvanced();
        }

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            inner.AdvanceTo(consumed, examined);
            socket.OnAdvanced();
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);

        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            inner.ReadAsync(cancellationToken);

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);
    }

    /// <summary>
    /// Writes raw bytes to the connection, as they were captured. Returns <see langword="false"/> when the socket was
    /// already closed.
    /// </summary>
    public async Task<bool> WriteBytesAsync(ReadOnlyMemory<byte> bytes)
    {
        ValueTask<FlushResult> flush;
        lock (_gate)
        {
            if (_closed.IsCancellationRequested)
                return false;

            _toConnection.Writer.Write(bytes.Span);
            flush = _toConnection.Writer.FlushAsync();
        }

        await flush;
        return true;
    }

    /// <summary>
    /// Plays the peer through the MD5 challenge, the login and the version probe, after a banner the test wrote itself.
    /// </summary>
    public async Task CompleteLoginAfterBannerAsync(CancellationToken cancellationToken)
    {
        var challenge = await ReadActionAsync(cancellationToken) ?? throw ClosedDuringLogin();
        await RespondAsync("Success", ActionIdOf(challenge), [new("Challenge", "abc123")]);

        var login = await ReadActionAsync(cancellationToken) ?? throw ClosedDuringLogin();
        await RespondAsync("Success", ActionIdOf(login), [new("Message", "Authentication accepted")]);

        var coreSettings = await ReadActionAsync(cancellationToken) ?? throw ClosedDuringLogin();
        await RespondAsync("Success", ActionIdOf(coreSettings), [new("AsteriskVersion", "20.0.0")]);
    }

    /// <summary>Plays the peer through the banner, the MD5 challenge, the login and the version probe.</summary>
    public async Task CompleteLoginAsync(CancellationToken cancellationToken)
    {
        await WriteAsync("Asterisk Call Manager/6.0.0\r\n");
        await CompleteLoginAfterBannerAsync(cancellationToken);
    }

    /// <summary>Answers every Ping until the socket closes.</summary>
    public async Task AnswerPingsAsync(CancellationToken cancellationToken)
    {
        while (await ReadActionAsync(cancellationToken) is { } action)
        {
            if (IsPing(action))
                await RespondAsync("Success", ActionIdOf(action));
        }
    }

    public static bool IsPing(string? action) =>
        action is not null && action.StartsWith("Action: Ping\r\n", StringComparison.OrdinalIgnoreCase);

    public static string ActionIdOf(string action)
    {
        var match = Regex.Match(action, @"ActionID:\s*(.+?)\r?\n", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        return match.Success ? match.Groups[1].Value.Trim() : "";
    }

    private static InvalidOperationException ClosedDuringLogin() =>
        new("The connection closed the socket before the login finished.");
}

/// <summary>
/// A logger whose lines a test can wait on: <see cref="Logged"/> completes when a line containing the
/// fragment has been written, which makes a log line a signal instead of something to poll for.
/// </summary>
internal sealed class SignalingLogger<T> : ILogger<T>
{
    private readonly Lock _gate = new();
    private readonly List<(LogLevel Level, string Line)> _entries = [];
    private readonly List<(string Line, Exception Exception)> _exceptions = [];
    private readonly List<(string Fragment, int Times, TaskCompletionSource Signal)> _waiters = [];

    /// <summary>Every line logged so far, with its level, in order.</summary>
    public IReadOnlyList<(LogLevel Level, string Line)> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    /// <summary>Every line logged with an exception so far, with that exception, in order.</summary>
    public IReadOnlyList<(string Line, Exception Exception)> Exceptions
    {
        get
        {
            lock (_gate)
            {
                return [.. _exceptions];
            }
        }
    }

    /// <summary>Completes once a line containing <paramref name="fragment"/> has been logged (already or later).</summary>
    public Task Logged(string fragment) => Logged(fragment, times: 1);

    /// <summary>
    /// Completes once <paramref name="times"/> lines containing <paramref name="fragment"/> have been logged, counting
    /// the ones already logged: the second <c>[LIVE] State loaded</c> is a reload's, when the first was the start's.
    /// </summary>
    public Task Logged(string fragment, int times)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
        lock (_gate)
        {
            if (CountLocked(fragment) >= times)
                return Task.CompletedTask;

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((fragment, times, signal));
            return signal.Task;
        }
    }

    /// <summary>
    /// The lowest level written: <see cref="LogLevel.Information"/> unless a test that waits on a Debug line lowers it.
    /// </summary>
    public LogLevel MinimumLevel { get; init; } = LogLevel.Information;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= MinimumLevel;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var line = formatter(state, exception);
        List<TaskCompletionSource> fired = [];
        lock (_gate)
        {
            _entries.Add((logLevel, line));
            if (exception is not null)
                _exceptions.Add((line, exception));
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                var (fragment, times, signal) = _waiters[i];
                if (line.Contains(fragment, StringComparison.Ordinal) && CountLocked(fragment) >= times)
                {
                    fired.Add(signal);
                    _waiters.RemoveAt(i);
                }
            }
        }

        foreach (var signal in fired)
            signal.TrySetResult();
    }

    private int CountLocked(string fragment) =>
        _entries.Count(entry => entry.Line.Contains(fragment, StringComparison.Ordinal));
}
