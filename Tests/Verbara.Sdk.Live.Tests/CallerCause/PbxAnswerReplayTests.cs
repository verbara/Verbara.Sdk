using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// Captured calls replayed through the real connection into the session engine: the dialplan's own answer of an inbound
/// call is recorded as the call's PBX answer time, and it is not a connection. A call that only the PBX answered ends
/// with no connected time and no talk time; a member that answers later connects the call once; a dial or an originate
/// that names the caller's channel keeps the answer from being the PBX's while it is open or once it answered. An
/// answered call that no dial or queue reached ends completed on a hang-up cause of 0, which it keeps.
/// </summary>
/// <remarks>
/// <para>
/// <c>pbx-answer-asterisk-{22.12.0,23.6.0,24.0.0}.raw</c>: steps <c>c1-ivr-1</c> (the dialplan runs <c>Answer()</c>,
/// waits and hangs up), <c>c1-ivr-dial-1</c> (<c>Answer()</c>, then a <c>Dial()</c> that an endpoint answers),
/// <c>c1-ivr-queue-1</c> (<c>Answer()</c>, then a <c>Queue()</c> whose member answers), <c>c1-dial-1</c> (a plain
/// <c>Dial()</c> that an endpoint answers, no <c>Answer()</c> before it) and <c>c2-tmo-answer-1</c> (a queue that times
/// out, then <c>Answer()</c>). Reduced with <c>scripts/capture-ami-recording.py reduce --drop-events VarSet
/// --keep-steps c1-dial-1,c1-ivr-1,c1-ivr-dial-1,c1-ivr-queue-1,c2-tmo-answer-1</c> from the taps captured on
/// 2026-12-07 21:41, 21:50 and 22:02 UTC with the capture driver
/// <c>17cffbb75382bd3c56b59b44dd83ff3d4acfd86a24250e9255373e8366d22db4</c>, on the CI images
/// <c>sha256:5bc7abc363980eb4806f09e0a5482bb4018cf1bcab46f3bb18632ad184bb1ed4</c> (22.12.0),
/// <c>sha256:be9d4303945c…</c> (23.6.0) and <c>sha256:d124df51e57a…</c> (24.0.0); source taps
/// <c>c5c5b8a2a89ddbaa…</c>, <c>87759bcee2be7c31…</c>, <c>e2a71072908a7f8f…</c>; 287 frames kept each, 3 UUIDs
/// replaced. Files: <c>c854669f5144d99a…</c>, <c>52e14ae7cdeb29a8…</c>, <c>85ab19b0cfff775a…</c>.
/// </para>
/// <para>
/// <c>pbx-answer-applications-asterisk-{22.12.0,23.6.0,24.0.0}.raw</c>: steps <c>a1-1</c> (<c>Playback()</c> without
/// <c>noanswer</c>, which answers by itself), <c>a2-1</c> (<c>Progress()</c> with early media, then a <c>Dial()</c>
/// that an endpoint answers) and <c>a3-1</c> (<c>Dial()</c> of an endpoint that does not answer within its 3 s timeout,
/// then <c>Answer()</c>). Reduced with <c>--drop-events VarSet --keep-steps a1-1,a2-1,a3-1</c> from the taps captured
/// on 2026-12-08 13:04, 13:27 and 13:49 UTC, same driver and images; source taps <c>b740a30267fe1ffa…</c>,
/// <c>17136a70a80bec6a…</c>, <c>e5c4232548d1b855…</c>; 146 frames kept each, 1 UUID replaced. Files:
/// <c>8afc9aea62a0f21d…</c>, <c>e0868c1fbadb6fe6…</c>, <c>785251e608a6f351…</c>.
/// </para>
/// <para>
/// In both workloads the driver originates a channel that loops back into the PBX as the inbound call under test: the
/// first channel of the step that is created ringing and is its own call. The originate (step <c>o1-1</c> of
/// <c>dial-and-transfer-ids-*</c>, provenance in <see cref="CallerCauseEndingReplayTests"/>) is the control whose far
/// end's answer stays a connection. Step <c>o3-1</c> of the same recordings originates the endpoint into an application
/// that returns, and step <c>R1</c> of <c>conference-relief-cause-*</c> (<see cref="ConferenceReliefCapture"/>) relieves a
/// conference participant: every channel of the first, and the relieved participant, hang up with cause 0. Every frame is
/// replayed as recorded.
/// </para>
/// </remarks>
public sealed class PbxAnswerReplayTests
{
    public static TheoryData<string> Images => new("22.12.0", "23.6.0", "24.0.0");

