using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Channels;

namespace Verbara.Sdk.Live.Tests.Channels;

/// <summary>
/// What a change costs the channel table in heap bytes. Bytes, not time: the allocation counter is exact and
/// per thread, so these bounds hold on any machine, and every object counted escapes (into the outbox's list,
/// its execution-context frame or an entry's owner), so no JIT tier removes it.
/// </summary>
public sealed class ChannelManagerAllocationTests
{
    private const int Channels = 1_000;
    private const int WarmUpRounds = 3;

    // One queued entry, one drain frame and the two execution-context copies the drain's frame switch makes
    // (176 bytes on .NET 10), with slack for that copy's size across runtime versions. A capturing lambda per
    // change (the smallest regression of this kind) lands above it.
    private const int ObservedEventBound = 200;

    private static readonly string[] UniqueIds = Enumerable.Range(0, Channels)
        .Select(i => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{i}.1"))
        .ToArray();

    private static readonly string[] UnknownIds = Enumerable.Range(0, Channels)
        .Select(i => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"missing-{i}.1"))
        .ToArray();

    public enum Change
    {
        DialBegin,
        DialEnd,
        Hold,
        Unhold,
    }

    private int _observed;

    [Fact]
    public void OnNewState_ShouldAllocateNothing_WhenNoHandlerIsSubscribed()
    {
        var manager = Preloaded();

        var allocated = Measure(() =>
        {
            foreach (var id in UniqueIds)
                manager.OnNewState(id, ChannelState.Up);
        });

        allocated.Should().Be(0, "a state change nobody is subscribed to queues nothing");
    }

    [Fact]
    public void OnNewState_ShouldAllocateNothing_WhenTheChannelIsUnknown()
    {
        var manager = Preloaded();
        manager.ChannelStateChanged += Count;

        var allocated = Measure(() =>
        {
            foreach (var id in UnknownIds)
                manager.OnNewState(id, ChannelState.Up);
        });

        allocated.Should().Be(0, "a state change for a channel the table does not hold changes nothing and reports nothing");
        _observed.Should().Be(0);
    }

    [Fact]
    public void OnNewExtenAndOnNewCallerId_ShouldAllocateNothing_WhenTheChannelIsUnknown()
    {
        var manager = Preloaded();
        manager.ChannelAdded += Count;

        var allocated = Measure(() =>
        {
            foreach (var id in UnknownIds)
            {
                manager.OnNewExten(id, "ctx", "100", 2);
                manager.OnNewCallerId(id, "7100", "Capture");
            }
        });

        allocated.Should().Be(0, "a report for a channel the table does not hold changes nothing and costs nothing");
        manager.ChannelCount.Should().Be(Channels, "no channel is admitted");
        _observed.Should().Be(0);
    }

    [Theory]
    [InlineData(Change.DialBegin)]
    [InlineData(Change.DialEnd)]
    [InlineData(Change.Hold)]
    [InlineData(Change.Unhold)]
    public void OnChange_ShouldAllocateNothing_WhenNoHandlerIsSubscribed(Change change)
    {
        var manager = Preloaded();

        var allocated = Measure(() =>
        {
            foreach (var id in UniqueIds)
                Apply(manager, change, id);
        });

        allocated.Should().Be(0, $"a {change} nobody is subscribed to queues nothing");
    }

    [Fact]
    public void OnNewState_ShouldAllocateAtMostOneEntryAndOneFrame_WhenOneHandlerIsSubscribed()
    {
        var manager = Preloaded();
        manager.ChannelStateChanged += Count;

        var observedBefore = 0;
        var allocated = Measure(() =>
        {
            observedBefore = _observed;
            foreach (var id in UniqueIds)
                manager.OnNewState(id, ChannelState.Up);
        });

        (_observed - observedBefore).Should().Be(Channels, "every change reaches the subscribed handler");
        allocated.Should().BeLessThanOrEqualTo(
            (long)ObservedEventBound * Channels,
            "an observed change costs one queued entry and its drain, nothing captured per change");
    }

    [Fact]
    public void OnHangupBegun_ShouldAllocateNothing_WhenTheChannelIsNotArmedOrNoOneListens()
    {
        var unheard = Preloaded();
        var listened = Preloaded();
        listened.HangupBegunNoticed += Count;

        var allocated = Measure(() =>
        {
            foreach (var id in UniqueIds)
            {
                unheard.OnHangupBegun(id);
                listened.OnHangupBegun(id);
            }

            foreach (var id in UnknownIds)
                listened.OnHangupBegun(id);
        });

        using var scope = new AssertionScope();
        allocated.Should().Be(0, "a hang-up that begins on a channel nobody armed is kept on the channel and queues nothing");
        _observed.Should().Be(0);
        listened.ArmDialplanStepNotice(UniqueIds[0]).Should().BeFalse("the listened table kept the fact on the channel");
        unheard.ArmDialplanStepNotice(UniqueIds[0]).Should().BeTrue("with no one listening the report changed nothing");
    }

