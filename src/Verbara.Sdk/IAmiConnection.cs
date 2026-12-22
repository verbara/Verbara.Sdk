using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Enums;

namespace Verbara.Sdk;

/// <summary>
/// Represents an async connection to the Asterisk Manager Interface (AMI).
/// </summary>
public interface IAmiConnection : IAsyncDisposable
{
    /// <summary>Current connection state.</summary>
    AmiConnectionState State { get; }

    /// <summary>
    /// <see cref="State"/> and the number of the current AMI session, read together and synchronously: a pair the
    /// connection held at one instant.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A reader that loaded something while the connection was <see cref="AmiConnectionState.Connected"/> keeps the
    /// snapshot it read then, and later compares a new read with
    /// <see cref="AmiConnectionSnapshot.IsSameLiveSessionAs"/>: <see langword="true"/> means the same session is still
    /// live and none started in between; <see langword="false"/> means the connection is not connected now, or it lost
    /// that session and connected another, whether or not <see cref="StateChanged"/> and <see cref="Reconnected"/> have
    /// been delivered yet. Unlike those notices, whose handlers run on a queue, the snapshot is true at the moment it is
    /// read. Read the member once into a local and use both of its properties from that local.
    /// </para>
    /// <para>
    /// The number belongs to this connection object: every new connection numbers its first session 1, so snapshots of
    /// two connections are not comparable. A consumer that replaces the connection drops the snapshots it kept.
    /// </para>
    /// <para>
    /// <b>Default implementation.</b> An implementation of this interface that does not provide it answers its
    /// <see cref="State"/> with a <see cref="AmiConnectionSnapshot.SessionNumber"/> of <see langword="null"/>: it does
    /// not number its sessions, and no two of its snapshots are the same live session. The SDK's AMI connection numbers
    /// them. A wrapper or decorator whose inner connection is fixed for its whole life forwards the inner connection's
    /// snapshot. A wrapper that can switch to another inner connection does not forward it as its own: across the
    /// switch two different connections can both read <see cref="AmiConnectionState.Connected"/> with session 1; it
    /// keeps the default, or tells its callers which connection a snapshot came from. A proxy or a
    /// mock (such as an NSubstitute substitute) does not run a default member's body: unconfigured, it answers
    /// <see cref="AmiConnectionState.Initial"/> with no number.
    /// </para>
    /// </remarks>
    AmiConnectionSnapshot StateAndSession => new(State, sessionNumber: null);

    /// <summary>Asterisk server version detected after login.</summary>
    string? AsteriskVersion { get; }

