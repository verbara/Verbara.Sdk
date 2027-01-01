using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Live.Bridges;
using Verbara.Sdk.Live.Channels;
using Verbara.Sdk.Sessions.FunctionalTests.Infrastructure;

namespace Verbara.Sdk.Sessions.FunctionalTests;

/// <summary>
/// What the live state passes on of Asterisk's dial, transfer and dialplan-step reports, replayed from captures through
/// the server's own observer (<see cref="AmiCaptureReplay"/>): the dial notifications name both channels of every dial
/// that names a destination, an AMI <c>Originate</c>'s dial (which names no dialing channel) included; the transfer
/// notification carries the transferer and transferee ids Asterisk reported; and each applied <c>Newexten</c> raises one
/// dialplan-step notification. The notifications existing subscribers already receive are checked against the same
/// frames, so what they see does not move.
/// </summary>
/// <remarks>
/// <para>
/// Every expected value is read from the capture's own bytes by a header reader of this class, never from the SDK's
/// parser, so a header the parser maps to the wrong property shows as a difference here.
/// </para>
/// <para>
/// Provenance of the six captures this class brings in (<c>Recordings/asterisk-ami/</c>). Each is one take of a
/// workload plug-in to <c>scripts/capture-ami-recording.py</c> (driver sha256
/// <c>17cffbb75382bd3c56b59b44dd83ff3d4acfd86a24250e9255373e8366d22db4</c>) kept outside this repository, run on the CI
/// cache images built from <c>docker/Dockerfile.asterisk</c> on the pinned bases of <c>docker/asterisk-base-images.txt</c>,
/// with ten iterations of each row, and reduced with that script's <c>reduce</c> to the first iteration of the rows below,
/// <c>--drop-events VarSet</c> (<c>Newexten</c> is kept: the captures are read with the <c>dialplan</c> class). The
/// workload's channels are on a PJSIP loopback: the originated phone that places an inbound call is its own call, and so
/// is each agent's phone.
/// </para>
/// <list type="table">
/// <listheader><term>File (sha256)</term><description>Image (base digest; CI image id), captured, source tap sha256, frames kept</description></listheader>
/// <item><term><c>dial-and-transfer-ids-asterisk-22.12.0.raw</c> (<c>7995c97ba1a416deb5bab67b0871648957527ec44a14565f8bbbd9384091c8ce</c>)</term>
/// <description>22.12.0 (<c>sha256:470d10b0382e9c822c7b334780f0795e1d09f61e111d798a43b959ba7e959df7</c>;
/// <c>sha256:5bc7abc363980eb4806f09e0a5482bb4018cf1bcab46f3bb18632ad184bb1ed4</c>), 2026-12-08, tap
/// <c>b740a30267fe1ffa4bac515365bc3dc320b0b38b8ef188b8417259ac6d4ea846</c>, 367 of 23 733 frames, 5 UUIDs replaced</description></item>
/// <item><term><c>dial-and-transfer-ids-asterisk-23.6.0.raw</c> (<c>6b9958270b9a5ac52b82bf594c12e083557c6de70cfa0142f806c7bc78737cbf</c>)</term>
/// <description>23.6.0 (<c>sha256:bed956493e84e22841013d7ba356ce68be529bf11fcf65ef95b59cfd0b4eb1b5</c>;
/// <c>sha256:be9d4303945c10aa2e9750c62659c5ecb9e16753ec9c6717b4e74d9788a1edf9</c>), 2026-12-08, tap
/// <c>17136a70a80bec6a67e76896c276f64e90a365d6f9d124e2ccadafa6f5391c3d</c>, 367 of 23 732 frames, 5 UUIDs replaced</description></item>
/// <item><term><c>dial-and-transfer-ids-asterisk-24.0.0.raw</c> (<c>26521e9d8f1ba2f4ad4015315f28bf88e934ac9cda111a9ad69a8dc5f15eac10</c>)</term>
/// <description>24.0.0 (<c>sha256:09d05c27812adc0ab863be12f325acd71bbba040a3d71c639f07dbdc00a7cd7f</c>;
/// <c>sha256:d124df51e57ae6aa5f83e21f99c6d919cb334bc47818fb60a8c53077cc8ae5f4</c>), 2026-12-08, tap
/// <c>e5c4232548d1b855361fc2b075c5d13d352073138ba1c2c079d6dabbbf8c92dc</c>, 367 of 23 733 frames, 5 UUIDs replaced</description></item>
/// <item><term><c>caller-attended-transfer-asterisk-22.12.0.raw</c> (<c>43a47079c21c11db2094c06cf3e999d66578a9dcb574173c884d20e7e1c447fb</c>)</term>
/// <description>22.12.0, as above, 2026-12-19, tap <c>c495026957b07d29e726adcb0a6c64fbd6ca745c14485e630f0330d1458484fb</c>,
/// 160 of 5 452 frames, 3 UUIDs replaced</description></item>
/// <item><term><c>caller-attended-transfer-asterisk-23.6.0.raw</c> (<c>4c35bfa4a85f37ab65cac1c583a3081bae3368c89b6d530d521167ac7642c580</c>)</term>
/// <description>23.6.0, as above, 2026-12-19, tap <c>5e2c0ffb2641b8ab27ee8faba28bdfc2b3cf724b2c45206ebbb5692fa46a8137</c>,
/// 160 of 5 452 frames, 3 UUIDs replaced</description></item>
/// <item><term><c>caller-attended-transfer-asterisk-24.0.0.raw</c> (<c>9158234f9087ce67c49fcd94eb36e585f79cc351a04319ac8539681094fb1b4c</c>)</term>
/// <description>24.0.0, as above, 2026-12-19, tap <c>66dab96959ccac24c301ff001ffc09f1f093e7425fa333eb4caed125408b1e47</c>,
/// 160 of 5 452 frames, 3 UUIDs replaced</description></item>
/// </list>
/// <para>
/// Rows kept. <c>dial-and-transfer-ids-*</c>: <c>o1-1</c> an AMI <c>Originate</c> of <c>PJSIP/agent1</c> into a dialplan
/// that waits and hangs up; <c>o2-1</c> an <c>Originate</c> of a <c>Local</c> channel whose half runs <c>Answer()</c>;
/// <c>o3-1</c> an <c>Originate</c> of <c>PJSIP/agent1</c> into the application <c>Wait</c>; <c>t1-1</c> an inbound
/// caller dialed to <c>agent1</c>, whose channel blind-transfers the caller to <c>agent2</c>; <c>t2-1</c> the same, with
/// an attended transfer by <c>agent1</c>'s channel after which it hangs up. <c>caller-attended-transfer-*</c>:
/// <c>tx1-1</c> an inbound caller dialed to <c>agent1</c> who completes an attended transfer of <c>agent1</c> to
/// <c>agent2</c> by hanging up. The two-destination dial is a queue that rings two members at once, from the
/// queue-shape captures already in the folder.
/// </para>
/// </remarks>
public sealed class DialAndTransferIdsReplayTests
{
    private static readonly string[] OriginateSteps = ["o1-1", "o2-1", "o3-1"];

