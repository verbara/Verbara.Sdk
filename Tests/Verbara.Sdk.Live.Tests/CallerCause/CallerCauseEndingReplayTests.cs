using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// Captured calls replayed through the real connection into the session engine: the inbound calls whose caller and last
/// leg left with different causes end on the caller's cause, and the originated calls and the calls whose caller an
/// attended transfer replaced keep the previous release's rule.
/// </summary>
/// <remarks>
/// <para>
/// <c>overlapping-hold-and-caller-cause-asterisk-{22.12.0,23.6.0,24.0.0}.raw</c>: steps <c>h2-1</c> (two overlapping
/// holds), <c>d1-1</c> (the caller hangs up 16, the agent it dialed leaves last with 21), <c>d2-1</c> (a <c>Local</c>
/// member, every cause 16) and <c>d3-1</c> (a transfer's target leaves last with 21). Reduced with
/// <c>scripts/capture-ami-recording.py reduce --drop-events VarSet --keep-steps h2-1,d1-1,d2-1,d3-1</c> from the taps
/// captured on 2026-12-08 13:04, 13:27 and 13:49 UTC with the capture driver
/// <c>17cffbb75382bd3c56b59b44dd83ff3d4acfd86a24250e9255373e8366d22db4</c>, on the CI images
/// <c>sha256:5bc7abc363980eb4806f09e0a5482bb4018cf1bcab46f3bb18632ad184bb1ed4</c> (22.12.0),
/// <c>sha256:be9d4303945c…</c> (23.6.0) and <c>sha256:d124df51e57a…</c> (24.0.0); source taps
/// <c>b740a30267fe1ffa…</c>, <c>17136a70a80bec6a…</c>, <c>e5c4232548d1b855…</c>; 335 frames kept each, 6 UUIDs
/// replaced. Files: <c>65af51a51bb8351e…</c>, <c>df56529c69d9f042…</c>, <c>9a37706e46c4a9b1…</c>.
/// </para>
/// <para>
/// <c>originated-caller-asterisk-{22.12.0,23.6.0,24.0.0}.raw</c>: step <c>oc1-1</c>, an AMI originate whose originated
/// channel and far end both hang up 16. Reduced with <c>--keep-steps oc1-1</c> from the taps captured on 2026-12-19
/// 04:01, 04:19 and 04:24 UTC, same driver and images; source taps <c>c495026957b07d29…</c>, <c>5e2c0ffb2641b8ab…</c>,
/// <c>66dab96959ccac24…</c>; 68 frames kept each, 1 UUID replaced. Files: <c>53523e8d40a16a70…</c>,
/// <c>086165a983dfbd34…</c>, <c>42a57e8937980124…</c>.
/// </para>
/// <para>
/// A frame marked "written" below is rewritten in memory before it is replayed: the measured rows carry cause 16 on
/// every leg, so only a written cause can tell the caller's cause from the last departure's.
/// </para>
/// </remarks>
public sealed class CallerCauseEndingReplayTests
{
    private const string Images = "22.12.0|23.6.0|24.0.0";

    public static TheoryData<string> PhaseImages => new("22.12.0", "23.6.0", "24.0.0");

    private static IReadOnlyList<CapturedFrame> Read(string prefix, string image) =>
        ConferenceReliefCapture.Read($"{prefix}-asterisk-{image}.raw");

    /// <summary>The inbound call of a step: the group whose creating channel arrived ringing and that has more than one leg.</summary>
    private static string InboundCall(IReadOnlyList<CapturedFrame> frames, string step, string state = "4")
    {
        var of = ConferenceReliefCapture.Of(frames, step);
        return of.Where(f => f.Is("Newchannel") && f.Header("Uniqueid") == f.Header("Linkedid")
                && f.Header("ChannelState") == state)
            .Select(f => f.Header("Uniqueid")!)
            .First(id => of.Count(g => g.Is("Newchannel") && g.Header("Linkedid") == id) > 1);
    }

    private static CapturedFrame LastHangupOf(IReadOnlyList<CapturedFrame> frames, string step, string linkedId) =>
        ConferenceReliefCapture.Of(frames, step).Last(f => f.Is("Hangup") && f.Header("Linkedid") == linkedId);

    private static string WithCause(string frame, int cause) =>
        Regex.Replace(frame, "\r\nCause: [0-9]+\r\n", $"\r\nCause: {cause}\r\n");