    /// <summary>Connect and authenticate to the Asterisk AMI.</summary>
    /// <remarks>
    /// A connect that fails — a refused dial, a banner that is not Asterisk's, a rejected login, a timeout, or the
    /// caller's own cancellation — releases what it acquired and leaves <see cref="State"/> at
    /// <see cref="AmiConnectionState.Disconnected"/> before its exception reaches the caller, unchanged; the connection
    /// can be connected again. A connect overtaken by the caller's <c>DisconnectAsync</c> or <c>DisposeAsync</c> yields to
    /// that ending and throws <see cref="System.OperationCanceledException"/>. The token cancels the connect; it has no
    /// authority over the session once the connect has returned, which ends with <c>DisconnectAsync</c> or
    /// <c>DisposeAsync</c>.
    /// <para>
    /// An implementation may wait, before it connects, for the release of a session the connection lost on its own and
    /// is still ending. The SDK's connection does, bounded by its <c>ConnectionTimeout</c> option, the caller's token and
    /// the caller's own ending; it never waits inside its own event dispatch. A connect still waiting for that release
    /// when the caller's <c>DisconnectAsync</c> or <c>DisposeAsync</c> lands throws
    /// <see cref="System.ObjectDisposedException"/> at once.
    /// </para>
    /// </remarks>
    /// <exception cref="System.InvalidOperationException">
    /// The connection has a live session: <see cref="State"/> reads <see cref="AmiConnectionState.Connected"/>,
    /// <see cref="AmiConnectionState.Reconnecting"/> or <see cref="AmiConnectionState.Connecting"/>. Nothing is dialled
    /// and the session goes on; a lost connection reconnects on its own.
    /// </exception>
    /// <exception cref="System.ArgumentOutOfRangeException">
    /// The configured connect timeout cannot bound a connect: the SDK's connection rejects a <c>ConnectionTimeout</c>
    /// that is zero, negative or infinite, including one changed after construction, naming that option, before it
    /// waits, dials or writes a state.
    /// </exception>
    /// <exception cref="System.ArgumentException">
    /// The configured username contains a line break (CR or LF), which would split the login action
    /// into several on the wire, or a NUL, at which Asterisk would cut it; or the line <c>Username: </c> and the
    /// username is longer than 1022 UTF-8 bytes, the most Asterisk reads in one header line. The login action is not
    /// sent.
    /// </exception>
    ValueTask ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>Send an action and wait for the response.</summary>
    /// <exception cref="System.ArgumentException">
    /// The action's ActionID, or a key or value among the fields it serializes to, contains a line
    /// break (CR or LF), which would split one action into several on the wire, or a NUL, at which Asterisk would
    /// silently cut the value and still run the action; or one of the action's header lines (key, <c>": "</c> and
    /// value, CRLF not counted) is longer than 1022 UTF-8 bytes, the most Asterisk 22.12.0, 23.6.0 and 24.0.0 read in
    /// one line; or the action has more than 128 header lines, Action and ActionID included, the most those versions
    /// read in one message. Nothing of the action
    /// is sent, no response is awaited, and the connection stays usable. The message names the field
    /// but never includes its value.
    /// The same exception, thrown the same way, refuses an action of a type the SDK does not declare, such as a
    /// consumer's own <see cref="ManagerAction"/> subclass, and names that type: the SDK never writes an action
    /// under a name guessed from its class name. Send such an action as a <c>RawAction</c>
    /// (<c>Verbara.Sdk.Ami.Actions</c>), built from its AMI action name and its fields.
    /// </exception>
    /// <exception cref="AsteriskException">
    /// An <c>AmiNotConnectedException</c>, naming the connection's state: the connection is not connected when the call
    /// is made, or no longer is when its turn to write comes (a loss, or the caller's <c>DisconnectAsync</c> or
    /// <c>DisposeAsync</c>, began while it waited); the transport was released while the action was being written; or
    /// the connection's ending (the caller's, or a loss it will not come back from) abandoned the response the call was
    /// waiting for. The caller's own <paramref name="cancellationToken"/> still ends the call with its
    /// <see cref="System.OperationCanceledException"/>.
    /// </exception>
    ValueTask<ManagerResponse> SendActionAsync(ManagerAction action, CancellationToken cancellationToken = default);

    /// <summary>Send an action and wait for a typed response.</summary>
    /// <exception cref="System.ArgumentException">
    /// The action's ActionID, or a key or value among the fields it serializes to, contains a line
    /// break (CR or LF), which would split one action into several on the wire, or a NUL, at which Asterisk would
    /// silently cut the value and still run the action; or one of the action's header lines (key, <c>": "</c> and
    /// value, CRLF not counted) is longer than 1022 UTF-8 bytes, the most Asterisk 22.12.0, 23.6.0 and 24.0.0 read in
    /// one line; or the action has more than 128 header lines, Action and ActionID included, the most those versions
    /// read in one message. Nothing of the action
    /// is sent, no response is awaited, and the connection stays usable. The message names the field
    /// but never includes its value.
    /// The same exception, thrown the same way, refuses an action of a type the SDK does not declare, such as a
    /// consumer's own <see cref="ManagerAction"/> subclass, and names that type: the SDK never writes an action
    /// under a name guessed from its class name. Send such an action as a <c>RawAction</c>
    /// (<c>Verbara.Sdk.Ami.Actions</c>), built from its AMI action name and its fields.
    /// </exception>
    /// <exception cref="AsteriskException">
    /// An <c>AmiNotConnectedException</c>, naming the connection's state: the connection is not connected when the call
    /// is made, or no longer is when its turn to write comes (a loss, or the caller's <c>DisconnectAsync</c> or
    /// <c>DisposeAsync</c>, began while it waited); the transport was released while the action was being written; or
    /// the connection's ending (the caller's, or a loss it will not come back from) abandoned the response the call was
    /// waiting for. The caller's own <paramref name="cancellationToken"/> still ends the call with its
    /// <see cref="System.OperationCanceledException"/>.
    /// </exception>
    ValueTask<TResponse> SendActionAsync<TResponse>(ManagerAction action, CancellationToken cancellationToken = default)
        where TResponse : ManagerResponse;

