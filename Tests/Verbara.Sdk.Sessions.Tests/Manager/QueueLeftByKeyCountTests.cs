using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Sessions.Manager;
using Verbara.Sdk.Sessions.Tests.Harness;
using static Verbara.Sdk.Sessions.Tests.Manager.WrapUpFrames;

namespace Verbara.Sdk.Sessions.Tests.Manager;

/// <summary>
/// The queue tracker over the real session manager counts a visit its caller left by the queue's exit key
/// (<see cref="QueueSession.CallsLeftByKey"/>): the manager judges the leave, and tells the tracker on the visit signal.
/// </summary>
/// <remarks>
/// Synthetic frames in the order the connected-signal-matrix key captures show (join, leave with no abandon, the
/// caller's hang-up in the dialplan after it), over <see cref="WrapUpRig"/>; the reconnect is the rig's substitute
/// connection's, whose reload answers with typed synthetic frames.
/// </remarks>
[Collection(SessionSubscriberFaultsGroup.Name)]
public sealed class QueueLeftByKeyCountTests
{
    private const string Caller = "k1";
    private const string Queue = "q-key";
    private static readonly (string Context, string Exten, string Priority) JoinedAt = ("from-trunk", "500", "2");
    private static readonly (string Context, string Exten, string Priority) ExitAt = ("queue-exit", "1", "1");

    private static string CallerChan => CallerChannel(Caller);

    private static T At<T>(T frame, (string Context, string Exten, string Priority) at)
        where T : ManagerEvent
    {
        frame.RawFields = new Dictionary<string, string>(frame.RawFields!)
        {
            ["Context"] = at.Context, ["Exten"] = at.Exten, ["Priority"] = at.Priority,
        };
        return frame;
    }

    private static ManagerEvent[] Arrives() =>
    [
        NewChannel(Caller, CallerChan, "Ring", Caller, context: "from-trunk", exten: "500"),
        At(Join(Queue, CallerChan, Caller, Caller), JoinedAt),
    ];

    private static async Task<(WrapUpRig Rig, QueueSessionTracker Tracker)> StartAsync(DateTimeOffset? now = null)
    {
        var rig = await WrapUpRig.StartAsync(new FakeTimeProvider(now ?? DateTimeOffset.UtcNow));
        var tracker = new QueueSessionTracker(rig.Manager, Options.Create(new SessionOptions()));
        return (rig, tracker);
    }

    private static (int Offered, int Answered, int Abandoned, int LeftByKey, int Waiting) Tally(QueueSessionTracker t) =>
        t.GetByQueueName(Queue) is { } q
            ? (q.CallsOffered, q.CallsAnswered, q.CallsAbandoned, q.CallsLeftByKey, q.CallsWaiting)
            : (0, 0, 0, 0, 0);

    [Fact]
    public async Task Tracker_ShouldCountOneLeftByKey_WhenTheCallerPressesTheKeyAndHangsUpLater()
    {
        var (rig, tracker) = await StartAsync();
        await using var _ = rig;
        using var __ = tracker;

        rig.Deliver(Arrives());
        rig.Deliver(At(Leave(Queue, CallerChan, Caller, Caller), ExitAt));
        var atTheLeave = Tally(tracker);
        rig.Deliver(Hangup(Caller));

        using var scope = new AssertionScope();
        atTheLeave.Should().Be((1, 0, 0, 1, 0), "the key exit is counted at the leave");
        Tally(tracker).Should().Be((1, 0, 0, 1, 0), "the hang-up in the dialplan after the key counts nothing more");
    }

    [Fact]
    public async Task Tracker_ShouldCountNoKeyExit_WhenTheLeaveCarriesTheJoinsValuesAndTheMemberConnects()
    {
        var (rig, tracker) = await StartAsync();
        await using var _ = rig;
        using var __ = tracker;

        rig.Deliver(Arrives());
        rig.Deliver(At(Leave(Queue, CallerChan, Caller, Caller), JoinedAt));
        rig.Deliver(
            NewChannel("m1", MemberChannel("PJSIP/agent1", "m1"), "Up", Caller, context: "agents"),
            AgentConnect(Queue, Caller, CallerChan, Caller, "PJSIP/agent1", "m1", MemberChannel("PJSIP/agent1", "m1")));

        Tally(tracker).Should().Be((1, 1, 0, 0, 0), "a leave with its join's values is how every answered visit leaves");
    }

