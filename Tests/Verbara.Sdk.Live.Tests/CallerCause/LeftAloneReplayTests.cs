using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// Captured calls replayed through the real connection into the session engine: a connected call whose agent hangs up
/// while its caller's dialplan carries on is left alone from the caller's first dialplan step after it left the bridge
/// empty, announced once; a caller that hangs up first, a transfer and a call that is never connected are never left
/// alone this way.
/// </summary>
/// <remarks>
/// <para>
/// <c>left-alone-dial-g-asterisk-{22.12.0,23.6.0,24.0.0}.raw</c>: steps <c>c2-g-1</c> to <c>c2-g-10</c> (an inbound
/// call answered by <c>Dial(…,g)</c>; the agent hangs up, the caller's dialplan goes on, then the PBX hangs it up).
/// <c>left-alone-caller-first-asterisk-*.raw</c>: steps <c>c2-tmo-dial-1</c> (a queue that times out, then a
/// <c>Dial()</c> an endpoint answers; the caller hangs up first), <c>c3-answered-1</c> (a queue member answers; the
/// caller hangs up first) and <c>c3-after-tmo-1</c> (a queue that times out, then a second queue whose member answers).
/// Reduced with <c>scripts/capture-ami-recording.py reduce --drop-events VarSet,DeviceStateChange,ExtensionStatus
/// --keep-steps …</c> from the taps captured on 2026-12-07 21:41, 21:50 and 22:02 UTC (the source taps of
/// <see cref="PbxAnswerReplayTests"/>'s <c>pbx-answer-*</c>; tap sha256 <c>c5c5b8a2a89ddbaa…</c>,
/// <c>87759bcee2be7c31…</c>, <c>e2a71072908a7f8f…</c>), same driver and images.
/// </para>
/// <para>
/// <c>left-alone-shapes-asterisk-*.raw</c>: steps <c>n1-1</c> (a <c>Dial()</c> without <c>g</c> whose agent hangs up
/// first), <c>t3-1</c> (a <c>Local</c> member's optimization), <c>q1-1</c> (the agent hangs up and the dialplan sends the
/// caller to a queue whose member answers) and <c>h1-1</c> (the caller is put on hold, the agent hangs up and the
/// dialplan runs <c>Wait()</c>). Reduced the same way from the taps captured on 2026-12-08 13:04, 13:27 and 13:49 UTC
/// (the source taps of <c>pbx-answer-applications-*</c>; tap sha256 <c>b740a30267fe1ffa…</c>, <c>17136a70a80bec6a…</c>,
/// <c>e5c4232548d1b855…</c>). The blind transfers <c>t1-1</c> and <c>d3-1</c>, and the
/// attended transfer <c>t2-1</c>, are replayed from <c>dial-and-transfer-ids-*</c> and
/// <c>overlapping-hold-and-caller-cause-*</c> (provenance in <see cref="CallerCauseEndingReplayTests"/>).
/// </para>
/// </remarks>
public sealed class LeftAloneReplayTests
{
    public static TheoryData<string> Images => new("22.12.0", "23.6.0", "24.0.0");

    private static IReadOnlyList<CapturedFrame> Recording(string name, string image) =>
        ConferenceReliefCapture.Read($"{name}-asterisk-{image}.raw");

    /// <summary>The inbound call of a step: the first channel created ringing that is its own call.</summary>
    private static string InboundCall(IReadOnlyList<CapturedFrame> frames, string step) =>
        ConferenceReliefCapture.Of(frames, step)
            .First(f => f.Is("Newchannel") && f.Header("Uniqueid") == f.Header("Linkedid")
                && f.Header("ChannelState") == "4")
            .Header("Uniqueid")!;

    /// <summary>The states <paramref name="call"/> read at each of its call-left-alone notifications.</summary>
    private static List<CallSessionState?> LeftAlone(CallerCauseRig rig, CallSession call) =>
        rig.Delivered.Where(d => d.Event is CallLeftAloneEvent && d.Event.SessionId == call.SessionId)
            .Select(d => d.State).ToList();