    /// <summary>Send an event-generating action and stream the resulting events.</summary>
    /// <remarks>
    /// <para>
    /// The sequence holds the events that carry the action's ActionID, and ends when Asterisk ends the action: at an
    /// event whose name ends in <c>Complete</c>, which marks the end of a list and is not yielded; at the
    /// <c>OriginateResponse</c> of an asynchronous <c>Originate</c>, which is the originate's outcome and is yielded
    /// before the sequence ends; or at the <c>Response: Error</c> with which Asterisk refuses the action. It also ends
    /// when the connection's session ends first. Otherwise the connection's event timeout
    /// (<c>AmiConnectionOptions.DefaultEventTimeout</c> on <c>AmiConnection</c>) ends it with an
    /// <see cref="System.OperationCanceledException"/>.
    /// </para>
    /// <para>
    /// An event is a message with an <c>Event</c> header, whether or not it also carries a <c>Response</c> header, as
    /// <c>OriginateResponse</c> does: it is delivered as an event, never taken for the action's response.
    /// </para>
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// Surfaced by the first <c>MoveNextAsync</c> of the returned sequence: the action's ActionID, or
    /// a key or value among the fields it serializes to, contains a line break (CR or LF), which would
    /// split one action into several on the wire, or a NUL, at which Asterisk would silently cut the value and still
    /// run the action; or one of the action's header lines (key, <c>": "</c> and value, CRLF not counted) is longer
    /// than 1022 UTF-8 bytes, the most Asterisk 22.12.0, 23.6.0 and 24.0.0 read in one line; or the action has more
    /// than 128 header lines, Action and ActionID included, the most those versions read in one message. Nothing of
    /// the action is sent, no events are
    /// awaited, and the connection stays usable. The message names the field but never includes its
    /// value.
    /// The same exception, thrown the same way, refuses an action of a type the SDK does not declare, such as a
    /// consumer's own <see cref="ManagerAction"/> subclass, and names that type: the SDK never writes an action
    /// under a name guessed from its class name. Send such an action as a <c>RawAction</c>
    /// (<c>Verbara.Sdk.Ami.Actions</c>), built from its AMI action name and its fields.
    /// </exception>
    /// <exception cref="AsteriskException">
    /// Surfaced by the first <c>MoveNextAsync</c> of the returned sequence: an <c>AmiNotConnectedException</c>, naming
    /// the connection's state, when the connection is not connected, no longer is when its turn to write comes (a loss,
    /// or the caller's <c>DisconnectAsync</c> or <c>DisposeAsync</c>, began while it waited), or its transport was
    /// released while the action was being written. A session that ends after the action was written ends the sequence
    /// instead, with the events received so far.
    /// </exception>
    IAsyncEnumerable<ManagerEvent> SendEventGeneratingActionAsync(
        ManagerAction action, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether this connection reports, on an <see cref="EventActionOutcome"/>, how an event-generating action ended:
    /// <see langword="true"/> when
    /// <see cref="SendEventGeneratingActionAsync(ManagerAction, EventActionOutcome, CancellationToken)"/> writes the
    /// outcome once the sequence has ended on its own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The SDK's AMI connection answers <see langword="true"/>. The default is <see langword="false"/>: an implementation
    /// that does not provide it cannot say how an action ended. A wrapper or decorator around another connection forwards
    /// the inner connection's answer together with the outcome overload, or forwards neither.
    /// </para>
    /// <para>
    /// Read it before calling the outcome overload. A proxy or a mock (such as an NSubstitute substitute) does not run a
    /// default member's body: an unconfigured substitute answers <see langword="false"/> here, which is the truth for it,
    /// and its outcome overload yields whatever it was configured to yield — nothing, when only the plain overload was
    /// configured. A caller that reads <see langword="false"/> calls
    /// <see cref="SendEventGeneratingActionAsync(ManagerAction, CancellationToken)"/> instead.
    /// </para>
    /// </remarks>
    bool ReportsEventActionOutcome => false;

    /// <summary>
    /// <see cref="SendEventGeneratingActionAsync(ManagerAction, CancellationToken)"/>, which also writes to
    /// <paramref name="outcome"/> how the action ended, once its sequence has ended on its own, when this connection
    /// <see cref="ReportsEventActionOutcome">reports it</see>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A refusal (<c>Response: Error</c>), the end of the session before the action completed, and an empty answer all
    /// end the sequence the same way, with the events received so far and no error. A connection that reports the
    /// outcome sets <see cref="EventActionOutcome.Reported"/> and, with it, <see cref="EventActionOutcome.Rejection"/>
    /// and <see cref="EventActionOutcome.SessionEnded"/>, so the caller can tell them apart. Neither is set when Asterisk
    /// completed the action.
    /// </para>
    /// <para>
    /// The default implementation only forwards: it returns the plain overload's sequence and writes nothing on
    /// <paramref name="outcome"/>, which stays not <see cref="EventActionOutcome.Reported"/>. A proxy or mock does not
    /// run this body at all, so read <see cref="ReportsEventActionOutcome"/> first and, when it is
    /// <see langword="false"/>, call the plain overload.
    /// </para>
    /// </remarks>
    /// <param name="action">The action to send.</param>
    /// <param name="outcome">Receives how the action ended; <see langword="null"/> for a caller that does not ask.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <exception cref="System.ArgumentException">As for <see cref="SendEventGeneratingActionAsync(ManagerAction, CancellationToken)"/>.</exception>
    /// <exception cref="AsteriskException">As for <see cref="SendEventGeneratingActionAsync(ManagerAction, CancellationToken)"/>.</exception>
    IAsyncEnumerable<ManagerEvent> SendEventGeneratingActionAsync(
        ManagerAction action, EventActionOutcome? outcome, CancellationToken cancellationToken = default) =>
        SendEventGeneratingActionAsync(action, cancellationToken);

    /// <summary>Subscribe to all AMI events via IObservable.</summary>
    /// <remarks>
    /// <para>
    /// <b>Lifetime.</b> On the SDK's AMI connection an observer stays subscribed across sessions: a loss and the
    /// reconnect that follows it neither remove it nor end it, and it receives the reconnected session's events after
    /// the lost session's. The connection never calls <see cref="IObserver{T}.OnCompleted"/> or
    /// <see cref="IObserver{T}.OnError"/>; only disposing the returned subscription removes the observer.
    /// </para>
    /// <para>
    /// <b>An implementation of your own.</b> One that does end its observers when a session ends must do so before it
    /// raises <see cref="Reconnected"/> for the session that follows. <c>VerbaraServer</c> subscribes again on
    /// <see cref="Reconnected"/> only when the observer it holds has already been completed or failed; an observer still
    /// open at that moment is taken to be still streaming. A stream ended after <see cref="Reconnected"/> therefore leaves
    /// the server on a dead subscription, hearing no events, until the next reconnect.
    /// </para>
    /// </remarks>
    IDisposable Subscribe(IObserver<ManagerEvent> observer);

    /// <summary>
    /// Subscribes an event handler that also receives a token asking it to stop when the caller ends the connection.
    /// Disposing the returned subscription removes the handler; a second disposal does nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The token.</b> On the SDK's AMI connection the token is cancelled when the caller ends the connection with
    /// <see cref="DisconnectAsync"/> or <c>DisposeAsync</c>, and by nothing else: not by a loss nobody asked for, not by
    /// a reconnect, not by a give-up. It is cancelled before the ending waits for the dispatch in progress, and stays
    /// cancelled. The ending still waits for that dispatch: the token asks the handler to stop, it does not abandon
    /// it, so a handler that ignores it holds the ending as an <see cref="OnEvent"/> handler does. A handler that ends
    /// in <see cref="OperationCanceledException"/> after the caller's ending has cancelled its token is not reported as
    /// a fault; any other failure is logged and counted as an <see cref="OnEvent"/> handler's is.
    /// </para>
    /// <para>
    /// <b>Order.</b> Every handler, subscribed through <see cref="OnEvent"/> or through this overload, is called in the
    /// order it subscribed; every one is called before any is awaited, and the next event is delivered only after all of
    /// them have returned. A handler whose subscription is disposed while an event is being dispatched can still be
    /// called for that event.
    /// </para>
    /// <para>
    /// <b>Default implementation.</b> An implementation of this interface that does not provide this overload — a
    /// wrapper that forwards only the other members, say — subscribes the handler through its own
    /// <see cref="OnEvent"/> and calls it with a token that is never cancelled: nothing it delivers is lost, but the
    /// handler is never asked to stop. A wrapper that wants the token forwards this overload to the inner connection.
    /// A proxy or a mock (such as an NSubstitute substitute) does not run a default member's body: it delivers nothing
    /// to the handler and returns whatever it was configured to return.
    /// </para>
    /// </remarks>
    /// <param name="handler">Called for every event, with the event and the token.</param>
    /// <returns>The subscription; disposing it removes the handler.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    IDisposable Subscribe(Func<ManagerEvent, CancellationToken, ValueTask> handler) =>
        OnEventTokenSubscription.Attach(this, handler);

    /// <summary>Event raised when an AMI event is received.</summary>
    event Func<ManagerEvent, ValueTask>? OnEvent;

    /// <summary>Fired after a successful automatic reconnection.</summary>
    /// <remarks>
    /// Delivered on the thread pool, never on the connection's reader, heartbeat or reconnect loop, and in order: every
    /// handler told of the loss that caused the reconnect has returned before the first <c>Reconnected</c> handler of
    /// the same outage runs. Handlers run one at a time; one that throws is logged, and the handlers after it still
    /// receive the event. A slow handler delays the handlers queued behind it, so keep handlers short.
    /// <para>
    /// The AMI connection logs in again while the lost session's buffered events are still being delivered; the
    /// reconnected session's events follow them, and <c>Reconnected</c> is raised once the lost session's last event has
    /// been delivered. It is delivered only for a session that is still the current one at delivery: a reconnected session
    /// lost again before then raises none, and the session that replaces it raises its own.
    /// </para>
    /// </remarks>
    event Action? Reconnected;

    /// <summary>
    /// Raised for every change of <see cref="State"/>, once per change, with the state before and after, what caused
    /// it, and whether the caller's own connect or ending made it (<see cref="AmiConnectionStateChange"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Order.</b> Changes are delivered in the order the state was written, whoever wrote it: the caller's connect
    /// or ending, the reader that lost the connection, or the reconnect loop. Each change's
    /// <see cref="AmiConnectionStateChange.Previous"/> is the <see cref="AmiConnectionStateChange.Current"/> of the
    /// change delivered before it, and a write that leaves the state as it was announces nothing. Once the caller's
    /// ending has been recorded, no connect announces a state other than the ending's.
    /// </para>
    /// <para>
    /// <b>Queue and thread.</b> The changes share one ordered queue with <see cref="Reconnected"/> (and, on
    /// <c>AmiConnection</c>, with the loss announcement Verbara.Sdk.Live raises <c>ConnectionLost</c> from): the change
    /// that leaves <see cref="AmiConnectionState.Connected"/> is delivered before the loss is announced, and a
    /// reconnect's change to <see cref="AmiConnectionState.Connected"/> before its <see cref="Reconnected"/>. Handlers
    /// run one at a time on the thread pool, never on the connection's reader, heartbeat or reconnect loop, and none of
    /// those waits for them. A slow handler delays only the notifications queued behind it, so keep handlers short.
    /// The handlers are read when a change is delivered, and nothing is queued while the event has no handler. The
    /// caller's own <see cref="AmiConnectionState.Disconnecting"/> and <see cref="AmiConnectionState.Disconnected"/>
    /// can be delivered after <see cref="DisconnectAsync"/> or <c>DisposeAsync</c> has returned.
    /// </para>
    /// <para>
    /// <b>Handlers that throw, or end the connection.</b> A handler that throws is logged, and the handlers after it
    /// still receive the change. A handler may end the connection and wait for that ending: no ending waits for the
    /// queue.
    /// </para>
    /// <para>
    /// <b>Default implementation.</b> An implementation of this interface that does not provide the event raises
    /// nothing: subscribing to it is accepted and has no effect. An implementation that wraps another connection
    /// forwards the inner connection's changes.
    /// </para>
    /// </remarks>
    event Action<AmiConnectionStateChange>? StateChanged
    {
        add { }
        remove { }
    }

    /// <summary>Gracefully disconnect from the AMI.</summary>
    /// <remarks>
    /// The connection ends for good, including a reconnect in progress: the reconnect loop stops wherever it
    /// is, in its backoff delay or in a connect attempt, and afterwards creates no socket, sends no login and
    /// raises no <see cref="Reconnected"/>. When the call returns, <see cref="State"/> is
    /// <see cref="AmiConnectionState.Disconnected"/> and the socket has been released. The connection cannot be
    /// connected again: a later <see cref="ConnectAsync"/> throws <see cref="ObjectDisposedException"/>.
    /// <c>DisposeAsync</c> ends the connection the same way.
    /// <para>
    /// The ending waits for the event whose handler is running, if any; events still buffered are not delivered. They
    /// are counted on <c>ami.events.dropped</c> with <c>reason=caller_ending</c> and logged once at Warning with the
    /// count. A connection lost without this call still delivers every buffered event, in order.
    /// </para>
    /// <para>
    /// A <see cref="Reconnected"/> queued before this call and still undelivered is dropped: no handler runs for it.
    /// The ending's own state changes are still raised on <see cref="StateChanged"/>, possibly after the call has
    /// returned; the ending does not wait for the notification queue.
    /// </para>
    /// <para>
    /// Called from inside the connection's own event dispatch while that dispatch is running (an event handler that
    /// awaits it, or a task the handler started that calls it before the dispatch returns), the ending does not wait
    /// for that dispatch, which is waiting for it. A task a dispatch left running is outside it once the dispatch has
    /// returned, and its call waits like any other. A handler that waits for an ending calls this method; awaiting the
    /// stored task of an ending started elsewhere makes the dispatch and that ending wait for each other.
    /// </para>
    /// </remarks>
    ValueTask DisconnectAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Base class for all AMI manager actions.
/// Concrete actions are source-generated for AOT compatibility.
/// </summary>
public abstract class ManagerAction
{
    public string? ActionId { get; set; }
}

/// <summary>
/// Base class for all AMI manager events.
/// Concrete events are source-generated for AOT compatibility.
/// </summary>
public class ManagerEvent
{
    public string? Privilege { get; set; }
    public string? UniqueId { get; set; }
    public double? Timestamp { get; set; }
    public string? EventType { get; set; }

    /// <summary>Raw fields from the AMI message.</summary>
    public IReadOnlyDictionary<string, string>? RawFields { get; set; }
}

/// <summary>
/// Base class for all AMI manager responses.
/// </summary>
public class ManagerResponse
{
    public string? ActionId { get; set; }
    public string? Response { get; set; }
    public string? Message { get; set; }

    /// <summary>Raw fields from the AMI message.</summary>
    public IReadOnlyDictionary<string, string>? RawFields { get; set; }
}
