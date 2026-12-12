using System.Buffers;
using System.IO.Pipelines;
using System.Net.Security;
using System.Net.Sockets;

namespace Verbara.Sdk.Ami.Transport;

/// <summary>
/// TCP socket connection backed by System.IO.Pipelines for zero-copy I/O.
/// Runs two background pump tasks:
///   - Read pump: socket stream → input PipeWriter (consumed via Input PipeReader)
///   - Write pump: output PipeReader (written via Output PipeWriter) → socket stream
/// </summary>
public sealed class PipelineSocketConnection : ISocketConnection
{
    private const int MinimumBufferSize = 4096;

    private TcpClient? _client;
    private Stream? _stream;
    private Pipe? _inputPipe;
    private Pipe? _outputPipe;
    private CancellationTokenSource? _pumpCts;
    private Task? _readPumpTask;
    private Task? _writePumpTask;
    private volatile bool _disposed;

    public bool IsConnected => !_disposed && (_stream is not null) && (_client?.Connected ?? true);

    public PipeReader Input => _inputPipe?.Reader ?? throw new InvalidOperationException("Not connected");
    public PipeWriter Output => _outputPipe?.Writer ?? throw new InvalidOperationException("Not connected");

    public async ValueTask ConnectAsync(string hostname, int port, bool useSsl = false, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_client is not null)
        {
            throw new InvalidOperationException("Already connected. Call CloseAsync first.");
        }

        _client = new TcpClient { NoDelay = true };
        await _client.ConnectAsync(hostname, port, cancellationToken).ConfigureAwait(false);

        Stream stream = _client.GetStream();

        if (useSsl)
        {
            var sslStream = new SslStream(stream, leaveInnerStreamOpen: false);
            await sslStream.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = hostname },
                cancellationToken).ConfigureAwait(false);
            stream = sslStream;
        }

        _stream = stream;

        var pipeOptions = new PipeOptions(
            pool: MemoryPool<byte>.Shared,
            minimumSegmentSize: MinimumBufferSize,
            pauseWriterThreshold: 1024 * 1024,
            resumeWriterThreshold: 512 * 1024,
            readerScheduler: PipeScheduler.Inline,
            writerScheduler: PipeScheduler.Inline,
            useSynchronizationContext: false);

        _inputPipe = new Pipe(pipeOptions);
        _outputPipe = new Pipe(pipeOptions);
        // The connect token bounds the TCP connect and the TLS handshake above, and nothing after them.
        // The pumps run on a source this connection owns, which only CloseAsync and DisposeAsync cancel;
        // a source linked to the connect token would stop both pumps in silence when that token is
        // cancelled after the connect returned, with IsConnected still true.
        _pumpCts = new CancellationTokenSource();

        var token = _pumpCts.Token;
        _readPumpTask = Task.Run(() => ReadPumpAsync(_stream, _inputPipe.Writer, token), CancellationToken.None);
        _writePumpTask = Task.Run(() => WritePumpAsync(_stream, _outputPipe.Reader, token), CancellationToken.None);
    }

    /// <summary>
    /// Reads from the network stream and writes into the input pipe.
    /// The AMI protocol reader consumes from Input (the pipe's Reader side).
    /// </summary>
    private static async Task ReadPumpAsync(Stream stream, PipeWriter writer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var memory = writer.GetMemory(MinimumBufferSize);
                var bytesRead = await stream.ReadAsync(memory, ct).ConfigureAwait(false);

                if (bytesRead == 0)
                {
                    // Remote closed the connection
                    break;
                }

                writer.Advance(bytesRead);

                var result = await writer.FlushAsync(ct).ConfigureAwait(false);
                if (result.IsCompleted || result.IsCanceled)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (IOException)
        {
            // Socket closed / network error
        }
        catch (SocketException)
        {
            // Connection reset
        }
        finally
        {
            await writer.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads from the output pipe and writes to the network stream.
    /// The AMI protocol writer writes into Output (the pipe's Writer side).
    /// </summary>
    private static async Task WritePumpAsync(Stream stream, PipeReader reader, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await reader.ReadAsync(ct).ConfigureAwait(false);
                var buffer = result.Buffer;

                if (buffer.IsEmpty && result.IsCompleted)
                {
                    break;
                }

                foreach (var segment in buffer)
                {
                    await stream.WriteAsync(segment, ct).ConfigureAwait(false);
                }

                await stream.FlushAsync(ct).ConfigureAwait(false);
                reader.AdvanceTo(buffer.End);

                if (result.IsCompleted || result.IsCanceled)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (IOException)
        {
            // Socket closed / network error
        }
        catch (SocketException)
        {
            // Connection reset
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        if (_pumpCts is not null)
        {
            await _pumpCts.CancelAsync().ConfigureAwait(false);
        }

        // Complete pipes to unblock any pending reads/writes. Best effort: the pumps own the other
        // ends and may be completing them concurrently; they were cancelled above either way.
        try { _inputPipe?.Writer.Complete(); }
        catch (InvalidOperationException) { /* Read pump already completing its writer. */ }
        try { _outputPipe?.Reader.Complete(); }
        catch (InvalidOperationException) { /* Write pump already completing its reader. */ }

        // Wait for pump tasks to finish
        if (_readPumpTask is not null)
        {
            await _readPumpTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (_writePumpTask is not null)
        {
            await _writePumpTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (_stream is not null)
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
            _stream = null;
        }

        _client?.Dispose();
        _client = null;

        _pumpCts?.Dispose();
        _pumpCts = null;

        _inputPipe = null;
        _outputPipe = null;
        _readPumpTask = null;
        _writePumpTask = null;
    }

    /// <summary>
    /// Create a PipelineSocketConnection from an already-connected stream.
    /// Used by the AGI server for accepted connections and for testing.
    /// </summary>
    public static PipelineSocketConnection FromStream(Stream stream)
    {
        var conn = new PipelineSocketConnection { _stream = stream };

        var pipeOptions = new PipeOptions(
            pool: MemoryPool<byte>.Shared,
            minimumSegmentSize: MinimumBufferSize,
            pauseWriterThreshold: 1024 * 1024,
            resumeWriterThreshold: 512 * 1024,
            readerScheduler: PipeScheduler.Inline,
            writerScheduler: PipeScheduler.Inline,
            useSynchronizationContext: false);

        conn._inputPipe = new Pipe(pipeOptions);
        conn._outputPipe = new Pipe(pipeOptions);
        conn._pumpCts = new CancellationTokenSource();

        var token = conn._pumpCts.Token;
        conn._readPumpTask = Task.Run(() => ReadPumpAsync(stream, conn._inputPipe.Writer, token), CancellationToken.None);
        conn._writePumpTask = Task.Run(() => WritePumpAsync(stream, conn._outputPipe.Reader, token), CancellationToken.None);

        return conn;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await CloseAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Default factory for PipelineSocketConnection instances.
/// </summary>
public sealed class PipelineSocketConnectionFactory : ISocketConnectionFactory
{
    public ISocketConnection Create() => new PipelineSocketConnection();

    public ISocketConnection FromStream(Stream stream) => PipelineSocketConnection.FromStream(stream);
}