    private static async Task<(CallSession Call, List<CallSessionState?> LeftAlone, int Connected)> ReplayAsync(
        IReadOnlyList<CapturedFrame> frames, string step)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await rig.ReplayAsync(frames, step);
        var call = rig.Ended(InboundCall(frames, step));
        return (call, LeftAlone(rig, call),
            rig.Events.OfType<CallConnectedEvent>().Count(e => e.SessionId == call.SessionId));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task LeftAlone_ShouldBeEnteredOnceFromTheCallersFirstStep_WhenTheCapturedAgentHangsUpUnderDialG(string image)
    {
        var frames = Recording("left-alone-dial-g", image);
        await using var rig = await CallerCauseRig.StartAsync();
        var steps = Enumerable.Range(1, 10).Select(i => $"c2-g-{i}").ToList();
        foreach (var step in steps)
            await rig.ReplayAsync(frames, step);

        using var scope = new AssertionScope();
        foreach (var step in steps)
        {
            var call = rig.Ended(InboundCall(frames, step));
            LeftAlone(rig, call).Should().Equal([CallSessionState.LeftAlone],
                "{0}: the caller left the bridge empty and its next own report was a dialplan step; the entry is "
                + "announced once and the subscriber finds the call left alone", step);
            rig.Events.OfType<CallConnectedEvent>().Count(e => e.SessionId == call.SessionId).Should().Be(1,
                "{0}: only the agent's answer connected the call", step);
            call.State.Should().Be(CallSessionState.Completed, "{0}: the caller's own channel hung up normally", step);
            call.HangupCause.Should().Be(HangupCause.NormalClearing, step);
        }
    }

    public static TheoryData<string, string, string> NeverLeftAlone
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var image in new[] { "22.12.0", "23.6.0", "24.0.0" })
            {
                // The caller hangs up first: it leaves a bridge someone is still in, and its next report is a hang-up.
                data.Add("pbx-answer", "c1-dial-1", image);
                data.Add("pbx-answer", "c1-ivr-dial-1", image);
                data.Add("pbx-answer", "c1-ivr-queue-1", image);
                // Never connected: a queue times out and the dialplan answers the caller itself.
                data.Add("pbx-answer", "c2-tmo-answer-1", image);
                data.Add("pbx-answer", "c1-ivr-1", image);
                data.Add("left-alone-caller-first", "c2-tmo-dial-1", image);
                data.Add("left-alone-caller-first", "c3-answered-1", image);
                // The agent hangs up first under a Dial() without g: the caller's next report is a hang-up.
                data.Add("left-alone-shapes", "n1-1", image);
                // A Local member's optimization moves the caller between bridges, never leaving it alone.
                data.Add("left-alone-shapes", "t3-1", image);
                // A blind transfer: the caller's step at the target comes before its leave; and an attended transfer.
                data.Add("dial-and-transfer-ids", "t1-1", image);
                data.Add("dial-and-transfer-ids", "t2-1", image);
                data.Add("overlapping-hold-and-caller-cause", "d3-1", image);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(NeverLeftAlone))]
    public async Task LeftAlone_ShouldNeverBeEntered_WhenTheCapturedCallsCallerHangsUpFirstOrIsTransferred(string recording,
        string step, string image)
    {
        var (call, leftAlone, _) = await ReplayAsync(Recording(recording, image), step);

        using var scope = new AssertionScope();
        leftAlone.Should().BeEmpty("{0} {1}: no dialplan step of the caller follows a bridge it left empty", step, image);
        call.State.Should().NotBe(CallSessionState.LeftAlone);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task LeftAlone_ShouldPassThroughToQueuedAndConnected_WhenTheCapturedDialplanSendsTheCallerToAQueue(string image)
    {
        var (call, leftAlone, connected) = await ReplayAsync(Recording("left-alone-shapes", image), "q1-1");

        using var scope = new AssertionScope();
        leftAlone.Should().Equal([CallSessionState.LeftAlone],
            "the agent hung up and the caller's dialplan carried on into the queue");
        connected.Should().Be(2, "the first agent's answer, then the queue member's");
        call.State.Should().Be(CallSessionState.Completed);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task LeftAlone_ShouldBeEnteredFromOnHoldAndKeepTheHoldRunning_WhenTheCapturedHeldCallersAgentHangsUp(string image)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var frames = Recording("left-alone-shapes", image);
        await rig.ReplayAsync(frames, "h1-1");
        var call = rig.Ended(InboundCall(frames, "h1-1"));

        using var scope = new AssertionScope();
        LeftAlone(rig, call).Should().Equal([CallSessionState.LeftAlone], "the held caller's dialplan carries on alone");
        rig.Delivered.Where(d => d.Event.SessionId == call.SessionId).Select(d => d.Event.GetType().Name)
            .Should().ContainInOrder(nameof(CallHeldEvent), nameof(CallLeftAloneEvent), nameof(CallEndedEvent));
        rig.Events.OfType<CallResumedEvent>().Should().BeEmpty("no end of hold was reported");
        call.HoldTime.Should().BeGreaterThan(TimeSpan.Zero, "the caller's hold runs to the ending");
        var leftAloneAt = rig.Events.OfType<CallLeftAloneEvent>().Single(e => e.SessionId == call.SessionId).Timestamp;
        call.HoldTime.Should().BeGreaterThan(call.CompletedAt!.Value - leftAloneAt,
            "the hold counts from the caller's hold, before the entry into the left-alone state, to the ending");
        call.State.Should().Be(CallSessionState.Completed);
    }
}
