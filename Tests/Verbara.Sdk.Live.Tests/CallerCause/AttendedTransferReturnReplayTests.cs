using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// Captured successful attended transfers into a bridge, replayed through the real connection into the session engine:
/// the transfer itself returns the call to connected, announced once after the transfer, and the call ends as a
/// connected call does. The blind transfer is the control: its call returns to connected on the caller's bridge entry,
/// as before.
/// </summary>
/// <remarks>
/// <para>
/// The captures are the ones the caller-cause replays read (<see cref="CallerCauseEndingReplayTests"/> names their
/// provenance): <c>dial-and-transfer-ids-asterisk-{22.12.0,23.6.0,24.0.0}.raw</c> step <c>t2-1</c> (the agent transfers
/// the caller to a second agent through a <c>Local</c> channel) and <c>t1-1</c> (a blind transfer), and
/// <c>caller-attended-transfer-asterisk-{22.12.0,23.6.0,24.0.0}.raw</c> step <c>tx1-1</c> (the caller transfers its
/// agent). On every one, the <c>Local</c> half that brings the destination enters the original bridge before
/// <c>AttendedTransfer</c>, whose destination is that same bridge, and nothing after it reports a connection.
/// </para>
/// <para>
/// Each attended replay is written in two parts: the frames up to and including <c>AttendedTransfer</c>, then the rest,
/// so the call can be read at the instant the transfer is delivered. Every frame is replayed as recorded unless a test
/// says it is written.
/// </para>
/// </remarks>
public sealed class AttendedTransferReturnReplayTests
{
    private const string AgentTransfersCaller = "t2-1";
    private const string CallerTransfersAgent = "tx1-1";
    private const string Blind = "t1-1";

