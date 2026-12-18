namespace Verbara.Sdk.Enums;

/// <summary>Connection state of an ARI client.</summary>
public enum AriConnectionState
{
    /// <summary>Client created, not yet connected.</summary>
    Initial,
    /// <summary>Connection attempt in progress.</summary>
    Connecting,
    /// <summary>WebSocket connected and receiving events.</summary>
    Connected,
    /// <summary>Connection lost, reconnect loop active.</summary>
    Reconnecting,
    /// <summary>Disconnect requested, cleanup in progress.</summary>
    Disconnecting,
    /// <summary>
    /// Not connected, and nothing reconnects it: its caller ended it or withdrew its connect, or the connection was lost
    /// with <c>AutoReconnect</c> off, whether Asterisk closed it or not. <c>ConnectAsync</c> connects it again unless it was
    /// disposed.
    /// </summary>
    Disconnected,
    /// <summary>Unrecoverable error (auth failure, DNS, max retries).</summary>
    Faulted,
    /// <summary>
    /// The client was built with its events turned off: it has no event connection and will never open one, and its REST
    /// calls work. It reads this from construction until disposal. It says nothing about whether Asterisk is reachable.
    /// </summary>
    RestOnly
}