    [Fact]
    public void OnHangupBegun_ShouldRaiseOneNoticeAndSpendTheArm_WhenTheChannelIsArmed()
    {
        var manager = Preloaded();
        var noticed = new List<string>();
        var stepped = new List<string>();
        manager.HangupBegunNoticed += c => noticed.Add(c.UniqueId);
        manager.DialplanStepNoticed += c => stepped.Add(c.UniqueId);
        manager.ArmDialplanStepNotice(UniqueIds[0]).Should().BeTrue("premise: the channel is armed");

        manager.OnHangupBegun(UniqueIds[0]);
        manager.OnHangupBegun(UniqueIds[0]);
        manager.OnNewExten(UniqueIds[0], "on-hangup", "s", 1);

        using var scope = new AssertionScope();
        noticed.Should().Equal([UniqueIds[0]], "the first report spends the arm; the second finds none");
        stepped.Should().BeEmpty("the arm was spent by the hang-up, so the step that follows is not handed on");
        manager.ArmDialplanStepNotice(UniqueIds[0]).Should().BeFalse("a channel whose hang-up began is never armed again");
        manager.ArmDialplanStepNotice(UnknownIds[0]).Should().BeFalse("a channel the table does not hold is never armed");
    }

    [Fact]
    public void HasHangupBegun_ShouldReadTheStickyFact_WhenAListenerKeepsItAndTheTableHoldsTheChannel()
    {
        var listened = Preloaded();
        listened.HangupBegunNoticed += Count;
        var unheard = Preloaded();

        listened.OnHangupBegun(UniqueIds[0]);
        unheard.OnHangupBegun(UniqueIds[0]);

        using var scope = new AssertionScope();
        listened.HasHangupBegun(UniqueIds[0]).Should().BeTrue("the listened table kept the fact on the channel");
        listened.HasHangupBegun(UniqueIds[1]).Should().BeFalse("another channel's hang-up has not begun");
        listened.HasHangupBegun(UnknownIds[0]).Should().BeFalse("a channel the table does not hold reads not begun");
        unheard.HasHangupBegun(UniqueIds[0]).Should().BeFalse("with no one listening the report changed nothing");
    }

    [Fact]
    public void DisarmDialplanStepNotice_ShouldWithdrawTheArm_WhenTheChannelIsArmed()
    {
        var manager = Preloaded();
        var stepped = new List<string>();
        manager.DialplanStepNoticed += c => stepped.Add(c.UniqueId);
        manager.ArmDialplanStepNotice(UniqueIds[0]).Should().BeTrue("premise: the channel is armed");
        manager.ArmDialplanStepNotice(UniqueIds[1]).Should().BeTrue("premise: the channel is armed");

        manager.DisarmDialplanStepNotice(UniqueIds[0]);
        manager.DisarmDialplanStepNotice(UnknownIds[0]);
        manager.OnNewExten(UniqueIds[0], "ivr", "s", 1);
        manager.OnNewExten(UniqueIds[1], "ivr", "s", 1);

        stepped.Should().Equal([UniqueIds[1]],
            "the withdrawn channel's step is not handed on, the other armed channel's is, and an unknown id changes nothing");
    }

    private void Count(AsteriskChannel channel) => _observed++;

    private static ChannelManager Preloaded()
    {
        var manager = new ChannelManager(NullLogger.Instance);
        foreach (var id in UniqueIds)
            manager.OnNewChannel(id, "PJSIP/" + id, ChannelState.Ring);
        return manager;
    }

    private static void Apply(ChannelManager manager, Change change, string id)
    {
        switch (change)
        {
            case Change.DialBegin:
                manager.OnDialBegin(id, "dest", "PJSIP/dest", dialString: null);
                break;
            case Change.DialEnd:
                manager.OnDialEnd(id, "ANSWER");
                break;
            case Change.Hold:
                manager.OnHold(id, "default");
                break;
            case Change.Unhold:
                manager.OnUnhold(id);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change), change, null);
        }
    }

    // Warm-up rounds first, so tiering stubs and one-time initialisation fall before the measured round.
    // On an empty execution context, so the bytes read are the manager's and not the test runner's
    // (AllocationReadings.OnEmptyExecutionContext).
    private static long Measure(Action round) => AllocationReadings.OnEmptyExecutionContext(() =>
    {
        for (var i = 0; i < WarmUpRounds; i++)
            round();

        var before = GC.GetAllocatedBytesForCurrentThread();
        round();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    });
}