    private static IReadOnlyList<CapturedFrame> Shapes(string image) =>
        ConferenceReliefCapture.Read($"pbx-answer-asterisk-{image}.raw");

    private static IReadOnlyList<CapturedFrame> Applications(string image) =>
        ConferenceReliefCapture.Read($"pbx-answer-applications-asterisk-{image}.raw");

    /// <summary>The inbound call of a step: the first channel created ringing that is its own call.</summary>
    private static string InboundCall(IReadOnlyList<CapturedFrame> frames, string step) =>
        ConferenceReliefCapture.Of(frames, step)
            .First(f => f.Is("Newchannel") && f.Header("Uniqueid") == f.Header("Linkedid")
                && f.Header("ChannelState") == "4")
            .Header("Uniqueid")!;

    /// <summary>
    /// The call took place and is over, and its ending keeps the cause Asterisk sent: completed, not defined, with no
    /// reload marker, and one call-ended event that says the same.
    /// </summary>
    private static void ShouldEndCompletedKeepingCause0(CallerCauseRig rig, CallSession call, bool talkTime, string because)
    {
        var endings = string.Join(";", rig.Events.OfType<CallEndedEvent>().Where(e => e.SessionId == call.SessionId)
            .Select(e => $"{e.FinalState}/{e.Cause}/talk={e.TalkTime.HasValue}"));
        call.Events.Should().NotContain(e => e.Type == CallSessionEventType.Dialing || e.Type == CallSessionEventType.QueueJoined
            || e.Type == CallSessionEventType.Connected, "premise: the call never left its initial state, {0}", because);
        call.State.Should().Be(CallSessionState.Completed, because);
        call.HangupCause.Should().Be(HangupCause.NotDefined, "the cause is the one Asterisk sent, {0}", because);
        call.Metadata.Should().NotContainKey(CallSessionManager.EndingProvenanceKey, "its hang-up was observed, {0}", because);
        endings.Should().Be($"Completed/NotDefined/talk={talkTime}", because);
    }

