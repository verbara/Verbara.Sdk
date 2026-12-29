using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Enums;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// The members of <c>Verbara.Sdk.Ami</c> that <c>Verbara.Sdk.Live</c> calls and that were internal when a Live package of
/// the 2.x line was built against them, each called here exactly as Live calls it.
/// </summary>
/// <remarks>
/// <para>
/// The rule: until the next major version, 3.0, each of these members keeps its name and its signature. A Live package
/// of the 2.x line may run on any newer Ami package, because NuGet resolves Live's dependency on Ami as a minimum
/// version, and package validation compares only the public surface, so it cannot see an internal member go. A Live
/// built against one of these members, running on an Ami without it, fails at run time with
/// <see cref="MissingMethodException"/> when the live server starts.
/// </para>
/// <para>
/// This test is where the rule fails first: it names each member with the exact signature Live's call site binds to,
/// so removing one, renaming it, or changing a parameter or a return type breaks this project's build.
/// </para>
/// <para>
/// Since 2.7.0 the outcome overload is public with the same signature, and <c>EventActionOutcome</c> is public in
/// <c>Verbara.Sdk</c> under the same full name, forwarded from <c>Verbara.Sdk.Ami</c>. Being recompiled, this test binds to
/// the type's new home: it pins the signatures, not the forward.
/// </para>
/// <list type="bullet">
/// <item><description><c>AmiConnection.FullyBooted</c>, a <see cref="Task"/>;</description></item>
/// <item><description>
/// <c>AmiConnection.SendEventGeneratingActionAsync(ManagerAction, EventActionOutcome, CancellationToken)</c>, an
/// <see cref="IAsyncEnumerable{T}"/> of <see cref="ManagerEvent"/>;
/// </description></item>
/// <item><description>
/// <c>AmiConnection.SendEventGeneratingActionAsync(ManagerAction, EventActionOutcome?, TimeSpan, CancellationToken)</c>,
/// an <see cref="IAsyncEnumerable{T}"/> of <see cref="ManagerEvent"/>, which <c>OriginateAsync</c> calls with the
/// originate's own <c>Timeout</c> (since 2.7.0);
/// </description></item>
/// <item><description><c>new EventActionOutcome()</c>;</description></item>
/// <item><description><c>EventActionOutcome.Rejection</c>, a nullable <see cref="string"/>;</description></item>
/// <item><description><c>EventActionOutcome.SessionEnded</c>, a <see cref="bool"/>;</description></item>
/// <item><description>
/// <c>AmiConnection.Lost</c>, an event of <see cref="Action{T}"/> of a nullable <see cref="Exception"/>, which Live
/// subscribes to and unsubscribes from;
/// </description></item>
/// <item><description>
/// <c>AmiConnection.CallerReconnected</c>, an event of <see cref="Action{T}"/> of a <see cref="long"/>, which Live
/// subscribes to and unsubscribes from (since 2.10.0);
/// </description></item>
/// <item><description>
/// <c>AmiConnection.ReconnectSettled</c>, an event of <see cref="Action{T}"/> of a <see cref="long"/>, which Live
/// subscribes to and unsubscribes from (since 2.10.0);
/// </description></item>
/// <item><description>
/// <c>AmiConnection.LossDeliveredThrough</c>, an event of <see cref="Action{T}"/> of a <see cref="long"/>, which Live
/// subscribes to and unsubscribes from (since 2.11.0);
/// </description></item>
/// <item><description><c>AmiConnection.InDispatch</c>, a <see cref="bool"/>;</description></item>
/// <item><description><c>AmiConnection.ReconnectPending</c>, a <see cref="bool"/>;</description></item>
/// <item><description><c>AmiConnection.EventLossMark</c>, an <see cref="AmiEventLossMark"/>;</description></item>
/// <item><description>
/// <c>AmiConnection.CurrentEventLossMark</c>, an <see cref="AmiEventLossMark"/>, and
/// <c>AmiConnection.DeliveredThroughLastLoss</c>, a <see cref="bool"/> (since 2.10.0);
/// </description></item>
/// <item><description>
/// <c>AmiConnection.DispatchingEvent</c> and <c>AmiConnection.ReceivedThrough</c>, each a tuple of two
/// <see cref="long"/> named <c>Session</c> and <c>Ordinal</c> (since 2.10.0);
/// </description></item>
/// <item><description>
/// <c>AmiConnection.Incarnation</c>, a <see cref="Guid"/>, and <c>AmiConnection.DeliveredLossMark</c> and
/// <c>AmiConnection.AppliedLossMark</c>, each an <see cref="AmiEventLossMark"/> (since 2.10.0);
/// </description></item>
/// <item><description>
/// <c>AmiConnection.SystemNameOf(long)</c>, a nullable <see cref="string"/> (since 2.11.0);
/// </description></item>
/// <item><description>
/// <c>AmiConnection.ObserverFaultCount</c>, a <see cref="long"/>, and <c>AmiConnection.SessionShapingActions(long)</c>, a
/// <see cref="long"/> (since 2.12.0);
/// </description></item>
/// <item><description>
/// <c>AmiConnection.StateAndWriter</c>, a tuple of <see cref="AmiConnectionState"/> and <see cref="bool"/>;
/// </description></item>
/// <item><description>
/// <c>AmiConnection.SendEventGeneratingActionAsync(ManagerAction, EventActionOutcome?, ListSnapshotMark, CancellationToken)</c>,
/// an <see cref="IAsyncEnumerable{T}"/> of <see cref="ManagerEvent"/>;
/// </description></item>
/// <item><description>
/// <c>new ListSnapshotMark()</c>, its <c>CompleteOrdinal</c> (a <see cref="long"/>), and its
/// <c>WaitDispatchedThroughAsync(TimeSpan, TimeProvider, CancellationToken)</c>, a <see cref="ValueTask{T}"/> of
/// <c>DispatchBarrierOutcome</c>, whose members <c>Reached</c> and <c>TimedOut</c> Live reads.
/// </description></item>
/// </list>
/// </remarks>
public sealed class AmiInternalsUsedByLiveTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task InternalMembersLiveCalls_ShouldKeepTheSignaturesLiveBindsTo_WhenAmiIsBuilt()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var factory = new PipedSocketFactory();
        await using var connection = new AmiConnection(Options.Create(new AmiConnectionOptions
        {
            Hostname = "localhost",
            Username = "admin",
            Password = "secret",
            ConnectionTimeout = PipedSocketFactory.ConnectLimit,
            DefaultResponseTimeout = PipedSocketFactory.ConnectLimit,
            EnableHeartbeat = false,
            AutoReconnect = false,
            DefaultEventTimeout = TimeSpan.Zero,
        }), factory, NullLogger<AmiConnection>.Instance);
        var loggedIn = Task.Run(async () =>
        {
            var peer = await factory.NextAsync(peerCts.Token);
            await peer.CompleteLoginAsync(peerCts.Token);
            return peer;
        }, peerCts.Token);
        await connection.ConnectAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var peer = await loggedIn.WaitAsync(Bound, TestContext.Current.CancellationToken);

        // AmiConnection.FullyBooted: its getter, returning exactly Task.
        var fullyBooted = connection.FullyBooted;
        Exactly<Task>(ref fullyBooted);

        // AmiConnection.Lost: subscribed and unsubscribed with a handler declared exactly as Live's is.
        Action<Exception?> onLost = _ => { };
        connection.Lost += onLost;
        connection.Lost -= onLost;

        // AmiConnection.CallerReconnected: the same, with a handler declared exactly as Live's is.
        Action<long> onCallerReconnected = _ => { };
        connection.CallerReconnected += onCallerReconnected;
        connection.CallerReconnected -= onCallerReconnected;

        // AmiConnection.ReconnectSettled: the same, with a handler declared exactly as Live's is.
        Action<long> onReconnectSettled = _ => { };
        connection.ReconnectSettled += onReconnectSettled;
        connection.ReconnectSettled -= onReconnectSettled;

        // AmiConnection.LossDeliveredThrough: the same, with a handler declared exactly as Live's is.
        Action<long> onLossDeliveredThrough = _ => { };
        connection.LossDeliveredThrough += onLossDeliveredThrough;
        connection.LossDeliveredThrough -= onLossDeliveredThrough;

        // AmiConnection.InDispatch and AmiConnection.StateAndWriter: their getters, by their exact types.
        var inDispatch = connection.InDispatch;
        Exactly<bool>(ref inDispatch);
        var stateAndWriter = connection.StateAndWriter;
        Exactly<(AmiConnectionState State, bool WrittenByCaller)>(ref stateAndWriter);

        // AmiConnection.ReconnectPending, EventLossMark, CurrentEventLossMark and DeliveredThroughLastLoss: their getters,
        // by their exact types.
        var reconnectPending = connection.ReconnectPending;
        Exactly<bool>(ref reconnectPending);
        var lossMark = connection.EventLossMark;
        Exactly<AmiEventLossMark>(ref lossMark);
        var currentLossMark = connection.CurrentEventLossMark;
        Exactly<AmiEventLossMark>(ref currentLossMark);
        var deliveredThroughLastLoss = connection.DeliveredThroughLastLoss;
        Exactly<bool>(ref deliveredThroughLastLoss);

        // AmiConnection.DispatchingEvent and ReceivedThrough: their getters, by their exact types.
        var dispatching = connection.DispatchingEvent;
        Exactly<(long Session, long Ordinal)>(ref dispatching);
        var receivedThrough = connection.ReceivedThrough;
        Exactly<(long Session, long Ordinal)>(ref receivedThrough);

        // AmiConnection.Incarnation, DeliveredLossMark and AppliedLossMark: their getters, by their exact types.
        var incarnation = connection.Incarnation;
        Exactly<Guid>(ref incarnation);
        var deliveredLossMark = connection.DeliveredLossMark;
        Exactly<AmiEventLossMark>(ref deliveredLossMark);
        var appliedLossMark = connection.AppliedLossMark;
        Exactly<AmiEventLossMark>(ref appliedLossMark);

        // AmiConnection.SystemNameOf: bound by its exact parameter and return type.
        Func<long, string?> systemNameOf = connection.SystemNameOf;

        // AmiConnection.ObserverFaultCount and SessionShapingActions: the getter by its exact type, the method bound.
        var observerFaults = connection.ObserverFaultCount;
        Exactly<long>(ref observerFaults);
        Func<long, long> sessionShaping = connection.SessionShapingActions;

        // new ListSnapshotMark(), its CompleteOrdinal and its wait, and the overload that fills it; bound only.
        var mark = new ListSnapshotMark();
        var completeOrdinal = mark.CompleteOrdinal;
        Exactly<long>(ref completeOrdinal);
        Func<TimeSpan, TimeProvider, CancellationToken, ValueTask<Verbara.Sdk.Ami.Internal.DispatchBarrierOutcome>> wait =
            mark.WaitDispatchedThroughAsync;
        Func<ManagerAction, EventActionOutcome?, ListSnapshotMark, CancellationToken, IAsyncEnumerable<ManagerEvent>> sendMarked =
            connection.SendEventGeneratingActionAsync;
        var outcomes = new[]
        {
            Verbara.Sdk.Ami.Internal.DispatchBarrierOutcome.Reached,
            Verbara.Sdk.Ami.Internal.DispatchBarrierOutcome.TimedOut,
        };

        // new EventActionOutcome(), and the overload by its exact parameter list and return type.
        var outcome = new EventActionOutcome();
        Func<ManagerAction, EventActionOutcome, CancellationToken, IAsyncEnumerable<ManagerEvent>> send =
            connection.SendEventGeneratingActionAsync;
        var events = connection.SendEventGeneratingActionAsync(new StatusAction(), outcome, CancellationToken.None);

        // The overload OriginateAsync calls, by its exact parameter list and return type; bound only, never enumerated.
        Func<ManagerAction, EventActionOutcome?, TimeSpan, CancellationToken, IAsyncEnumerable<ManagerEvent>> sendWithin =
            connection.SendEventGeneratingActionAsync;
        Exactly<IAsyncEnumerable<ManagerEvent>>(ref events);

        var read = ReadAllAsync(events);
        var action = await peer.ReadActionAsync(peerCts.Token).WaitAsync(Bound, TestContext.Current.CancellationToken) ?? throw new InvalidOperationException("The session ended before the connection sent its action.");
        var id = PipedSocket.ActionIdOf(action);
        await peer.RespondAsync("Success", id, [new("EventList", "start")]);
        await peer.WriteEventAsync("StatusComplete", [new("ActionID", id), new("EventList", "Complete"), new("ListItems", "0")]);
        var received = await read.WaitAsync(Bound, TestContext.Current.CancellationToken);

        // EventActionOutcome.Rejection and EventActionOutcome.SessionEnded: their getters, by their exact types.
        var rejection = outcome.Rejection;
        Exactly<string?>(ref rejection);
        var sessionEnded = outcome.SessionEnded;
        Exactly<bool>(ref sessionEnded);

        using (new AssertionScope())
        {
            send.Should().NotBeNull("the overload binds to the delegate Live's call site needs");
            sendWithin.Should().NotBeNull("the overload binds to the delegate OriginateAsync's call site needs");
            systemNameOf.Should().NotBeNull("the lookup binds to the delegate Live's identity read needs");
            sessionShaping.Should().NotBeNull("the count binds to the delegate Live's guard read needs");
            observerFaults.Should().Be(0, "no observer has thrown");
            onLost.Should().NotBeNull("the event takes the handler type Live's call site declares");
            onCallerReconnected.Should().NotBeNull("the event takes the handler type Live's call site declares");
            onReconnectSettled.Should().NotBeNull("the event takes the handler type Live's call site declares");
            wait.Should().NotBeNull("the mark's wait binds to the delegate Live's call site needs");
            sendMarked.Should().NotBeNull("the overload binds to the delegate Live's load needs");
            outcomes.Should().HaveCount(2, "Live reads both outcomes by name");
            inDispatch.Should().BeFalse("the test does not run inside a dispatch");
            stateAndWriter.Should().Be((AmiConnectionState.Connected, true), "the caller's own ConnectAsync connected it");
            reconnectPending.Should().BeFalse("the caller's first connect follows no loss");
            lossMark.Should().Be(new AmiEventLossMark(1, 0), "the first session has lost nothing");
            currentLossMark.Should().Be(lossMark, "outside a dispatch both marks read the current session now");
            incarnation.Should().NotBe(Guid.Empty, "the connection drew its identity when it was built");
            deliveredLossMark.Should().Be(new AmiEventLossMark(1, 0), "the first session has dispatched and lost nothing");
            appliedLossMark.Should().Be(deliveredLossMark, "nothing was dispatched, so both sides read the session with no drops");
            deliveredThroughLastLoss.Should().BeTrue("a session that has lost nothing has nothing to deliver through");
            completeOrdinal.Should().Be(0L, "a new mark describes no list yet");
            fullyBooted.IsCompleted.Should().BeFalse("the peer never reported FullyBooted on this session");
            received.Should().BeEmpty("the peer's list was empty");
            rejection.Should().BeNull("Asterisk refused nothing");
            sessionEnded.Should().BeFalse("Asterisk completed the list on a session that is still up");
        }
    }

    /// <summary>
    /// Compiles only when <paramref name="value"/>'s declared type is exactly <typeparamref name="T"/>: a <c>ref</c>
    /// argument takes no conversion, so a member whose type changed, even to a derived or generic one, stops compiling
    /// here.
    /// </summary>
    private static void Exactly<T>(ref T value) => GC.KeepAlive(value);

    private static async Task<List<ManagerEvent>> ReadAllAsync(IAsyncEnumerable<ManagerEvent> events)
    {
        var received = new List<ManagerEvent>();
        await foreach (var evt in events)
            received.Add(evt);

        return received;
    }
}
