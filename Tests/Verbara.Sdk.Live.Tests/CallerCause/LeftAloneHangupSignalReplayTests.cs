using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// Captured calls whose agent hangs up first, replayed through the real connection into the session engine: a dialplan
/// step that belongs to the caller's own hang-up (a hang-up handler's, or the <c>h</c> extension's) is not the dialplan
/// carrying on, so the call is never left alone; a caller whose dialplan carries on before its hang-up handler runs is
/// left alone once.
/// </summary>
/// <remarks>
/// <para>
/// <c>left-alone-hangup-signals-&lt;row&gt;-&lt;half&gt;-asterisk-{22.12.0,23.6.0,24.0.0}.raw</c>: in every row an
/// originated channel arrives as the inbound call I, an agent answers it and hangs up first, and I leaves its bridge
/// empty. Each row's ten calls are split in two files, steps <c>&lt;row&gt;-1</c> to <c>&lt;row&gt;-5</c> and
/// <c>&lt;row&gt;-6</c> to <c>&lt;row&gt;-10</c>, so each fits the capture driver's 256 KiB cap.
/// </para>
/// <list type="bullet">
/// <item><c>hh</c>: a hang-up handler pushed on I, then <c>Dial(PJSIP/agent1,15)</c>. After the leave Asterisk sends
/// I's <c>SoftHangupRequest</c>, then its <c>HangupHandlerRun</c>, then the handler's steps (context
/// <c>cellh-handler</c>, extension <c>s</c>), then I's <c>Hangup</c>.</item>
/// <item><c>q-hh</c>: the same handler, then <c>Queue()</c> with one static member, which answers. Same order as
/// <c>hh</c>; the queue does not continue.</item>
/// <item><c>hh-l</c>: the same handler, then a <c>Dial()</c> of a <c>Local/…/n</c> member. Same order as <c>hh</c>; a
/// <c>Local</c> half also leaves a bridge empty, and it is not the caller.</item>
/// <item><c>hx-l</c>: no handler, a context with a real <c>h</c> extension, a <c>Dial()</c> of a <c>Local/…/n</c>
/// member. I's <c>SoftHangupRequest</c>, then its first step after the leave is extension <c>h</c>.</item>
/// <item><c>hh-g</c>: the same handler, then <c>Dial(PJSIP/agent1,15,g)</c>, <c>NoOp</c>, <c>Wait(2)</c>,
/// <c>Hangup()</c>. I's first step after the leave is the <c>NoOp</c>, with no hang-up request before it; the request
/// and the handler's run come later, after the call was left alone.</item>
/// </list>
/// <para>
/// Reduced with <c>scripts/capture-ami-recording.py reduce --drop-events VarSet,DeviceStateChange,ExtensionStatus
/// --keep-steps …</c> (the driver also drops its own login and challenge frames, <c>FullyBooted</c> and the RTCP
/// reports) from the taps captured on 2026-12-24 at 21:40, 21:49 and 21:56 UTC on images 22.12.0 (image id
/// <c>5bc7abc363980eb4…</c>, tap sha256 <c>3c1c90c651e1d0da…</c>), 23.6.0 (<c>be9d4303945c10aa…</c>, tap
/// <c>5b8eb708ed63b11a…</c>) and 24.0.0 (<c>d124df51e57ae6aa…</c>, tap <c>a17bf39b77b1616c…</c>), with the driver at
/// sha256 <c>17cffbb75382bd3c…</c>; each file's first frame names its image by digest.
/// </para>
/// </remarks>
public sealed class LeftAloneHangupSignalReplayTests
{
    private static readonly string[] Images = ["22.12.0", "23.6.0", "24.0.0"];

    private static IReadOnlyList<CapturedFrame> Recording(string row, int firstCall, string image) =>
        ConferenceReliefCapture.Read(
            $"left-alone-hangup-signals-{row}-{(firstCall == 1 ? "1to5" : "6to10")}-asterisk-{image}.raw");

    /// <summary>The inbound call of a step: the first channel created ringing that is its own call.</summary>
    private static string InboundCall(IReadOnlyList<CapturedFrame> frames, string step) =>
        ConferenceReliefCapture.Of(frames, step)
            .First(f => f.Is("Newchannel") && f.Header("Uniqueid") == f.Header("Linkedid")
                && f.Header("ChannelState") == "4")
            .Header("Uniqueid")!;

    private static List<CallSessionState?> LeftAlone(CallerCauseRig rig, CallSession call) =>
        rig.Delivered.Where(d => d.Event is CallLeftAloneEvent && d.Event.SessionId == call.SessionId)
            .Select(d => d.State).ToList();

    private static TheoryData<string, int, string> Halves(params string[] rows)
    {
        var data = new TheoryData<string, int, string>();
        foreach (var row in rows)
            foreach (var image in Images)
            {
                data.Add(row, 1, image);
                data.Add(row, 6, image);
            }

        return data;
    }

    public static TheoryData<string, int, string> HangupStepRows => Halves("hh", "q-hh", "hh-l", "hx-l");

    public static TheoryData<string, int, string> CarriesOnRows => Halves("hh-g");

    [Theory]
    [MemberData(nameof(HangupStepRows))]
    public async Task LeftAlone_ShouldNeverBeEntered_WhenTheCapturedCallersNextStepBelongsToItsHangup(string row,
        int firstCall, string image)
    {
        var frames = Recording(row, firstCall, image);
        await using var rig = await CallerCauseRig.StartAsync();
        var steps = Enumerable.Range(firstCall, 5).Select(i => $"{row}-{i}").ToList();
        foreach (var step in steps)
            await rig.ReplayAsync(frames, step);

        using var scope = new AssertionScope();
        foreach (var step in steps)
        {
            var call = rig.Ended(InboundCall(frames, step));
            LeftAlone(rig, call).Should().BeEmpty(
                "{0} {1}: the caller's hang-up had begun before its next step, which is its hang-up's, not the dialplan "
                + "carrying on", step, image);
            rig.Events.OfType<CallConnectedEvent>().Count(e => e.SessionId == call.SessionId).Should().Be(1,
                "{0} {1}: only the agent's answer connected the call", step, image);
            call.State.Should().Be(CallSessionState.Completed, "{0} {1}: it ends as a connected call does", step, image);
        }
    }

    [Theory]
    [MemberData(nameof(CarriesOnRows))]
    public async Task LeftAlone_ShouldBeEnteredOnce_WhenTheCapturedCallersDialplanCarriesOnBeforeItsHangupHandlerRuns(
        string row, int firstCall, string image)
    {
        var frames = Recording(row, firstCall, image);
        await using var rig = await CallerCauseRig.StartAsync();
        var steps = Enumerable.Range(firstCall, 5).Select(i => $"{row}-{i}").ToList();
        foreach (var step in steps)
            await rig.ReplayAsync(frames, step);

        using var scope = new AssertionScope();
        foreach (var step in steps)
        {
            var call = rig.Ended(InboundCall(frames, step));
            LeftAlone(rig, call).Should().Equal([CallSessionState.LeftAlone],
                "{0} {1}: the caller's next step after the leave came before any hang-up request; the hang-up that "
                + "follows does not undo the entry", step, image);
            call.State.Should().Be(CallSessionState.Completed, "{0} {1}: the caller's own channel hung up normally",
                step, image);
        }
    }
}