    /// <summary>The ended inbound call of <paramref name="step"/> and how many call-connected events it published.</summary>
    private static async Task<(CallSession Call, int Connected)> ReplayAsync(IReadOnlyList<CapturedFrame> frames,
        string step, string? linkedId = null)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await rig.ReplayAsync(frames, step);
        var call = rig.Ended(linkedId ?? InboundCall(frames, step));
        return (call, rig.Events.OfType<CallConnectedEvent>().Count(e => e.SessionId == call.SessionId));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task PbxAnswer_ShouldBeTheCallersAnswerAndNoConnection_WhenTheCapturedDialplanAnswersAnIvrCall(string image)
    {
        var (call, connected) = await ReplayAsync(Shapes(image), "c1-ivr-1");

        using var scope = new AssertionScope();
        call.PbxAnsweredAt.Should().NotBeNull("the caller's own answer came before any dial or queue named it");
        call.PbxAnsweredAt.Should().Be(call.AnsweredInInitialStateAt, "the PBX answer is the time the answer was observed");
        connected.Should().Be(0, "the PBX's answer is not a connection");
        call.State.Should().Be(CallSessionState.Completed, "the PBX hung it up with normal clearing");
        call.HangupCause.Should().Be(HangupCause.NormalClearing);
        call.ConnectedAt.Should().BeNull("no party answered the call");
        call.TalkTime.Should().BeNull();
        call.WaitTime.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task PbxAnswer_ShouldBeTheCallersAnswer_WhenTheCapturedCallRunsAnApplicationThatAnswersByItself(string image)
    {
        var (call, connected) = await ReplayAsync(Applications(image), "a1-1");

        using var scope = new AssertionScope();
        call.PbxAnsweredAt.Should().NotBeNull("Playback() without noanswer answers the caller's channel itself");
        connected.Should().Be(0);
        call.ConnectedAt.Should().BeNull();
        call.TalkTime.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task Ending_ShouldBeCompletedWithNoConnectedTime_WhenTheCapturedCallOnlyThePbxAnsweredHangsUpWithCause0(string image)
    {
        var frames = Applications(image);
        await using var rig = await CallerCauseRig.StartAsync();

        await rig.ReplayAsync(frames, "a1-1");

        var call = rig.Ended(InboundCall(frames, "a1-1"));
        using var scope = new AssertionScope();
        ShouldEndCompletedKeepingCause0(rig, call, talkTime: false, "Playback() answered it and the caller left");
        call.PbxAnsweredAt.Should().NotBeNull();
        call.PbxAnsweredAt.Should().Be(call.AnsweredInInitialStateAt);
        call.ConnectedAt.Should().BeNull("only the PBX answered");
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task Ending_ShouldBeCompletedFromTheFarEndsAnswer_WhenTheCapturedOriginatesApplicationReturnsWithCause0(string image)
    {
        var frames = ConferenceReliefCapture.Read($"dial-and-transfer-ids-asterisk-{image}.raw");
        var originated = ConferenceReliefCapture.Of(frames, "o3-1")
            .First(f => f.Is("DialBegin") && f.Header("Uniqueid") is null).Header("DestUniqueid")!;
        await using var rig = await CallerCauseRig.StartAsync();

        await rig.ReplayAsync(frames, "o3-1");

        var call = rig.Ended(originated);
        var endpointsOwn = rig.Ended(InboundCall(frames, "o3-1"));
        using var scope = new AssertionScope();
        ShouldEndCompletedKeepingCause0(rig, call, talkTime: true, "the far end answered and the application returned");
        call.PbxAnsweredAt.Should().BeNull("a dial named the originated channel and was open at its answer");
        call.ConnectedAt.Should().NotBeNull("the far end's answer is the call's connected time");
        call.ConnectedAt.Should().Be(call.AnsweredInInitialStateAt);
        ShouldEndCompletedKeepingCause0(rig, endpointsOwn, talkTime: false, "the answering endpoint's own inbound call");
        endpointsOwn.PbxAnsweredAt.Should().NotBeNull();
        endpointsOwn.ConnectedAt.Should().BeNull("only the PBX answered it");
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task Ending_ShouldBeCompleted_WhenTheCapturedConferenceParticipantIsRelievedAndHangsUpWithCause0(string image)
    {
        const string step = ConferenceReliefCapture.InboundRelief;
        var frames = ConferenceReliefCapture.Read($"conference-relief-cause-asterisk-{image}.raw");
        var relieved = ConferenceReliefCapture.Of(frames, step).Single(f => f.Is("ConfbridgeJoin") && f.ActionId is null)
            .Header("Uniqueid")!;
        await using var rig = await CallerCauseRig.StartAsync();

        await rig.ReplayAsync(frames, step);

        var call = rig.Ended(relieved);
        using var scope = new AssertionScope();
        ShouldEndCompletedKeepingCause0(rig, call, talkTime: false,
            "the dialplan answered the participant, and entering a conference moved it out of no state");
        call.ConnectedAt.Should().BeNull("only the PBX answered");
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task PbxAnswer_ShouldStayAndOneConnectionFollow_WhenAMemberAnswersTheCapturedCallAfterThePbx(string image)
    {
        foreach (var step in new[] { "c1-ivr-dial-1", "c1-ivr-queue-1" })
        {
            var (call, connected) = await ReplayAsync(Shapes(image), step);

            using var scope = new AssertionScope();
            call.PbxAnsweredAt.Should().NotBeNull("{0}: the dialplan answered before it dialed or queued", step);
            connected.Should().Be(1, "{0}: the member's answer is the call's one connection", step);
            call.ConnectedAt.Should().BeAfter(call.PbxAnsweredAt!.Value, "{0}: the member answered later", step);
            call.TalkTime.Should().NotBeNull(step);
        }
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task PbxAnswer_ShouldBeAbsent_WhenTheCapturedCallsAnswerComesFromADialItsCallerRan(string image)
    {
        // Controls: a plain dial, and early media then a dial, connect the call as the previous release does.
        foreach (var (frames, step) in new[] { (Shapes(image), "c1-dial-1"), (Applications(image), "a2-1") })
        {
            var (call, connected) = await ReplayAsync(frames, step);

            using var scope = new AssertionScope();
            call.PbxAnsweredAt.Should().BeNull("{0}: the caller answered only once its dial was answered", step);
            connected.Should().Be(1, step);
            call.State.Should().Be(CallSessionState.Completed, step);
            call.TalkTime.Should().NotBeNull(step);
        }
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task Ending_ShouldBeFailedWithNoConnection_WhenTheCapturedDialplanAnswersAfterADialNobodyAnswered(string image)
    {
        var (call, connected) = await ReplayAsync(Applications(image), "a3-1");

        using var scope = new AssertionScope();
        call.PbxAnsweredAt.Should().NotBeNull("the dial that named the caller ended unanswered before its answer");
        connected.Should().Be(0, "the PBX's answer does not connect a dialing call");
        call.State.Should().Be(CallSessionState.Failed, "a call only the PBX answered after a dial nobody answered fails");
        call.HangupCause.Should().Be(HangupCause.NotDefined, "a cause of 0 completes no call that was dialed");
        call.ConnectedAt.Should().BeNull();
        call.TalkTime.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task PbxAnswer_ShouldBeTheCallersAnswer_WhenTheCapturedDialplanAnswersAfterAQueueThatTimedOut(string image)
    {
        var (call, connected) = await ReplayAsync(Shapes(image), "c2-tmo-answer-1");

        using var scope = new AssertionScope();
        call.PbxAnsweredAt.Should().NotBeNull("the queue visit had ended and its member's dial was closed unanswered");
        connected.Should().Be(0);
        call.State.Should().Be(CallSessionState.Failed, "a call never connected and back from an unanswered visit fails");
        call.HangupCause.Should().Be(HangupCause.NotDefined, "a cause of 0 completes no call that was queued");
        call.ConnectedAt.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task Ending_ShouldKeepTheFarEndsConnection_WhenTheCapturedOriginatesFarEndAnswers(string image)
    {
        var frames = ConferenceReliefCapture.Read($"dial-and-transfer-ids-asterisk-{image}.raw");
        var of = ConferenceReliefCapture.Of(frames, "o1-1");
        var originated = of.First(f => f.Is("DialBegin") && f.Header("Uniqueid") is null).Header("DestUniqueid")!;

        var (call, connected) = await ReplayAsync(frames, "o1-1", originated);

        using var scope = new AssertionScope();
        call.PbxAnsweredAt.Should().BeNull("a dial named the originated channel and was open at its answer");
        connected.Should().Be(0, "an originate's answer in the initial state is recorded, not announced");
        call.State.Should().Be(CallSessionState.Completed);
        call.ConnectedAt.Should().NotBeNull("the far end's answer is the call's connected time");
        call.TalkTime.Should().NotBeNull();
    }
}