    private static readonly string[] DialAndTransferSteps = ["o1-1", "o2-1", "o3-1", "t1-1", "t2-1"];

    private const string BlindTransferStep = "t1-1";
    private const string AgentAttendedTransferStep = "t2-1";
    private const string CallerAttendedTransferStep = "tx1-1";

    // The two originates of the twelve-shape captures: S3 to an endpoint that answers, S4 to a Local channel.
    private static readonly string[] CallShapeOriginates = ["S3-originate-answered-no-dial", "S4-originate-local-answered"];

    public static TheoryData<string, string> OriginateCases
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var fixture in AmiCaptureReplay.DialAndTransferIdCaptures)
            {
                foreach (var step in OriginateSteps)
                    data.Add(fixture, step);
            }

            return data;
        }
    }

    public static TheoryData<string> CallShapeCaptures => new(AmiCaptureReplay.CallShapeCaptures);

    public static TheoryData<string> QueueShapeCaptures => new(AmiCaptureReplay.QueueShapeCaptures);

    public static TheoryData<string> DialAndTransferIdCaptures => new(AmiCaptureReplay.DialAndTransferIdCaptures);

    public static TheoryData<string, string> AttendedTransferCases
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var fixture in AmiCaptureReplay.DialAndTransferIdCaptures)
                data.Add(fixture, AgentAttendedTransferStep);
            foreach (var fixture in AmiCaptureReplay.CallerAttendedTransferCaptures)
                data.Add(fixture, CallerAttendedTransferStep);
            return data;
        }
    }

    public static TheoryData<string, string> StepCases
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var fixture in AmiCaptureReplay.DialAndTransferIdCaptures)
            {
                foreach (var step in DialAndTransferSteps)
                    data.Add(fixture, step);
            }

            foreach (var fixture in AmiCaptureReplay.CallerAttendedTransferCaptures)
                data.Add(fixture, CallerAttendedTransferStep);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(OriginateCases))]
    public async Task DialNotifications_ShouldNameTheOriginatedChannel_WhenAnOriginateCaptureIsReplayed(string fixture,
        string step)
    {
        var frames = CaptureFrames.Read(fixture, CaptureFrames.CaptureMarker).InStep(step).Live().ToList();
        var originated = frames.First(f => f.Is("Newchannel")).Header("Uniqueid");
        var seen = await ReplayStepAsync(fixture, step);

        using var scope = new AssertionScope();
        scope.AddReportable("seen", seen.Describe());
        frames.Where(f => f.Is("DialBegin") && f.Header("Uniqueid") is null && f.Header("DestUniqueid") == originated)
            .Should().ContainSingle("{0} {1}: the originate's dial names only the channel it created", fixture, step);
        seen.DialBegan.Should().Equal(ExpectedDials(frames, "DialBegin"),
            "every DialBegin that names a destination is passed on with both ids as reported");
        seen.DialEnded.Should().Equal(ExpectedDials(frames, "DialEnd"),
            "every DialEnd that names a destination is passed on with both ids and its status as reported");
        seen.DialBegan.Should().Contain(new ChannelDialInfo(null, originated!, null),
            "the dial that names no dialing channel is no longer dropped");
        seen.ChannelDialBegin.Should().Equal(seen.ExpectedChannelDialBegin,
            "the dialing-channel notification is raised exactly as before: once per dial whose dialing channel is held");
        seen.ChannelDialEnd.Should().Equal(seen.ExpectedChannelDialEnd);
        seen.Swallowed.Should().BeEmpty("the server's observer lets nothing out");
    }

    [Theory]
    [MemberData(nameof(CallShapeCaptures))]
    public async Task DialNotifications_ShouldNameTheOriginatedChannel_WhenACallShapeOriginateIsReplayed(string fixture)
    {
        var frames = CaptureFrames.Read(fixture, CaptureFrames.CallShapeMarker).ToList();
        var seen = await ReplayWholeAsync(fixture, CaptureFrames.CallShapeMarker);

        using var scope = new AssertionScope();
        scope.AddReportable("seen", seen.Describe());
        foreach (var scenario in CallShapeOriginates)
        {
            var inScenario = frames.Where(f => f.Step == scenario).ToList();
            var originated = inScenario.First(f => f.Is("Newchannel")).Header("Uniqueid");
            inScenario.Where(f => f.Is("DialBegin") && f.Header("Uniqueid") is null).Should()
                .ContainSingle("{0} {1}: an AMI originate's dial names no dialing channel", fixture, scenario)
                .Which.Header("DestUniqueid").Should().Be(originated);
            seen.DialBeganIn(scenario).Should().Equal(ExpectedDials(inScenario, "DialBegin"),
                "{0} {1}: the originate's dial is passed on", fixture, scenario);
            seen.DialEndedIn(scenario).Should().Equal(ExpectedDials(inScenario, "DialEnd"),
                "{0} {1}: and so is its end", fixture, scenario);
        }

        seen.ChannelDialBegin.Should().Equal(seen.ExpectedChannelDialBegin);
        seen.ChannelDialEnd.Should().Equal(seen.ExpectedChannelDialEnd);
        seen.Swallowed.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(QueueShapeCaptures))]
    public async Task DialNotifications_ShouldNameEachDestination_WhenOneChannelDialsSeveralAtOnce(string fixture)
    {
        var frames = CaptureFrames.Read(fixture, CaptureFrames.CallShapeMarker).ToList();
        var seen = await ReplayWholeAsync(fixture, CaptureFrames.CallShapeMarker);
        var concurrent = ConcurrentDials(frames);

        using var scope = new AssertionScope();
        scope.AddReportable("seen", seen.Describe());
        concurrent.Should().NotBeEmpty("{0}: a queue that rings two members at once dials both from the caller", fixture);
        seen.DialBegan.Should().Equal(ExpectedDials(frames, "DialBegin"));
        seen.DialEnded.Should().Equal(ExpectedDials(frames, "DialEnd"));
        foreach (var (caller, destinations) in concurrent)
        {
            foreach (var destination in destinations)
            {
                seen.DialBegan.Should().Contain(new ChannelDialInfo(caller, destination, null),
                    "{0}: each destination of {1}'s dial is named", fixture, caller);
                seen.DialEnded.Should().Contain(d => d.CallerUniqueId == caller && d.DestinationUniqueId == destination,
                    "{0}: and each is closed by a DialEnd with the same two ids", fixture);
            }
        }

        seen.ChannelDialBegin.Should().Equal(seen.ExpectedChannelDialBegin);
        seen.ChannelDialEnd.Should().Equal(seen.ExpectedChannelDialEnd);
        seen.Swallowed.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(AttendedTransferCases))]
    public async Task TransferNotification_ShouldCarryTheTransfererAndTransfereeIds_WhenAnAttendedTransferIsReplayed(
        string fixture, string step)
    {
        var frames = CaptureFrames.Read(fixture, CaptureFrames.CaptureMarker).InStep(step).Live().ToList();
        var transfer = frames.Single(f => f.Is("AttendedTransfer"));
        // The inbound caller and the agent it dialed: the step's one DialBegin that names a dialing channel and an
        // endpoint, not the transfer's Local channel.
        var callerDial = frames.First(f => f.Is("DialBegin") && f.Header("Uniqueid") is not null);
        var caller = callerDial.Header("Uniqueid");
        var agent = callerDial.Header("DestUniqueid");
        var seen = await ReplayStepAsync(fixture, step);

        using var scope = new AssertionScope();
        scope.AddReportable("seen", seen.Describe());
        var info = seen.Transfers.Should().ContainSingle("{0} {1}: one attended transfer", fixture, step).Which;
        info.TransfererUniqueId.Should().Be(transfer.Header("OrigTransfererUniqueid")).And.NotBeNull();
        info.SecondTransfererUniqueId.Should().Be(transfer.Header("SecondTransfererUniqueid")).And.NotBeNull();
        info.TransfereeUniqueId.Should().Be(transfer.Header("TransfereeUniqueid")).And.NotBeNull();
        info.Should().Be(new BridgeTransferInfo(transfer.Header("OrigBridgeUniqueid")!, "Attended", null,
            transfer.Header("SecondBridgeUniqueid"), transfer.Header("DestType"), transfer.Header("Result"))
        {
            TransfererUniqueId = info.TransfererUniqueId,
            SecondTransfererUniqueId = info.SecondTransfererUniqueId,
            TransfereeUniqueId = info.TransfereeUniqueId,
            DestinationBridgeId = info.DestinationBridgeId,
        }, "the positional values are what they were before the ids were added");
        info.DestinationBridgeId.Should().Be(transfer.Header("DestBridgeUniqueid")).And.NotBeNull(
            "{0} {1}: the bridge the parties were joined in, as reported", fixture, step);
        if (step == CallerAttendedTransferStep)
        {
            info.TransfererUniqueId.Should().Be(caller, "{0}: the caller completes its own attended transfer", fixture);
            info.SecondTransfererUniqueId.Should().Be(caller);
            info.TransfereeUniqueId.Should().Be(agent, "{0}: the agent the caller talked to is transferred", fixture);
        }
        else
        {
            info.TransfererUniqueId.Should().Be(agent, "{0}: the agent transfers the caller", fixture);
            info.SecondTransfererUniqueId.Should().Be(agent);
            info.TransfereeUniqueId.Should().Be(caller, "{0}: the caller is the one transferred", fixture);
        }

        seen.Swallowed.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(DialAndTransferIdCaptures))]
    public async Task TransferNotification_ShouldCarryTheTransfererAndTransfereeIds_WhenABlindTransferIsReplayed(
        string fixture)
    {
        var frames = CaptureFrames.Read(fixture, CaptureFrames.CaptureMarker).InStep(BlindTransferStep).Live().ToList();
        var transfer = frames.Single(f => f.Is("BlindTransfer"));
        var callerDial = frames.First(f => f.Is("DialBegin") && f.Header("Uniqueid") is not null);
        var seen = await ReplayStepAsync(fixture, BlindTransferStep);

        using var scope = new AssertionScope();
        scope.AddReportable("seen", seen.Describe());
        var info = seen.Transfers.Should().ContainSingle("{0}: one blind transfer", fixture).Which;
        info.TransfererUniqueId.Should().Be(transfer.Header("TransfererUniqueid")).And.Be(callerDial.Header("DestUniqueid"),
            "the agent transfers the caller");
        info.TransfereeUniqueId.Should().Be(transfer.Header("TransfereeUniqueid")).And.Be(callerDial.Header("Uniqueid"),
            "the caller is the one transferred");
        info.SecondTransfererUniqueId.Should().BeNull("a blind transfer has no second bridge");
        info.Should().Be(new BridgeTransferInfo(transfer.Header("BridgeUniqueid")!, "Blind",
            transfer.Header("TransfereeChannel"), null, null, null)
        {
            TransfererUniqueId = info.TransfererUniqueId,
            TransfereeUniqueId = info.TransfereeUniqueId,
        }, "the positional values are what they were before the ids were added");
        info.DestinationBridgeId.Should().BeNull("a blind transfer names no destination bridge");
        seen.Swallowed.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(StepCases))]
    public async Task DialplanStepNotification_ShouldBeRaisedOncePerAppliedNewexten_WhenACaptureIsReplayed(
        string fixture, string step)
    {
        var seen = await ReplayStepAsync(fixture, step);

        using var scope = new AssertionScope();
        scope.AddReportable("seen", seen.Describe());
        seen.ExpectedSteps.Should().NotBeEmpty("{0} {1}: the capture was read with the dialplan class", fixture, step);
        seen.Steps.Should().Equal(seen.ExpectedSteps,
            "each Newexten for a held channel with its context, extension and priority is one step, in order");
        seen.Swallowed.Should().BeEmpty();
    }

    // Every DialBegin or DialEnd frame that names a destination, as the dial notification must carry it.
    private static List<ChannelDialInfo> ExpectedDials(IEnumerable<CapturedHeaders> frames, string eventType) =>
        frames.Where(f => f.Is(eventType) && f.Header("DestUniqueid") is not null)
            .Select(f => new ChannelDialInfo(f.Header("Uniqueid"), f.Header("DestUniqueid")!,
                eventType == "DialEnd" ? f.Header("DialStatus") : null))
            .ToList();

    // The dialing channels with two or more dials open at the same time, and their destinations.
    private static List<(string Caller, List<string> Destinations)> ConcurrentDials(IEnumerable<CapturedHeaders> frames)
    {
        var open = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var found = new List<(string, List<string>)>();
        foreach (var frame in frames.Where(f => f.Header("Uniqueid") is not null && f.Header("DestUniqueid") is not null))
        {
            var caller = frame.Header("Uniqueid")!;
            var destination = frame.Header("DestUniqueid")!;
            if (frame.Is("DialBegin"))
            {
                if (!open.TryGetValue(caller, out var dials))
                    open[caller] = dials = [];
                dials.Add(destination);
                if (dials.Count == 2)
                    found.Add((caller, [.. dials]));
            }
            else if (frame.Is("DialEnd") && open.TryGetValue(caller, out var dials))
            {
                dials.Remove(destination);
            }
        }

        return found;
    }

    // The frames of one step as AmiCaptureReplay.ReplayStepsAsync delivers them (no marker, no answer to the tap's own
    // actions), with the table read before each frame.
    private static Task<Seen> ReplayStepAsync(string fixture, string step) =>
        ReplayAsync(fixture, CaptureFrames.CaptureMarker, step);

    private static Task<Seen> ReplayWholeAsync(string fixture, (string UserEvent, string Key) marker) =>
        ReplayAsync(fixture, marker, onlyStep: null);

    private static async Task<Seen> ReplayAsync(string fixture, (string UserEvent, string Key) marker, string? onlyStep)
    {
        var seen = new Seen();
        var subscribed = false;
        var swallowed = await AmiCaptureReplay.ReplayFrameByFrameAsync(fixture,
            afterEach: (_, _) => { },
            drop: evt =>
            {
                var fields = evt.RawFields;
                var isMarker = string.Equals(fields?.GetValueOrDefault("UserEvent"), marker.UserEvent,
                    StringComparison.Ordinal);
                if (isMarker)
                    seen.Scope = fields!.GetValueOrDefault(marker.Key);
                return onlyStep is not null
                    && (isMarker || seen.Scope != onlyStep || fields?.ContainsKey("ActionID") == true);
            },
            beforeEach: (evt, probe) =>
            {
                if (!subscribed)
                {
                    seen.Subscribe(probe);
                    subscribed = true;
                }

                seen.BeforeDelivery(evt, probe);
            });
        seen.Swallowed.AddRange(swallowed);
        return seen;
    }

    /// <summary>What the live state's notifications carried during one replay, and what the frames say they should.</summary>
    private sealed class Seen
    {
        public List<ChannelDialInfo> DialBegan { get; } = [];
        public List<ChannelDialInfo> DialEnded { get; } = [];
        public List<string?> DialBeganScopes { get; } = [];
        public List<string?> DialEndedScopes { get; } = [];
        public List<string> ChannelDialBegin { get; } = [];
        public List<string> ChannelDialEnd { get; } = [];
        public List<string> ExpectedChannelDialBegin { get; } = [];
        public List<string> ExpectedChannelDialEnd { get; } = [];
        public List<BridgeTransferInfo> Transfers { get; } = [];
        public List<string> Steps { get; } = [];
        public List<string> ExpectedSteps { get; } = [];
        public List<SwallowedObserverException> Swallowed { get; } = [];

        // The step or scenario the next frame belongs to.
        public string? Scope { get; set; }

        public void Subscribe(ReplayProbe probe)
        {
            var channels = probe.Server.Channels;
            channels.DialBegan += d =>
            {
                DialBegan.Add(d);
                DialBeganScopes.Add(Scope);
            };
            channels.DialEnded += d =>
            {
                DialEnded.Add(d);
                DialEndedScopes.Add(Scope);
            };
            channels.ChannelDialBegin += c => ChannelDialBegin.Add(c.UniqueId);
            channels.ChannelDialEnd += c => ChannelDialEnd.Add(c.UniqueId);
            channels.ChannelDialplanStep += c => Steps.Add($"{c.UniqueId} {c.Context},{c.Extension},{c.Priority}");
            probe.Server.Bridges.TransferOccurred += Transfers.Add;
        }

        // Reads the table before a frame is delivered: which notifications that frame must raise.
        public void BeforeDelivery(ManagerEvent evt, ReplayProbe probe)
        {
            var channels = probe.Server.Channels;
            switch (evt)
            {
                case DialBeginEvent { UniqueId: { } caller } when channels.GetByUniqueId(caller) is not null:
                    ExpectedChannelDialBegin.Add(caller);
                    break;
                case DialEndEvent { UniqueId: { } caller } when channels.GetByUniqueId(caller) is not null:
                    ExpectedChannelDialEnd.Add(caller);
                    break;
                case NewExtenEvent step when step.UniqueId is { } id && channels.GetByUniqueId(id) is not null
                    && !string.IsNullOrEmpty(step.Context) && !string.IsNullOrEmpty(step.Exten) && step.Priority is { } p:
                    ExpectedSteps.Add($"{id} {step.Context},{step.Exten},{p}");
                    break;
            }
        }

        public IEnumerable<ChannelDialInfo> DialBeganIn(string scope) =>
            DialBegan.Where((_, i) => DialBeganScopes[i] == scope);

        public IEnumerable<ChannelDialInfo> DialEndedIn(string scope) =>
            DialEnded.Where((_, i) => DialEndedScopes[i] == scope);

        public string Describe()
        {
            var text = new StringBuilder();
            text.Append("DialBegan=[").AppendJoin(", ", DialBegan).Append("] DialEnded=[").AppendJoin(", ", DialEnded)
                .Append("] ChannelDialBegin=[").AppendJoin(",", ChannelDialBegin).Append("] ChannelDialEnd=[")
                .AppendJoin(",", ChannelDialEnd).Append("] Transfers=[").AppendJoin(", ", Transfers).Append("] Steps=")
                .Append(Steps.Count).Append('/').Append(ExpectedSteps.Count).Append(" Swallowed=").Append(Swallowed.Count);
            return text.ToString();
        }
    }
}

