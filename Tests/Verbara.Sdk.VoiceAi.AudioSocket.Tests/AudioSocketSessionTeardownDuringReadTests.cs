using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// A session's own teardown cancels its lifetime and then closes its transport. When that teardown lands after the
/// read loop has issued its read and before the read reaches the socket, the read meets a closed transport and fails
/// with something other than a cancellation. That failure is the teardown, not a broken transport, so the loop ends
/// without reporting it.
/// </summary>
/// <remarks>
/// Deterministic: the session reads through a stream that runs the session's real teardown inside its first read,
/// before handing the read to the socket's own stream, instead of racing it. A teardown that finishes before the
/// read is issued is not this window: the read then sees the cancelled lifetime and ends as a cancellation.
/// </remarks>
public sealed class AudioSocketSessionTeardownDuringReadTests
{
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("hangup")]
    [InlineData("disposal")]
    public async Task ReadLoop_ShouldEndWithoutReportingATransportFailure_WhenTheTeardownRunsInsideItsRead(string teardown)
    {
        var logger = new TeardownRecordingLogger();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, TestContext.Current.CancellationToken);
        using var accepted = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);

        AudioSocketSession? session = null;
        var transport = new TeardownInsideReadStream(accepted.GetStream(), async () =>
        {
            if (teardown == "hangup")
                await session!.HangupAsync(CancellationToken.None);
            else
                await session!.DisposeAsync();
        });
        session = new AudioSocketSession(
            Guid.NewGuid(),
            accepted,
            PipeReader.Create(transport),
            new AudioSocketOptions().DefaultFormat,
            logger);
        await using var _ = session;
        var hangups = 0;
        session.OnHangup += () => Interlocked.Increment(ref hangups);

        session.StartReadLoop();
        await session.HungUp.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        transport.TeardownRan.Should().BeTrue("the teardown ran inside the read, and that read ended the loop");
        Volatile.Read(ref hangups).Should().Be(1, "the session still ends once and raises its hangup once");
        session.IsConnected.Should().BeFalse("the teardown released the transport");
        logger.Entries.Should().NotContain(
            e => e.Level >= LogLevel.Warning,
            "a read broken by the session's own teardown is that teardown, not a transport that failed");
    }

    /// <summary>
    /// The socket's stream, with the session's teardown run once at the start of the first read: after the pipe
    /// reader has issued the read, before the socket's stream is asked for bytes.
    /// </summary>
    private sealed class TeardownInsideReadStream(NetworkStream inner, Func<ValueTask> teardown) : Stream
    {
        private int _teardownRan;

        public bool TeardownRan => Volatile.Read(ref _teardownRan) == 1;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _teardownRan, 1) == 0)
                await teardown();

            return await inner.ReadAsync(buffer, cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

file sealed record TeardownLogEntry(LogLevel Level, string Message, Exception? Exception);

file sealed class TeardownRecordingLogger : ILogger
{
    private readonly Lock _gate = new();
    private readonly List<TeardownLogEntry> _entries = [];

    public IReadOnlyList<TeardownLogEntry> Entries
    {
        get { lock (_gate) return [.. _entries]; }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_gate)
            _entries.Add(new TeardownLogEntry(logLevel, formatter(state, exception), exception));
    }
}