    /// <summary>Rewrites the last leg's hang-up of <paramref name="linkedId"/> to cause 21 (written).</summary>
    private static Func<CapturedFrame, string?> LastLegRejected(IReadOnlyList<CapturedFrame> frames, string step,
        string linkedId, Func<CapturedFrame, string?>? also = null)
    {
        var last = LastHangupOf(frames, step, linkedId);
        return f => ReferenceEquals(f, last) ? WithCause(f.Text, 21) : also is null ? f.Text : also(f);
    }

    [Theory]
    [MemberData(nameof(PhaseImages))]
    public async Task Ending_ShouldFollowTheCallersCause_WhenTheCapturedAgentLeavesLastWithAnotherCause(string image)
    {
        var frames = Read("overlapping-hold-and-caller-cause", image);
        await using var rig = await CallerCauseRig.StartAsync();

        foreach (var step in new[] { "d1-1", "d3-1" })
            await rig.ReplayAsync(frames, step);

        using var scope = new AssertionScope();
        foreach (var step in new[] { "d1-1", "d3-1" })
        {
            var call = InboundCall(frames, step);
            LastHangupOf(frames, step, call).Header("Cause").Should().Be("21", "premise: {0} {1}'s last leg leaves with 21", image, step);
            rig.EndingOf(call).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
                "{0} {1}: the caller hung up with normal clearing", image, step);
        }
    }

    [Theory]
    [MemberData(nameof(PhaseImages))]
    public async Task Ending_ShouldBeUnchanged_WhenEveryCapturedLegOfTheLocalMemberCallLeavesWith16(string image)
    {
        var frames = Read("overlapping-hold-and-caller-cause", image);
        await using var rig = await CallerCauseRig.StartAsync();

        await rig.ReplayAsync(frames, "d2-1");

        rig.EndingOf(InboundCall(frames, "d2-1")).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing));
    }

    [Theory]
    [MemberData(nameof(PhaseImages))]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheCapturedCallWasOriginated(string image)
    {
        var frames = Read("originated-caller", image);
        var call = InboundCall(frames, "oc1-1", state: "0");
        await using var rig = await CallerCauseRig.StartAsync();

        await rig.ReplayAsync(frames, "oc1-1", LastLegRejected(frames, "oc1-1", call));

        rig.EndingOf(call).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "{0}: an originated call keeps the previous rule (last leg's cause written to 21)", image);
    }

    [Theory]
    [MemberData(nameof(PhaseImages))]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheCapturedOriginatesDialIsWithheld(string image)
    {
        var frames = Read("originated-caller", image);
        var call = InboundCall(frames, "oc1-1", state: "0");
        await using var rig = await CallerCauseRig.StartAsync();

        // Written: the no-caller DialBegin removed, as an Asterisk-side filter would withhold it.
        await rig.ReplayAsync(frames, "oc1-1", LastLegRejected(frames, "oc1-1", call,
            f => f.Is("DialBegin") && f.Header("Uniqueid") is null ? null : f.Text));

        rig.EndingOf(call).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "{0}: the creating channel arrived Down, so the call is not read as inbound", image);
    }

    public static TheoryData<string, string> TransferVariants
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var image in Images.Split('|'))
                foreach (var variant in new[] { "as-recorded", "transfer-after-hangup", "transfer-withheld", "transfer-and-leave-withheld" })
                    data.Add(image, variant);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(TransferVariants))]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheCapturedCallerCompletesItsOwnAttendedTransfer(
        string image, string variant)
    {
        var frames = Read("caller-attended-transfer", image);
        const string step = "tx1-1";
        var call = InboundCall(frames, step);
        var of = ConferenceReliefCapture.Of(frames, step);
        var transfer = of.Single(f => f.Is("AttendedTransfer"));
        var callerHangup = of.Single(f => f.Is("Hangup") && f.Header("Uniqueid") == call);
        // The bridge leave of the party that stays, written by the transfer: the last BridgeLeave of a leg of the call
        // other than the caller, before the caller's hang-up.
        var remainingLeave = of.TakeWhile(f => !ReferenceEquals(f, callerHangup))
            .LastOrDefault(f => f.Is("BridgeLeave") && f.Header("Uniqueid") != call);
        Func<CapturedFrame, string?> written = variant switch
        {
            "transfer-after-hangup" => f => ReferenceEquals(f, transfer) ? null
                : ReferenceEquals(f, callerHangup) ? f.Text + transfer.Text : f.Text,
            "transfer-withheld" => f => ReferenceEquals(f, transfer) ? null : f.Text,
            "transfer-and-leave-withheld" => f => ReferenceEquals(f, transfer) || ReferenceEquals(f, remainingLeave) ? null : f.Text,
            _ => f => f.Text,
        };
        await using var rig = await CallerCauseRig.StartAsync();

        await rig.ReplayAsync(frames, step, LastLegRejected(frames, step, call, written));

        rig.EndingOf(call).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "{0} {1}: the caller handed its conversation on and left, so its cause decides nothing", image, variant);
    }

    [Theory]
    [MemberData(nameof(PhaseImages))]
    public async Task Ending_ShouldFollowTheCallersCause_WhenAnAgentsCapturedAttendedTransferKeepsTheCaller(string image)
    {
        var frames = Read("dial-and-transfer-ids", image);
        const string step = "t2-1";
        var call = InboundCall(frames, step);
        await using var rig = await CallerCauseRig.StartAsync();

        await rig.ReplayAsync(frames, step, LastLegRejected(frames, step, call));

        // The replayed t2 call is read "went on" on 22.12.0 and 24.0.0 (two channels other than the caller were still
        // bridged with one of its legs when it left) and not on 23.6.0, by the frozen reading of the tape cell. On
        // 23.6.0 the caller's cause decides; elsewhere the last leg's written 21 does. The transfer itself returned the
        // call to connected (its destination was already in the call's bridge), so the final state follows the cause
        // that decides: completed on 16, failed on 21.
        var expected = image == "23.6.0"
            ? (CallSessionState.Completed, HangupCause.NormalClearing)
            : (CallSessionState.Failed, HangupCause.CallRejected);
        rig.EndingOf(call).Should().Be(expected, "{0}: the measured shape keeps the caller", image);
        rig.Manager.GetRecentCompleted().Single(s => s.LinkedId == call).Events
            .Should().Contain(e => e.Type == CallSessionEventType.Transfer, "premise: the transfer was applied to the call");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenACapturedLocalOriginateArrivedDownWithNoDialReported()
    {
        // renamed-caller-and-participant: Local originates whose capture reduction removed every DialBegin, so only the
        // creating channel's Down arrival tells them apart from an inbound call.
        var frames = ConferenceReliefCapture.Read("renamed-caller-and-participant-asterisk-22.11.0.raw");
        var groups = frames.Where(f => f.Is("Newchannel") && f.Header("Uniqueid") == f.Header("Linkedid")
                && f.Header("ChannelState") == "0")
            .Select(f => f.Header("Uniqueid")!).ToHashSet(StringComparer.Ordinal);
        await using var rig = await CallerCauseRig.StartAsync();

        // The creating channel hangs up with 16 and every other leg of its call with 21, so whichever leg the engine
        // records leaving last, the previous rule reads 21 unless the creating channel leaves last.
        foreach (var step in frames.Select(f => f.Step).OfType<string>().Distinct())
            await rig.ReplayAsync(frames, step, f =>
                !f.Is("Hangup") || !groups.Contains(f.Header("Linkedid") ?? "") ? f.Text
                : f.Header("Uniqueid") == f.Header("Linkedid") ? WithCause(f.Text, 16)
                : WithCause(f.Text, 21));

        using var scope = new AssertionScope();
        var ended = rig.Manager.GetRecentCompleted()
            .Where(s => groups.Contains(s.LinkedId) && s.Participants.Count > 1
                && LastHangupOf(frames, s.LinkedId) != s.LinkedId)
            .ToList();
        ended.Should().NotBeEmpty("premise: the file holds Local originates");
        foreach (var call in ended)
            call.HangupCause.Should().Be(HangupCause.CallRejected,
                "{0}: the creating channel hung up 16 (written) and every other leg 21 (written)", call.LinkedId);
    }

    private static string? LastHangupOf(IReadOnlyList<CapturedFrame> frames, string linkedId) =>
        frames.LastOrDefault(f => f.Is("Hangup") && f.Header("Linkedid") == linkedId)?.Header("Uniqueid");
}
