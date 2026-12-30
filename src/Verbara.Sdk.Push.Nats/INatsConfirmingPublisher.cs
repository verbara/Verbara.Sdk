namespace Verbara.Sdk.Push.Nats;

/// <summary>
/// What a stop of the bridge asks of its publisher before it closes the connection. It is a separate,
/// internal interface because <see cref="INatsPublisher"/> is public and a new member there would break
/// its implementers. A publisher that does not implement this one counts as not connected.
/// </summary>
internal interface INatsConfirmingPublisher
{
    /// <summary>Whether the client has a connection to the broker now.</summary>
    bool IsConnected { get; }

    /// <summary>
    /// The connection the client has, as the server named it. The server gives each connection its own
    /// client id, so two equal values mean that no reconnect came between the two reads.
    /// </summary>
    (string? ServerId, ulong? ClientId) ConnectionId { get; }

    /// <summary>
    /// Completes when the broker has answered. It answers in order, so it has then read everything it was
    /// handed before on the same connection.
    /// </summary>
    ValueTask ConfirmAsync(CancellationToken cancellationToken);
}