    public static TheoryData<string, string> AttendedCases
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var image in new[] { "22.12.0", "23.6.0", "24.0.0" })
            {
                data.Add(image, AgentTransfersCaller);
                data.Add(image, CallerTransfersAgent);
            }
            return data;
        }
    }

    public static TheoryData<string> Images => new("22.12.0", "23.6.0", "24.0.0");

    private static IReadOnlyList<CapturedFrame> Read(string step, string image) =>
        ConferenceReliefCapture.Read(step == CallerTransfersAgent
            ? $"caller-attended-transfer-asterisk-{image}.raw"
            : $"dial-and-transfer-ids-asterisk-{image}.raw");

    /// <summary>The inbound call of a step: its creating channel arrived ringing and it has more than one leg.</summary>
    private static string InboundCall(IReadOnlyList<CapturedFrame> frames, string step)
    {
        var of = ConferenceReliefCapture.Of(frames, step);
        return of.Where(f => f.Is("Newchannel") && f.Header("Uniqueid") == f.Header("Linkedid")
                && f.Header("ChannelState") == "4")
            .Select(f => f.Header("Uniqueid")!)
            .First(id => of.Count(g => g.Is("Newchannel") && g.Header("Linkedid") == id) > 1);
    }

    /// <summary>Replays <paramref name="step"/> up to and including its <c>AttendedTransfer</c>, written by <paramref name="rewrite"/>.</summary>
    private static async Task<CapturedFrame> ReplayToTransferAsync(CallerCauseRig rig, IReadOnlyList<CapturedFrame> frames,
        string step, Func<CapturedFrame, string?>? rewrite = null)
    {
        var of = ConferenceReliefCapture.Of(frames, step);
        var transfer = of.Single(f => f.Is("AttendedTransfer"));
        var upTo = of.TakeWhile(f => !ReferenceEquals(f, transfer)).Append(transfer).ToHashSet();
        await rig.ReplayAsync(frames, step, f => upTo.Contains(f) ? rewrite is null ? f.Text : rewrite(f) : null);
        return transfer;
    }

    private static Task ReplayAfterTransferAsync(CallerCauseRig rig, IReadOnlyList<CapturedFrame> frames, string step,
        CapturedFrame transfer, Func<CapturedFrame, string?>? rewrite = null)
    {
        var of = ConferenceReliefCapture.Of(frames, step);
        var after = of.SkipWhile(f => !ReferenceEquals(f, transfer)).Skip(1).ToHashSet();
        return rig.ReplayAsync(frames, step, f => after.Contains(f) ? rewrite is null ? f.Text : rewrite(f) : null);
    }

    private static CallSession Live(CallerCauseRig rig, string linkedId) =>
        rig.Manager.ActiveSessions.Single(s => s.LinkedId == linkedId);

    [Theory]
    [MemberData(nameof(AttendedCases))]
    public async Task Transfer_ShouldReturnTheCallToConnected_WhenACapturedAttendedTransferJoinsTheCallInItsOwnBridge(
        string image, string step)
    {
        var frames = Read(step, image);
        var call = InboundCall(frames, step);
        await using var rig = await CallerCauseRig.StartAsync();

        var transfer = await ReplayToTransferAsync(rig, frames, step);

        var session = Live(rig, call);
        var mine = rig.Events.Where(e => e.SessionId == session.SessionId).ToList();
        var transferred = mine.OfType<CallTransferredEvent>().Should().ContainSingle("{0} {1}: one transfer", image, step).Which;
        var afterTransfer = mine.SkipWhile(e => e is not CallTransferredEvent).Skip(1).ToList();
        using (new AssertionScope())
        {
            transfer.Header("Result").Should().Be("Success", "premise");
            transfer.Header("DestBridgeUniqueid").Should().Be(transfer.Header("OrigBridgeUniqueid"), "premise");
            session.State.Should().Be(CallSessionState.Connected,
                "{0} {1}: the destination is already in the call's own bridge when the transfer is reported", image, step);
            var connected = afterTransfer.Should().ContainSingle("{0} {1}: exactly one notification after the transfer", image, step)
                .Which.Should().BeOfType<CallConnectedEvent>().Which;
            connected.Timestamp.Should().Be(transferred.Timestamp, "one clock read stamps the transfer and its return");
            connected.WaitTime.Should().Be(TimeSpan.Zero, "the wait since the transfer is zero");
            connected.QueueName.Should().BeNull();
        }

        await ReplayAfterTransferAsync(rig, frames, step, transfer);

        using var scope = new AssertionScope();
        var ended = rig.Events.OfType<CallEndedEvent>().Where(e => e.SessionId == session.SessionId).ToList();
        ended.Should().ContainSingle("{0} {1}: one ending", image, step);
        rig.EndingOf(call).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
            "{0} {1}: a connected call whose legs all clear normally completes", image, step);
        ended.Single().FinalState.Should().Be(CallSessionState.Completed);
        rig.Events.Where(e => e.SessionId == session.SessionId).OfType<CallConnectedEvent>().Should().HaveCount(2,
            "{0} {1}: the first answer and the transfer's return", image, step);
    }

    [Theory]
    [MemberData(nameof(AttendedCases))]
    public async Task Transfer_ShouldFindTheDestinationInLivesBridgeTable_WhenTheCapturedTransferIsDelivered(
        string image, string step)
    {
        var frames = Read(step, image);
        var call = InboundCall(frames, step);
        await using var rig = await CallerCauseRig.StartAsync();

        var transfer = await ReplayToTransferAsync(rig, frames, step);

        // The premise the return reads: by the recorded order, the Local half that brings the destination has entered
        // the destination bridge before the transfer is reported, so the bridge table already holds two of the call's
        // channels when the session engine handles the report.
        var bridge = rig.Server.Bridges.GetById(transfer.Header("DestBridgeUniqueid")!);
        bridge.Should().NotBeNull();
        var of = ConferenceReliefCapture.Of(frames, step);
        var callChannels = of.Where(f => f.Is("Newchannel") && f.Header("Linkedid") == call)
            .Select(f => f.Header("Uniqueid")!).ToHashSet(StringComparer.Ordinal);
        bridge!.Channels.Keys.Count(callChannels.Contains).Should().BeGreaterThanOrEqualTo(2, "{0} {1}", image, step);
        bridge.Channels.Keys.Should().Contain(k => k.Length > 0 && of.Any(f => f.Is("Newchannel")
            && f.Header("Uniqueid") == k && f.Header("Channel")!.StartsWith("Local/", StringComparison.Ordinal)),
            "{0} {1}: the destination's Local half is in", image, step);
    }

    [Theory]
    [MemberData(nameof(AttendedCases))]
    public async Task Transfer_ShouldEndTheTransferersHoldAtItsHangup_WhenTheCapturedCallGoesOnAfterTheTransfer(
        string image, string step)
    {
        var frames = Read(step, image);
        var call = InboundCall(frames, step);
        var of = ConferenceReliefCapture.Of(frames, step);
        await using var rig = await CallerCauseRig.StartAsync();

        var transfer = await ReplayToTransferAsync(rig, frames, step);

        var transferer = transfer.Header("OrigTransfererUniqueid")!;
        var hangup = of.Single(f => f.Is("Hangup") && f.Header("Uniqueid") == transferer);
        var session = Live(rig, call);
        using (new AssertionScope())
        {
            of.TakeWhile(f => !ReferenceEquals(f, transfer)).Should().Contain(f => f.Is("Hold") && f.Header("Uniqueid") == transferer,
                "premise: the transferer held the call");
            of.Should().NotContain(f => f.Is("Unhold") && f.Header("Uniqueid") == transferer, "premise: no end of hold is recorded");
            session.State.Should().Be(CallSessionState.Connected);
            session.IsHeldChannel(transferer).Should().BeTrue("{0} {1}: the transfer and the return do not end the hold", image, step);
        }

        // Then the frames after the transfer up to and including the transferer's hang-up, and the rest.
        var toHangup = of.SkipWhile(f => !ReferenceEquals(f, transfer)).Skip(1)
            .TakeWhile(f => !ReferenceEquals(f, hangup)).Append(hangup).ToHashSet();
        await rig.ReplayAsync(frames, step, f => toHangup.Contains(f) ? f.Text : null);

        var atHangup = session.HoldTime;
        var spin = new SpinWait();
        var readAt = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow - readAt < TimeSpan.FromMilliseconds(5))
            spin.SpinOnce();
        using (new AssertionScope())
        {
            rig.Manager.ActiveSessions.Should().Contain(session, "{0} {1}: premise: the call goes on after the hang-up", image, step);
            session.IsHoldRunning.Should().BeFalse("{0} {1}: the held channel hung up, so its hold is over", image, step);
            atHangup.Should().BePositive();
            session.HoldTime.Should().Be(atHangup, "{0} {1}: the hold time counts only to the hang-up while the call goes on", image, step);
            session.State.Should().Be(CallSessionState.Connected);
        }

        var rest = of.SkipWhile(f => !ReferenceEquals(f, hangup)).Skip(1).ToHashSet();
        await rig.ReplayAsync(frames, step, f => rest.Contains(f) ? f.Text : null);

        using var scope = new AssertionScope();
        rig.EndingOf(call).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing));
        session.HoldTime.Should().Be(atHangup, "{0} {1}: the ending adds nothing to a hold that already ended", image, step);
        rig.Events.Where(e => e.SessionId == session.SessionId).OfType<CallResumedEvent>().Should().BeEmpty(
            "the call was connected, not on hold, when the hold ended");
    }

    public static TheoryData<string, string> TeardownOrders
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var image in new[] { "22.12.0", "23.6.0", "24.0.0" })
                foreach (var order in new[] { "caller-leaves-first", "caller-leaves-last" })
                    data.Add(image, order);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(TeardownOrders))]
    public async Task Ending_ShouldCompleteWithNormalClearing_WhenTheCapturedBridgeLeavesAfterTheTransferAreReordered(
        string image, string order)
    {
        var frames = Read(AgentTransfersCaller, image);
        var call = InboundCall(frames, AgentTransfersCaller);
        await using var rig = await CallerCauseRig.StartAsync();
        var transfer = await ReplayToTransferAsync(rig, frames, AgentTransfersCaller);

        // Written: the frames after the transfer, with the caller's bridge leave and hang-up moved before every other
        // leg's frames, or after them.
        var of = ConferenceReliefCapture.Of(frames, AgentTransfersCaller);
        var after = of.SkipWhile(f => !ReferenceEquals(f, transfer)).Skip(1)
            .Where(f => !f.IsResponse && f.ActionId is null).ToList();
        bool IsCallers(CapturedFrame f) => f.Header("Uniqueid") == call && (f.Is("BridgeLeave") || f.Is("Hangup"));
        var callers = after.Where(IsCallers).ToList();
        var others = after.Where(f => !IsCallers(f)).ToList();
        var reordered = order == "caller-leaves-first" ? callers.Concat(others) : others.Concat(callers);
        foreach (var f in reordered)
            (await rig.Peer.WriteRawAsync(f.Text)).Should().BeTrue();
        await rig.FenceAsync();

        rig.EndingOf(call).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing), "{0} {1}", image, order);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task Ending_ShouldBeUnchanged_WhenTheCapturedBlindTransferReturnsOnTheCallersBridgeEntry(string image)
    {
        var frames = Read(Blind, image);
        var call = InboundCall(frames, Blind);
        await using var rig = await CallerCauseRig.StartAsync();

        await rig.ReplayAsync(frames, Blind);

        using var scope = new AssertionScope();
        rig.EndingOf(call).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing), "{0}", image);
        var session = rig.Ended(call);
        var mine = rig.Events.Where(e => e.SessionId == session.SessionId).ToList();
        mine.OfType<CallTransferredEvent>().Should().ContainSingle().Which.TransferType.Should().Be("Blind");
        mine.SkipWhile(e => e is not CallTransferredEvent).Skip(1).OfType<CallConnectedEvent>().Should().ContainSingle(
            "{0}: the caller's bridge entry returns the call, as before", image);
    }
}