    [Fact]
    public async Task Tracker_ShouldCountOnce_WhenTheLeaveIsDeliveredTwice()
    {
        var (rig, tracker) = await StartAsync();
        await using var _ = rig;
        using var __ = tracker;

        rig.Deliver(Arrives());
        rig.Deliver(At(Leave(Queue, CallerChan, Caller, Caller), ExitAt));
        rig.Deliver(At(Leave(Queue, CallerChan, Caller, Caller), ExitAt));

        Tally(tracker).LeftByKey.Should().Be(1);
    }

    [Fact]
    public async Task Tracker_ShouldCountNoKeyExit_WhenEventsMayHaveBeenLostSinceTheJoin()
    {
        var (rig, tracker) = await StartAsync();
        await using var _ = rig;
        using var __ = tracker;

        rig.Deliver(Arrives());
        await rig.ReconnectAsync(
            [
                new StatusEvent
                {
                    UniqueId = Caller, Channel = CallerChan,
                    RawFields = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["ChannelState"] = "6", ["ChannelStateDesc"] = "Up", ["Linkedid"] = Caller,
                        ["Context"] = JoinedAt.Context, ["Exten"] = JoinedAt.Exten, ["Priority"] = JoinedAt.Priority,
                    },
                },
            ],
            [
                new QueueParamsEvent
                {
                    Queue = Queue, Max = 0, Strategy = "ringall", Calls = 1, HoldTime = 0, TalkTime = 0, Completed = 0,
                    Abandoned = 0,
                },
                new QueueEntryEvent
                {
                    Queue = Queue, Position = 1, Channel = CallerChan, Uniqueid = Caller, CallerIDNum = Caller,
                    CallerIDName = Caller, Wait = 0, Priority = 0,
                },
            ]);
        rig.Deliver(At(Leave(Queue, CallerChan, Caller, Caller), ExitAt));
        var atTheLeave = Tally(tracker);
        rig.Deliver(Hangup(Caller));

        using var scope = new AssertionScope();
        atTheLeave.LeftByKey.Should().Be(0, "across a reconnect the leave's location is not judged");
        Tally(tracker).Should().Be((1, 0, 1, 0, 0), "the missing abandon report counts as an abandon at the end");
    }

    [Fact]
    public async Task Tracker_ShouldCountOnlyTheOffer_WhenAVisitOpenedFromAQueueSnapshotIsLeftByKey()
    {
        var (rig, tracker) = await StartAsync();
        await using var _ = rig;
        using var __ = tracker;

        // The call is known, but its join is not seen: the reconnect's queue snapshot is the first report of the visit,
        // and it carries no join location to compare the leave's with.
        rig.Deliver(NewChannel(Caller, CallerChan, "Ring", Caller, context: "from-trunk", exten: "500"));
        await rig.ReconnectAsync(
            [
                new StatusEvent
                {
                    UniqueId = Caller, Channel = CallerChan,
                    RawFields = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["ChannelState"] = "6", ["ChannelStateDesc"] = "Up", ["Linkedid"] = Caller,
                        ["Context"] = JoinedAt.Context, ["Exten"] = JoinedAt.Exten, ["Priority"] = JoinedAt.Priority,
                    },
                },
            ],
            [
                new QueueParamsEvent
                {
                    Queue = Queue, Max = 0, Strategy = "ringall", Calls = 1, HoldTime = 0, TalkTime = 0, Completed = 0,
                    Abandoned = 0,
                },
                new QueueEntryEvent
                {
                    Queue = Queue, Position = 1, Channel = CallerChan, Uniqueid = Caller, CallerIDNum = Caller,
                    CallerIDName = Caller, Wait = 3, Priority = 0,
                },
            ]);
        var atTheSnapshot = Tally(tracker);
        rig.Deliver(At(Leave(Queue, CallerChan, Caller, Caller), ExitAt));
        var atTheLeave = Tally(tracker);
        rig.Deliver(Hangup(Caller));

        using var scope = new AssertionScope();
        atTheSnapshot.Should().Be((1, 0, 0, 0, 1), "the snapshot opens the visit: offered and waiting");
        atTheLeave.Should().Be((1, 0, 0, 0, 0), "a visit whose join was not seen is not judged a key exit");
        Tally(tracker).Should().Be((1, 0, 0, 0, 0),
            "nor counted abandoned: it is offered and in no other term, outside the set the equation covers");
    }
}
