using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Channels;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Live.Tests.Channels;

/// <summary>
/// The dial notifications that name both channels of a dial (<see cref="ChannelManager.DialBegan"/>,
/// <see cref="ChannelManager.DialEnded"/>, and the internal notices that carry a held dialing channel's pair) and the
/// dialplan-step notification
/// (<see cref="ChannelManager.ChannelDialplanStep"/>), driven through the entries the server's observer calls.
/// </summary>
public sealed class ChannelDialDataTests
{
    private const int Channels = 1_000;

    private static readonly string[] UniqueIds = Enumerable.Range(0, Channels)
        .Select(i => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{i}.1"))
        .ToArray();

    private readonly ChannelManager _sut = new(NullLogger.Instance);

    [Fact]
    public void DialBegan_ShouldNameOnlyTheDestination_WhenTheDialNamesNoDialingChannel()
    {
        _sut.OnNewChannel("x.1", "PJSIP/agent1-00000001", ChannelState.Down);
        var began = new List<ChannelDialInfo>();
        var legacy = new List<string>();
        _sut.DialBegan += began.Add;
        _sut.ChannelDialBegin += c => legacy.Add(c.UniqueId);

        _sut.OnDialBeginReported(uniqueId: null, destUniqueId: "x.1", destChannel: "PJSIP/agent1-00000001");

        began.Should().Equal(new ChannelDialInfo(null, "x.1", null));
        legacy.Should().BeEmpty("a dial with no dialing channel is attributed to no channel, as before");
        _sut.GetByUniqueId("x.1")!.DialedChannel.Should().BeNull("the destination's own state does not move");
    }

    [Fact]
    public void DialEnded_ShouldCarryTheStatus_WhenTheDialNamesNoDialingChannel()
    {
        var ended = new List<ChannelDialInfo>();
        var legacy = 0;
        _sut.DialEnded += ended.Add;
        _sut.ChannelDialEnd += _ => legacy++;

        _sut.OnDialEndReported(uniqueId: null, destUniqueId: "x.1", dialStatus: "ANSWER");

        ended.Should().Equal(new ChannelDialInfo(null, "x.1", "ANSWER"));
        legacy.Should().Be(0);
    }

    [Fact]
    public void DialNotifications_ShouldFollowTheDialingChannelNotification_WhenTheDialingChannelIsHeld()
    {
        _sut.OnNewChannel("a.1", "PJSIP/trunk-00000001", ChannelState.Ring);
        var order = new List<string>();
        _sut.ChannelDialBegin += c => order.Add($"ChannelDialBegin {c.UniqueId} {c.DialedChannel}");
        _sut.DialBegan += d => order.Add($"DialBegan {d.CallerUniqueId}>{d.DestinationUniqueId}");
        _sut.ChannelDialEnd += c => order.Add($"ChannelDialEnd {c.UniqueId} {c.DialStatus}");
        _sut.DialEnded += d => order.Add($"DialEnded {d.CallerUniqueId}>{d.DestinationUniqueId} {d.DialStatus}");

        _sut.OnDialBeginReported("a.1", "b.1", "PJSIP/agent1-00000002");
        _sut.OnDialBeginReported("a.1", "c.1", "PJSIP/agent2-00000003");
        _sut.OnDialEndReported("a.1", "c.1", "ANSWER");
        _sut.OnDialEndReported("a.1", "b.1", "CANCEL");

        order.Should().Equal(
            "ChannelDialBegin a.1 PJSIP/agent1-00000002", "DialBegan a.1>b.1",
            "ChannelDialBegin a.1 PJSIP/agent2-00000003", "DialBegan a.1>c.1",
            "ChannelDialEnd a.1 ANSWER", "DialEnded a.1>c.1 ANSWER",
            "ChannelDialEnd a.1 CANCEL", "DialEnded a.1>b.1 CANCEL");
    }

    [Fact]
    public void DialNotifications_ShouldStillNameBothIds_WhenTheTableDoesNotHoldTheDialingChannel()
    {
        var began = new List<ChannelDialInfo>();
        var ended = new List<ChannelDialInfo>();
        var legacy = 0;
        _sut.DialBegan += began.Add;
        _sut.DialEnded += ended.Add;
        _sut.ChannelDialBegin += _ => legacy++;
        _sut.ChannelDialEnd += _ => legacy++;

        _sut.OnDialBeginReported("gone.1", "b.1", "PJSIP/agent1-00000002");
        _sut.OnDialEndReported("gone.1", "b.1", "NOANSWER");

        began.Should().Equal(new ChannelDialInfo("gone.1", "b.1", null));
        ended.Should().Equal(new ChannelDialInfo("gone.1", "b.1", "NOANSWER"));
        legacy.Should().Be(0, "the dialing-channel notifications still need a held dialing channel");
    }

    [Fact]
    public void DialNotifications_ShouldNotBeRaised_WhenTheDialNamesNoDestination()
    {
        _sut.OnNewChannel("a.1", "PJSIP/trunk-00000001", ChannelState.Ring);
        var raised = 0;
        var legacy = 0;
        _sut.DialBegan += _ => raised++;
        _sut.DialEnded += _ => raised++;
        _sut.ChannelDialBegin += _ => legacy++;
        _sut.ChannelDialEnd += _ => legacy++;

        _sut.OnDialBeginReported("a.1", destUniqueId: null, destChannel: null);
        _sut.OnDialEndReported("a.1", destUniqueId: null, "ANSWER");
        _sut.OnDialBeginReported(uniqueId: null, destUniqueId: null, destChannel: null);
        _sut.OnDialEndReported(uniqueId: null, destUniqueId: null, "ANSWER");

        raised.Should().Be(0, "a dial is named by its two ids; one with no destination names nothing");
        legacy.Should().Be(2, "the held dialing channel's own notifications are raised as before");
    }

    [Fact]
    public void PublicDialEntries_ShouldRaiseTheDialNotifications_WhenTheyNameADestination()
    {
        _sut.OnNewChannel("a.1", "PJSIP/trunk-00000001", ChannelState.Ring);
        var began = new List<ChannelDialInfo>();
        var ended = new List<ChannelDialInfo>();
        _sut.DialBegan += began.Add;
        _sut.DialEnded += ended.Add;

        _sut.OnDialBegin("a.1", "b.1", "PJSIP/agent1-00000002", dialString: "agent1");
        _sut.OnDialEnd("a.1", "ANSWER");

        began.Should().Equal(new ChannelDialInfo("a.1", "b.1", null));
        ended.Should().BeEmpty("that entry carries no destination id, so it names no dial");
        _sut.GetByUniqueId("a.1")!.DialStatus.Should().Be("ANSWER");
    }

    [Fact]
    public void DialBegan_ShouldReachLaterSubscribers_WhenAnEarlierOneThrows()
    {
        var reached = new List<ChannelDialInfo>();
        _sut.DialBegan += _ => throw new InvalidOperationException("subscriber fault");
        _sut.DialBegan += reached.Add;
        _sut.DialEnded += _ => throw new InvalidOperationException("subscriber fault");
        _sut.DialEnded += reached.Add;

        var act = () =>
        {
            _sut.OnDialBeginReported(null, "x.1", "PJSIP/agent1-00000001");
            _sut.OnDialEndReported(null, "x.1", "ANSWER");
        };

        act.Should().NotThrow("nothing a subscriber throws leaves the table");
        reached.Should().Equal(new ChannelDialInfo(null, "x.1", null), new ChannelDialInfo(null, "x.1", "ANSWER"));
    }

    [Fact]
    public void DialEntries_ShouldAllocateNothing_WhenNoDialSubscriberIsSubscribed()
    {
        var manager = Preloaded();
        manager.ChannelAdded += _ => { };

        var allocated = Measure(() =>
        {
            foreach (var id in UniqueIds)
            {
                manager.OnDialBeginReported(uniqueId: null, destUniqueId: id, destChannel: "PJSIP/dest");
                manager.OnDialEndReported(uniqueId: null, destUniqueId: id, dialStatus: "ANSWER");
                manager.OnDialBeginReported(id, "dest", "PJSIP/dest");
                manager.OnDialEndReported(id, "dest", "ANSWER");
            }
        });

        allocated.Should().Be(0, "a dial nobody hears, with or without a dialing channel, queues nothing");
    }

    /// <summary>
    /// Arms a held channel, as the session engine arms a leg of a call that holds its caller-cause proof: while one is
    /// armed, a dial with no caller to a destination the table does not hold is noticed.
    /// </summary>
    private void ArmAProvenLeg()
    {
        _sut.OnNewChannel("proven.1", "PJSIP/trunk-00000009", ChannelState.Ring);
        _sut.ArmNoCallerDialNotice(_sut.GetByUniqueId("proven.1")!);
    }

    [Fact]
    public void NoCallerDialBegan_ShouldNameTheDestinationAfterDialBegan_WhenTheDialNamesNoDialingChannel()
    {
        ArmAProvenLeg();
        var order = new List<string>();
        _sut.DialBegan += d => order.Add($"DialBegan {d.CallerUniqueId}>{d.DestinationUniqueId}");
        _sut.NoCallerDialBegan += dest => order.Add($"NoCallerDialBegan {dest}");

        _sut.OnDialBeginReported(uniqueId: null, destUniqueId: "x.1", destChannel: "PJSIP/agent1-00000001");
        _sut.OnDialBeginReported(uniqueId: "a.1", destUniqueId: "b.1", destChannel: "PJSIP/agent1-00000002");
        _sut.OnDialBeginReported(uniqueId: null, destUniqueId: null, destChannel: null);

        order.Should().Equal(["DialBegan >x.1", "NoCallerDialBegan x.1", "DialBegan a.1>b.1"],
            "only a dial that names a destination and no dialing channel reaches the internal notice, after DialBegan");
    }

    [Fact]
    public void NoCallerDialBegan_ShouldReachLaterSubscribers_WhenAnEarlierOneThrows()
    {
        ArmAProvenLeg();
        var reached = new List<string>();
        _sut.NoCallerDialBegan += _ => throw new InvalidOperationException("subscriber fault");
        _sut.NoCallerDialBegan += reached.Add;

        var act = () => _sut.OnDialBeginReported(null, "x.1", "PJSIP/agent1-00000001");

        act.Should().NotThrow("nothing a subscriber throws leaves the table");
        reached.Should().Equal("x.1");
    }

    [Fact]
    public void NoCallerDialBegan_ShouldNoticeAHeldDestinationOnlyOncePerArm_WhenTheDialNamesNoDialingChannel()
    {
        _sut.OnNewChannel("armed.1", "PJSIP/agent1-00000001", ChannelState.Down);
        _sut.OnNewChannel("plain.1", "PJSIP/agent1-00000002", ChannelState.Down);
        var heard = new List<string>();
        _sut.NoCallerDialBegan += heard.Add;
        _sut.ArmNoCallerDialNotice(_sut.GetByUniqueId("armed.1")!);

        _sut.OnDialBeginReported(null, "plain.1", "PJSIP/agent1-00000002");
        _sut.OnDialBeginReported(null, "unheld.1", "PJSIP/agent1-00000003");
        _sut.OnDialBeginReported(null, "armed.1", "PJSIP/agent1-00000001");
        _sut.OnDialBeginReported(null, "armed.1", "PJSIP/agent1-00000001");
        _sut.OnDialBeginReported(null, "unheld.1", "PJSIP/agent1-00000003");

        heard.Should().Equal(["unheld.1", "armed.1"],
            "a held destination is noticed only when armed, and the dial spends the arm; one the table does not hold is "
            + "noticed while any channel is armed, and with none armed no call's proof is left for it to change");
    }

    [Fact]
    public void NoCallerDialBegan_ShouldNotNoticeAnArmedChannel_WhenItLeftTheTable()
    {
        _sut.OnNewChannel("armed.1", "PJSIP/agent1-00000001", ChannelState.Down);
        var heard = new List<string>();
        _sut.NoCallerDialBegan += heard.Add;
        _sut.ArmNoCallerDialNotice(_sut.GetByUniqueId("armed.1")!);

        _sut.OnHangup("armed.1");
        _sut.OnDialBeginReported(null, "unheld.1", "PJSIP/agent1-00000003");

        heard.Should().BeEmpty("the arm left the table with its channel, so no channel is armed any more");
    }

    /// <summary>
    /// The server's test before a dial with no caller: such a dial is passed into the table only when someone would hear
    /// it, so with only the internal notice subscribed and no channel armed it costs that test and no call.
    /// </summary>
    [Fact]
    public void ForwardsDialWithoutCaller_ShouldBeTrueOnlyWhileAChannelIsArmed_WhenOnlyTheNoCallerNoticeIsSubscribed()
    {
        _sut.OnNewChannel("armed.1", "PJSIP/agent1-00000001", ChannelState.Down);
        var noSubscriber = _sut.ForwardsDialWithoutCaller;
        _sut.NoCallerDialBegan += _ => { };
        var subscribedNoneArmed = _sut.ForwardsDialWithoutCaller;
        _sut.ArmNoCallerDialNotice(_sut.GetByUniqueId("armed.1")!);
        var armed = _sut.ForwardsDialWithoutCaller;
        _sut.OnDialBeginReported(null, "armed.1", "PJSIP/agent1-00000001");
        var armSpent = _sut.ForwardsDialWithoutCaller;
        _sut.DialBegan += _ => { };
        var publicSubscriber = _sut.ForwardsDialWithoutCaller;

        using var scope = new FluentAssertions.Execution.AssertionScope();
        noSubscriber.Should().BeFalse("no one hears a dial with no caller");
        subscribedNoneArmed.Should().BeFalse("with no channel armed the notice would take no such dial, wherever it points");
        armed.Should().BeTrue("an armed channel's next dial with no caller is noticed");
        armSpent.Should().BeFalse("the dial spent the only arm");
        publicSubscriber.Should().BeTrue("a subscriber to the public event hears every dial that names a destination");
    }

    [Fact]
    public void DialEntries_ShouldAllocateNothingForADialWithACaller_WhenOnlyTheNoCallerNoticeIsSubscribed()
    {
        var manager = Preloaded();
        var heard = 0;
        manager.NoCallerDialBegan += _ => heard++;

        var allocated = Measure(() =>
        {
            foreach (var id in UniqueIds)
            {
                manager.OnDialBeginReported(id, "dest", "PJSIP/dest");
                manager.OnDialEndReported(id, "dest", "ANSWER");
                manager.OnDialBeginReported("unheld", "dest", "PJSIP/dest");
            }
        });

        using var scope = new FluentAssertions.Execution.AssertionScope();
        allocated.Should().Be(0,
            "the internal notice carries only a dial with no dialing channel: a dial with one queues nothing for it");
        heard.Should().Be(0);
        manager.ForwardsDialWithoutCaller.Should().BeFalse("with no channel armed the server passes no dial with no caller in");
    }

    [Fact]
    public void CallerDialNotices_ShouldCarryEachPairAfterThePublicEvent_WhenTheTableHoldsTheDialingChannel()
    {
        _sut.OnNewChannel("a.1", "PJSIP/trunk-00000001", ChannelState.Ring);
        var order = new List<string>();
        _sut.ChannelDialBegin += c => order.Add($"ChannelDialBegin {c.UniqueId}");
        _sut.ChannelDialEnd += c => order.Add($"ChannelDialEnd {c.UniqueId} {c.DialStatus}");
        _sut.CallerDialBegan += (c, dest) => order.Add($"CallerDialBegan {c.UniqueId}>{dest}");
        _sut.CallerDialEnded += (c, dest, status) => order.Add($"CallerDialEnded {c.UniqueId}>{dest} {status}");

        _sut.OnDialBeginReported("a.1", "b.1", "PJSIP/agent1-00000002");
        _sut.OnDialBeginReported("a.1", "b.2", "PJSIP/agent2-00000003");
        _sut.OnDialEndReported("a.1", "b.1", "NOANSWER");
        _sut.OnDialEndReported("a.1", "b.2", "ANSWER");
        _sut.OnDialBeginReported("unheld", "b.3", "PJSIP/agent3-00000004");
        _sut.OnDialEndReported("a.1", null, "CANCEL");

        order.Should().Equal(
        [
            "ChannelDialBegin a.1", "CallerDialBegan a.1>b.1",
            "ChannelDialBegin a.1", "CallerDialBegan a.1>b.2",
            "ChannelDialEnd a.1 NOANSWER", "CallerDialEnded a.1>b.1 NOANSWER",
            "ChannelDialEnd a.1 ANSWER", "CallerDialEnded a.1>b.2 ANSWER",
            "ChannelDialEnd a.1 CANCEL",
        ], "each pair travels with the public event of its dial; a dial naming no destination carries no pair");
    }

    [Fact]
    public void CallerDialNotices_ShouldReachLaterSubscribers_WhenAnEarlierOneThrows()
    {
        _sut.OnNewChannel("a.1", "PJSIP/trunk-00000001", ChannelState.Ring);
        var reached = new List<string>();
        _sut.CallerDialBegan += (_, _) => throw new InvalidOperationException("subscriber fault");
        _sut.CallerDialBegan += (c, dest) => reached.Add($"{c.UniqueId}>{dest}");
        _sut.CallerDialEnded += (_, _, _) => throw new InvalidOperationException("subscriber fault");
        _sut.CallerDialEnded += (c, dest, status) => reached.Add($"{c.UniqueId}>{dest} {status}");

        var act = () =>
        {
            _sut.OnDialBeginReported("a.1", "b.1", "PJSIP/agent1-00000002");
            _sut.OnDialEndReported("a.1", "b.1", "BUSY");
        };

        act.Should().NotThrow("nothing a subscriber throws leaves the table");
        reached.Should().Equal("a.1>b.1", "a.1>b.1 BUSY");
    }

    [Fact]
    public void CallerDialNotices_ShouldQueueNothingMore_WhenTheyAreHeardWithThePublicEventsOfTheDial()
    {
        var alone = Preloaded();
        alone.ChannelDialBegin += _ => { };
        alone.ChannelDialEnd += _ => { };
        var both = Preloaded();
        both.ChannelDialBegin += _ => { };
        both.ChannelDialEnd += _ => { };
        var pairs = 0;
        both.CallerDialBegan += (_, _) => pairs++;
        both.CallerDialEnded += (_, _, _) => pairs++;

        var publicOnly = Measure(() => Dial(alone));
        var withPairs = Measure(() => Dial(both));
        pairs = 0;
        Dial(both);

        using var scope = new FluentAssertions.Execution.AssertionScope();
        withPairs.Should().Be(publicOnly, "the pair rides the public event's queued notification");
        pairs.Should().Be(2 * Channels, "premise: each dial of a round raises its pair");

        static void Dial(ChannelManager manager)
        {
            foreach (var id in UniqueIds)
            {
                manager.OnDialBeginReported(id, "dest", "PJSIP/dest");
                manager.OnDialEndReported(id, "dest", "ANSWER");
            }
        }
    }

    /// <summary>
    /// The session engine hears a dial with no caller through the internal notice alone: once it is attached, a dial
    /// whose dialing channel the table does not hold still queues nothing, so nothing in the engine listens on the
    /// public <see cref="ChannelManager.DialBegan"/>.
    /// </summary>
    [Fact]
    public async Task OnDialBeginReported_ShouldAllocateNothingForADialWithACaller_WhenOnlyASessionEngineIsAttached()
    {
        var server = new VerbaraServer(Substitute.For<IAmiConnection>(), NullLogger<VerbaraServer>.Instance);
        await using (server)
        {
            var sessions = new CallSessionManager(
                Options.Create(new SessionOptions()), NullLogger<CallSessionManager>.Instance, new NullStore());
            await using (sessions)
            {
                sessions.AttachToServer(server, "srv-1");
                var channels = server.Channels;

                var allocated = Measure(() =>
                {
                    foreach (var id in UniqueIds)
                        channels.OnDialBeginReported(id, "dest", "PJSIP/dest");
                });

                using var scope = new FluentAssertions.Execution.AssertionScope();
                allocated.Should().Be(0,
                    "the engine reads a dial with no caller from the internal notice, so a dial with one queues nothing");
                channels.ForwardsDialWithoutCaller.Should().BeFalse(
                    "the attached engine armed no channel, so the server passes no dial with no caller in");
            }
        }
    }

    [Fact]
    public void ChannelDialplanStep_ShouldBeRaisedAfterTheLocationMoves_WhenANewextenIsApplied()
    {
        _sut.OnNewChannel("a.1", "PJSIP/trunk-00000001", ChannelState.Ring, context: "from-trunk", exten: "s");
        var steps = new List<string>();
        _sut.ChannelDialplanStep += c => steps.Add($"{c.UniqueId} {c.Context},{c.Extension},{c.Priority} {c.ExtensionHistory.Count}");

        _sut.OnNewExten("a.1", "ivr", "s", 1);
        _sut.OnNewExten("a.1", "ivr", "s", 2);

        steps.Should().Equal("a.1 ivr,s,1 1", "a.1 ivr,s,2 2");
    }

    [Fact]
    public void ChannelDialplanStep_ShouldNotBeRaised_WhenTheReportIsIgnored()
    {
        _sut.OnNewChannel("a.1", "PJSIP/trunk-00000001", ChannelState.Ring);
        var steps = 0;
        _sut.ChannelDialplanStep += _ => steps++;

        _sut.OnNewExten("unknown.1", "ivr", "s", 1);
        _sut.OnNewExten("a.1", null, "s", 1);
        _sut.OnNewExten("a.1", "ivr", "", 1);
        _sut.OnNewExten("a.1", "ivr", "s", null);

        steps.Should().Be(0, "a report the table ignores is no step");
    }

    [Fact]
    public void ChannelDialplanStep_ShouldReachLaterSubscribers_WhenAnEarlierOneThrows()
    {
        _sut.OnNewChannel("a.1", "PJSIP/trunk-00000001", ChannelState.Ring);
        var reached = 0;
        _sut.ChannelDialplanStep += _ => throw new InvalidOperationException("subscriber fault");
        _sut.ChannelDialplanStep += _ => reached++;

        var act = () => _sut.OnNewExten("a.1", "ivr", "s", 1);

        act.Should().NotThrow();
        reached.Should().Be(1);
        _sut.GetByUniqueId("a.1")!.Priority.Should().Be(1);
    }

    private static ChannelManager Preloaded()
    {
        var manager = new ChannelManager(NullLogger.Instance);
        foreach (var id in UniqueIds)
            manager.OnNewChannel(id, "PJSIP/" + id, ChannelState.Ring);
        return manager;
    }

    /// <summary>A store that saves nothing; the test reads only the channel table's allocations.</summary>
    private sealed class NullStore : SessionStoreBase
    {
        public override ValueTask SaveAsync(CallSession session, CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }

    // Rounds until two readings in a row agree (AllocationReadings): a single reading can be a few bytes to a few
    // kilobytes off when a background collection runs while it is taken.
    private static long Measure(Action round) => AllocationReadings.Measure(round);
}
