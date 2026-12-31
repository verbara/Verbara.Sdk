namespace Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;

using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Ami.Transport;

/// <summary>
/// The SDK's own sockets, with one thing added: <see cref="Seen"/> completes when the connection's reader has been handed
/// a buffer that holds <paramref name="text"/>. A test that must act while a message is still arriving waits for it
/// instead of guessing how long the first part takes.
/// </summary>
public sealed class WatchedSocketFactory(string text) : ISocketConnectionFactory
{
    private readonly PipelineSocketConnectionFactory _inner = new();
    private readonly byte[] _text = Encoding.UTF8.GetBytes(text);
    private readonly TaskCompletionSource _seen = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Seen => _seen.Task;

    public ISocketConnection Create() => new WatchedSocket(_inner.Create(), this);

    public ISocketConnection FromStream(Stream stream) => new WatchedSocket(_inner.FromStream(stream), this);

    private ReadResult Look(ReadResult result)
    {
        if (!_seen.Task.IsCompleted && result.Buffer.ToArray().AsSpan().IndexOf(_text) >= 0)
            _seen.TrySetResult();
        return result;
    }

    private sealed class WatchedSocket(ISocketConnection inner, WatchedSocketFactory owner) : ISocketConnection
    {
        private WatchedReader? _reader;

        public bool IsConnected => inner.IsConnected;

        public PipeReader Input => _reader ??= new WatchedReader(inner.Input, owner);

        public PipeWriter Output => inner.Output;

        public ValueTask ConnectAsync(string hostname, int port, bool useSsl = false, CancellationToken cancellationToken = default) =>
            inner.ConnectAsync(hostname, port, useSsl, cancellationToken);

        public ValueTask CloseAsync(CancellationToken cancellationToken = default) => inner.CloseAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class WatchedReader(PipeReader inner, WatchedSocketFactory owner) : PipeReader
    {
        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            owner.Look(await inner.ReadAsync(cancellationToken).ConfigureAwait(false));

        public override bool TryRead(out ReadResult result)
        {
            if (!inner.TryRead(out result))
                return false;
            owner.Look(result);
            return true;
        }

        public override void AdvanceTo(SequencePosition consumed) => inner.AdvanceTo(consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => inner.AdvanceTo(consumed, examined);

        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);
    }
}
