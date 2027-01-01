using NATS.Client.Core;

namespace Verbara.Sdk.Push.Nats;

/// <summary>
/// <see cref="INatsPublisher"/> implementation backed by a real
/// <see cref="NatsConnection"/>. Owns the connection lifetime: <c>DisposeAsync</c> closes the
/// connection and does not wait for what the client still holds to be written, so a caller that
/// wants it sent waits for <see cref="ConfirmAsync"/> first.
/// </summary>
internal sealed class NatsConnectionPublisher : INatsPublisher, INatsConfirmingPublisher
{
    private readonly NatsConnection _connection;
    private int _disposed;

    public NatsConnectionPublisher(NatsConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _connection = connection;
    }

    public ValueTask PublishAsync(string subject, byte[] payload, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        // NATS.Client.Core v2 PublishAsync<T>(subject, data, ...) with byte[] uses the default
        // raw serializer — no reflection, AOT-safe. Bytes are written verbatim to the wire.
        return _connection.PublishAsync<byte[]>(subject, payload, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public bool IsConnected => _connection.ConnectionState == NatsConnectionState.Open;

    /// <inheritdoc />
    public (string? ServerId, ulong? ClientId) ConnectionId =>
        _connection.ServerInfo is { } server ? (server.Id, server.ClientId) : default;

    /// <inheritdoc />
    public async ValueTask ConfirmAsync(CancellationToken cancellationToken) =>
        await _connection.PingAsync(cancellationToken).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // No catch here: the bridge's release, its only caller (from a stop, a disposal or its own
        // ending), logs a failed dispose.
        await _connection.DisposeAsync().ConfigureAwait(false);
    }
}
