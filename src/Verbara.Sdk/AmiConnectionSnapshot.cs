using System.Globalization;
using Verbara.Sdk.Enums;

namespace Verbara.Sdk;

/// <summary>
/// An AMI connection's <see cref="State"/> and the number of its current AMI session, read together, as
/// <see cref="IAmiConnection.StateAndSession"/> returns them: a pair the connection held at one instant.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IAmiConnection.State"/> read on its own tells a reader that the connection is
/// <see cref="AmiConnectionState.Connected"/>, not whether it is still the session the reader loaded from. The
/// connection announces a loss and a reconnect on <see cref="IAmiConnection.StateChanged"/> and
/// <see cref="IAmiConnection.Reconnected"/>, whose handlers run later, one at a time; behind a slow handler both can
/// happen before either notice arrives. <see cref="SessionNumber"/> moves on at every new session, at the moment the
/// session becomes <see cref="AmiConnectionState.Connected"/>, whatever has been delivered.
/// </para>
/// <para>
/// A number names a session only within the connection object it was read from: every new connection numbers its first
/// session 1. Compare snapshots of one connection object only, and drop the ones you kept when you replace the
/// connection (for example when a pool removes a server and adds a new one under the same id).
/// </para>
/// <para>
/// Compare two snapshots with <see cref="IsSameLiveSessionAs"/>. Read <see cref="IAmiConnection.StateAndSession"/> once
/// into a local and use both of its properties from that local: reading the member twice, once for each property, is
/// two reads, and the connection can change between them.
/// </para>
/// </remarks>
public readonly struct AmiConnectionSnapshot
{
    /// <summary>Creates a snapshot.</summary>
    /// <param name="state">The connection's state.</param>
    /// <param name="sessionNumber">
    /// The number of the connection's most recent session to reach <see cref="AmiConnectionState.Connected"/>, or
    /// <see langword="null"/> when the connection does not number its sessions.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sessionNumber"/> is negative.</exception>
    public AmiConnectionSnapshot(AmiConnectionState state, long? sessionNumber)
    {
        if (sessionNumber is < 0)
            throw new ArgumentOutOfRangeException(nameof(sessionNumber), sessionNumber, "A session number is never negative.");

        State = state;
        SessionNumber = sessionNumber;
    }

    /// <summary>The connection's state at the instant of the read.</summary>
    public AmiConnectionState State { get; }

    /// <summary>
    /// The number of the connection's most recent AMI session to reach <see cref="AmiConnectionState.Connected"/>, at
    /// the same instant as <see cref="State"/>.
    /// </summary>
    /// <remarks>
    /// <c>0</c> before any session has connected; <c>1</c> once the first has; one more at each later session, whether
    /// the caller's connect or the reconnect loop started it. It does not move while the connection is
    /// <see cref="AmiConnectionState.Reconnecting"/>, <see cref="AmiConnectionState.Connecting"/>,
    /// <see cref="AmiConnectionState.Disconnecting"/> or <see cref="AmiConnectionState.Disconnected"/>: those states keep
    /// the number of the session that came before them.
    /// <para>
    /// <see langword="null"/> when the connection does not number its sessions: an <see cref="IAmiConnection"/> that
    /// does not provide <see cref="IAmiConnection.StateAndSession"/>, a wrapper that does not forward it, or a mock.
    /// Treat it as unknown, never as "the same session".
    /// </para>
    /// </remarks>
    public long? SessionNumber { get; }

    /// <summary>
    /// Whether this snapshot and <paramref name="other"/> were both taken during one live session:
    /// <see langword="true"/> only when both read <see cref="AmiConnectionState.Connected"/> and both carry the same
    /// <see cref="SessionNumber"/>, which is not <see langword="null"/>.
    /// </summary>
    /// <param name="other">Another snapshot of the same connection object; a snapshot of another connection is not
    /// comparable, since every connection numbers its first session 1.</param>
    /// <returns>
    /// <see langword="true"/> when that one session was connected at both reads and no other session started between
    /// them; <see langword="false"/> when either read is not connected, either carries no number, or the numbers
    /// differ — at least one loss and one new session lie between two connected reads with different numbers.
    /// </returns>
    public bool IsSameLiveSessionAs(AmiConnectionSnapshot other) =>
        State == AmiConnectionState.Connected
        && other.State == AmiConnectionState.Connected
        && SessionNumber is { } number
        && other.SessionNumber == number;

    /// <summary>The state and the session number, for logs: for example <c>Connected, session 2</c>.</summary>
    /// <returns>The state, then the session number or <c>session not numbered</c>.</returns>
    public override string ToString() =>
        SessionNumber is { } number
            ? string.Create(CultureInfo.InvariantCulture, $"{State}, session {number}")
            : $"{State}, session not numbered";
}