/// <summary>One frame of a capture, read from its bytes by a header reader that shares nothing with the SDK's parser.</summary>
/// <param name="Step">The step or scenario of the last marker before the frame, or <see langword="null"/>.</param>
/// <param name="Headers">The frame's headers; the first occurrence of a name wins.</param>
internal sealed record CapturedHeaders(string? Step, IReadOnlyDictionary<string, string> Headers)
{
    public string? Header(string name) => Headers.GetValueOrDefault(name);

    public bool Is(string eventType) => string.Equals(Header("Event"), eventType, StringComparison.Ordinal);
}

internal static class CaptureFrames
{
    /// <summary>The marker of the capture script: <c>UserEvent: CaptureMarker</c>, <c>Step: &lt;id&gt;</c>.</summary>
    public static readonly (string UserEvent, string Key) CaptureMarker = ("CaptureMarker", "Step");

    /// <summary>The marker of the hand-run probes: <c>UserEvent: N5Marker</c>, <c>Scenario: &lt;id&gt;</c>.</summary>
    public static readonly (string UserEvent, string Key) CallShapeMarker = ("N5Marker", "Scenario");

    public static IEnumerable<CapturedHeaders> Read(string fixture, (string UserEvent, string Key) marker)
    {
        // Latin-1 maps every byte to one char, so nothing is decoded away.
        var text = Encoding.Latin1.GetString(AmiCaptureReplay.ReadCaptureBytes(fixture));
        var start = text.IndexOf("\r\n", StringComparison.Ordinal) + 2;
        string? step = null;
        var frames = new List<CapturedHeaders>();
        while (start < text.Length)
        {
            var end = text.IndexOf("\r\n\r\n", start, StringComparison.Ordinal);
            if (end < 0)
                break;
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in text[start..end].Split("\r\n"))
            {
                var colon = line.IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0)
                    headers.TryAdd(line[..colon], line[(colon + 2)..]);
            }

            if (headers.GetValueOrDefault("UserEvent") == marker.UserEvent)
                step = headers.GetValueOrDefault(marker.Key);
            frames.Add(new CapturedHeaders(step, headers));
            start = end + 4;
        }

        return frames;
    }

    public static IEnumerable<CapturedHeaders> InStep(this IEnumerable<CapturedHeaders> frames, string step) =>
        frames.Where(f => f.Step == step);

    /// <summary>The frames a client other than the capture's tap receives: no answer to the tap's own actions.</summary>
    public static IEnumerable<CapturedHeaders> Live(this IEnumerable<CapturedHeaders> frames) =>
        frames.Where(f => !f.Headers.ContainsKey("ActionID") && f.Header("UserEvent") is null);
}
