using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Tests.Connection;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using static Verbara.Sdk.Live.Tests.CallerCause.SyntheticCall;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The visible limit of the left-alone rule, over the real connection: per server, whether dialplan steps reach the
/// session engine on its current AMI session, judged from what arrives. A login reads not yet observed; the session's
/// first step reads receiving; a caller that arrived ringing on the session entering a bridge before any step reads not
/// receiving, with one warning for the server, not one per call and not again after a reconnect that finds the same.
/// </summary>
/// <remarks>
/// <para>
/// Captures of one capture run, taken on the CI cache images built from <c>docker/Dockerfile.asterisk</c> (image ids
/// <c>5bc7abc363980eb4…</c>, <c>be9d4303945c10aa…</c>, <c>d124df51e57ae6aa…</c>) with the driver of
/// <c>scripts/capture-ami-recording.py</c> (sha256 <c>17cffbb75382bd3c…</c>), in which three AMI users heard the same
/// calls at once on 22.12.0, 23.6.0 and 24.0.0: one that
/// reads every class (<c>full</c>), one that reads every class but <c>dialplan</c> (<c>nodp</c>, which logged off and on
/// again between calls, so each of its AMI sessions is its own tape) and one that reads <c>call</c> only. On every
/// restricted session no <c>Newexten</c> and no event of class <c>dialplan</c> arrived, while the call events matched
/// <c>full</c>'s in content and order; every arrived caller on <c>full</c> had a <c>Newexten</c> before its first
/// <c>BridgeEnter</c>.
/// </para>
/// <para>
/// <c>visible-limit-nodp-asterisk-{22.12.0,23.6.0,24.0.0}.raw</c>: the tenth <c>nodp</c> session of each image, which
/// heard twelve calls (five <c>Dial(…,g)</c> calls whose agent hangs up, four whose caller the PBX hangs up with the
/// agent, three originated to an endpoint); decompressed source sha256 <c>f7a770261674c3f9…</c>,
/// <c>1e9aecea5643f438…</c>, <c>7ccc127fd93c6f6d…</c>. <c>visible-limit-nodp-earlier-asterisk-24.0.0.raw</c>: the
/// ninth <c>nodp</c> session of 24.0.0, two calls (<c>645fb9a18fca14ab…</c>). <c>visible-limit-full-asterisk-24.0.0.raw</c>:
/// the <c>full</c> session of 24.0.0 kept to steps <c>c2-g-1</c>, <c>n1-1</c> and <c>oc1-1</c>
/// (<c>00cd608a3878c620…</c>). Each reduced with <c>scripts/capture-ami-recording.py</c>'s reduction (dropping
/// <c>VarSet</c>, <c>DeviceStateChange</c> and <c>ExtensionStatus</c>, and as always the login answer,
/// <c>SuccessfulAuth</c> and <c>FullyBooted</c>). Both restricted tapes also hold the driving connection's
/// <c>OriginateResponse</c> frames, which carry its <c>ActionID</c> and are not written, as no client but the driver
/// receives them.
/// </para>
/// </remarks>
public sealed class DialplanStepReceptionTests
{
    public static TheoryData<string> Images => new("22.12.0", "23.6.0", "24.0.0");

    private static IReadOnlyList<CapturedFrame> Restricted(string image) =>
        ConferenceReliefCapture.Read($"visible-limit-nodp-asterisk-{image}.raw");

    private static IReadOnlyList<CapturedFrame> RestrictedEarlier =>
        ConferenceReliefCapture.Read("visible-limit-nodp-earlier-asterisk-24.0.0.raw");

    private static IReadOnlyList<CapturedFrame> Full => ConferenceReliefCapture.Read("visible-limit-full-asterisk-24.0.0.raw");

    private static int Warnings(SignalingLogger<CallSessionManager> log) =>
        log.Entries.Count(e => e.Level == LogLevel.Warning && e.Line.Contains("No dialplan steps arrive", StringComparison.Ordinal));

    private static int Recoveries(SignalingLogger<CallSessionManager> log) =>
        log.Entries.Count(e => e.Level == LogLevel.Information && e.Line.Contains("Dialplan steps arrive", StringComparison.Ordinal));

    private static DialplanStepReceptionInfo Reading(CallerCauseRig rig, string serverId = CallerCauseRig.ServerId) =>
        rig.Manager.GetDialplanStepReception(serverId) ?? throw new InvalidOperationException("premise: the server is attached");

    /// <summary>The first frame index of the arrived caller's first bridge entry in <paramref name="frames"/>.</summary>
    private static int FirstArrivedCallerBridged(IReadOnlyList<CapturedFrame> frames)
    {
        var arrived = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            if (f.Is("Newchannel") && f.Header("ChannelState") == "4" && f.Header("Uniqueid") == f.Header("Linkedid"))
                arrived.Add(f.Header("Uniqueid")!);
            else if (f.Is("BridgeEnter") && arrived.Contains(f.Header("Uniqueid") ?? ""))
                return i;
        }

        throw new InvalidOperationException("premise: an arrived caller is bridged");
    }

    private static async Task ReconnectAsync(CallerCauseRig rig, BootingAsterisk second)
    {
        rig.Peer.CloseSession();
        rig.Run.ReleaseSecondPeer();
        await rig.Run.Reconnected.WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        await rig.Run.ServerLog.Logged("[LIVE] State loaded", 2).WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        rig.Peer = second;
        await rig.FenceAsync();
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task Reception_ShouldBeNotReceivingWithOneWarning_WhenTheCapturedRestrictedSessionBridgesSeveralCallers(string image)
    {
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        var frames = Restricted(image);
        var first = FirstArrivedCallerBridged(frames);

        // Up to the first arrived caller's bridge entry, then the rest of the session.
        await rig.ReplayAllAsync(frames.Take(first).ToList());
        var before = Reading(rig);
        await rig.ReplayAllAsync([frames[first]]);
        var at = Reading(rig);
        await rig.ReplayAllAsync(frames.Skip(first + 1).ToList());

        using var scope = new AssertionScope();
        before.Reception.Should().Be(DialplanStepReception.NotYetObserved, "nothing proved anything before that entry");
        at.Reception.Should().Be(DialplanStepReception.NotReceiving, "the first arrived caller's bridge entry is the evidence");
        Warnings(log).Should().Be(1, "one warning for the server, at the first caller's entry, not one per call");
        Reading(rig).Should().Be(at, "later calls verify the same thing and change nothing");
        rig.Events.OfType<CallLeftAloneEvent>().Should().BeEmpty("without dialplan steps no call is left alone");
        log.Entries.Single(e => e.Level == LogLevel.Warning).Line.Should().Contain(CallerCauseRig.ServerId)
            .And.Contain("dialplan");
    }

    [Fact]
    public async Task Reception_ShouldBeNotYetObservedWithNoWarning_WhenAPermittedServerCarriesNoCall()
    {
        // Written: an attach and a fence, no call.
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotYetObserved);
        Reading(rig).PreviousSessionReception.Should().BeNull();
        Warnings(log).Should().Be(0);
    }

    [Fact]
    public async Task Reception_ShouldReadTheSameThroughTheInterface_WhenTheEngineIsReachedAsICallSessionManager()
    {
        // Written: the reading a host that injects the interface gets, after the session's first dialplan step.
        await using var rig = await CallerCauseRig.StartAsync();
        var call = ConferenceReliefCapture.Of(Full, "n1-1");
        await rig.ReplayAllAsync(call.ToList());
        ICallSessionManager injected = rig.Manager;

        using var scope = new AssertionScope();
        injected.GetDialplanStepReception(CallerCauseRig.ServerId).Should().Be(Reading(rig),
            "the engine implements the interface member, not only its own method");
        Reading(rig).Reception.Should().Be(DialplanStepReception.Receiving, "premise: the captured call ran dialplan steps");
        injected.GetDialplanStepReception("never-attached").Should().BeNull();
    }

    /// <summary>
    /// A call on <paramref name="rig"/>'s server that leaves its reading verified: with a dialplan step, receiving; with
    /// an arrived caller bridged and none, not receiving.
    /// </summary>
    private static async Task VerifyAsync(CallerCauseRig rig, DialplanStepReception verified, string caller = "v-1")
    {
        await ArriveAsync(rig, caller);
        if (verified is DialplanStepReception.Receiving)
            await StepAsync(rig, caller);
        await ConnectAsync(rig, caller, "agent-of-" + caller);
        Reading(rig).Reception.Should().Be(verified, "premise: the first connection's reading is verified");
    }

    private static Task StepAsync(CallerCauseRig rig, string uid) =>
        rig.SendAsync("Newexten", ("Channel", Chan(uid)), ("Context", "from-pstn"), ("Extension", "600"),
            ("Exten", "600"), ("Priority", "2"), ("Application", "Dial"), ("AppData", "x"), ("Uniqueid", uid),
            ("Linkedid", uid));

    [Theory]
    [InlineData(DialplanStepReception.Receiving)]
    [InlineData(DialplanStepReception.NotReceiving)]
    public async Task Reception_ShouldBeNotYetObservedAndKeepTheEarlierValue_WhenAConnectionThatNamesNoSessionReplacesTheServer(
        DialplanStepReception verified)
    {
        // Written: a host that swaps, under one server id, the SDK's own connection for a wrapper of one.
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        await VerifyAsync(rig, verified);
        var before = Reading(rig);
        var lines = log.Entries.Count(e => e.Line.Contains("dialplan steps arrive", StringComparison.OrdinalIgnoreCase));

        rig.Detach();
        var detached = Reading(rig);
        await using var replacement = new VerbaraServer(new PlainAmiConnectionWrapper(rig.Run.Connection),
            NullLogger<VerbaraServer>.Instance);
        await replacement.StartAsync(TestContext.Current.CancellationToken);
        rig.Manager.AttachToServer(replacement, CallerCauseRig.ServerId);
        var after = Reading(rig);
        // The wrapped connection still gives no evidence, in either direction.
        await StepAsync(rig, "v-1");
        await ArriveAsync(rig, "v-2");
        await ConnectAsync(rig, "v-2", "agent-of-v-2");

        using var scope = new AssertionScope();
        detached.Should().Be(before, "with no server attached the last reading stands");
        after.Reception.Should().Be(DialplanStepReception.NotYetObserved, "the replacement's session has shown nothing");
        after.PreviousSessionReception.Should().Be(verified, "what the earlier connection verified is kept as the previous value");
        after.ChangedAt.Should().BeOnOrAfter(before.ChangedAt);
        Reading(rig).Should().Be(after, "a connection that names no AMI session never verifies one");
        log.Entries.Count(e => e.Line.Contains("dialplan steps arrive", StringComparison.OrdinalIgnoreCase))
            .Should().Be(lines, "a replacement logs nothing");
    }

    [Theory]
    [InlineData(DialplanStepReception.Receiving)]
    [InlineData(DialplanStepReception.NotReceiving)]
    public async Task Reception_ShouldBeNotYetObservedAndKeepTheEarlierValue_WhenAnotherSdkConnectionReplacesTheServer(
        DialplanStepReception verified)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await using var other = await CallerCauseRig.StartAsync(attach: false);
        await VerifyAsync(rig, verified);

        rig.Detach();
        rig.Manager.AttachToServer(other.Server, CallerCauseRig.ServerId);

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotYetObserved);
        Reading(rig).PreviousSessionReception.Should().Be(verified);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reception_ShouldBeReceivingAgain_WhenTheFirstServerReturnsAfterAReplacementAndTakesAStep(bool wrapped)
    {
        // Written: a host swaps the server back, its AMI session never having ended.
        await using var rig = await CallerCauseRig.StartAsync();
        await using var other = await CallerCauseRig.StartAsync(attach: false, wrapped: wrapped);
        await VerifyAsync(rig, DialplanStepReception.Receiving);

        rig.Detach();
        rig.Manager.AttachToServer(other.Server, CallerCauseRig.ServerId);
        var replaced = Reading(rig);
        rig.Detach();
        rig.Attach();
        await StepAsync(rig, "v-1");

        using var scope = new AssertionScope();
        replaced.Reception.Should().Be(DialplanStepReception.NotYetObserved);
        Reading(rig).Reception.Should().Be(DialplanStepReception.Receiving,
            "the first step after the return is the session's evidence again");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reception_ShouldBeOfTheLastServerAttached_WhenNobodyReadItWhileItWasAttached(bool wrapped)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await using var other = await CallerCauseRig.StartAsync(attach: false, wrapped: wrapped);
        await VerifyAsync(rig, DialplanStepReception.Receiving);

        rig.Detach();
        rig.Manager.AttachToServer(other.Server, CallerCauseRig.ServerId);
        rig.Detach();

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotYetObserved, "the value moved with the attach, not with a read");
        Reading(rig).PreviousSessionReception.Should().Be(DialplanStepReception.Receiving);
    }

    [Fact]
    public async Task Reception_ShouldStand_WhenTheSameServerIsDetachedAndAttachedAgain()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await VerifyAsync(rig, DialplanStepReception.Receiving);
        var before = Reading(rig);

        rig.Detach();
        rig.Attach();

        Reading(rig).Should().Be(before, "it is the same AMI session, which the reading is for");
    }

    [Fact]
    public async Task Reception_ShouldBeNotYetObserved_WhenTheSdkAttachesAfterTheCapturedCallersDialStep()
    {
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        var call = ConferenceReliefCapture.Of(Full, "n1-1");
        var dialStep = call.ToList().FindLastIndex(f => f.Is("Newexten") && f.Header("Application") == "Dial");

        // The capture as a session started after the caller's Dial step: none of its channels' arrivals is seen.
        await rig.ReplayAllAsync(call.Skip(dialStep + 1).Where(f => !f.Is("Newexten")).ToList());

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotYetObserved,
            "a call already past its dialplan step is no evidence");
        Warnings(log).Should().Be(0);
    }

    [Fact]
    public async Task Reception_ShouldBeNotYetObserved_WhenAPermittedServerCarriesOnlyAnOriginatedCallToAnApplication()
    {
        // Written: an originate whose channel runs an application, so no dialplan step arrives for it.
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        const string Originated = "o-1";
        await rig.SendAsync("Newchannel", ("Channel", Chan(Originated)), ("ChannelState", "0"),
            ("ChannelStateDesc", "Down"), ("CallerIDNum", "5550100"), ("Context", "default"), ("Exten", "s"),
            ("Priority", "1"), ("Uniqueid", Originated), ("Linkedid", Originated));
        await rig.SendAsync("DialBegin", ("DestChannel", Chan(Originated)), ("DestUniqueid", Originated),
            ("DestLinkedid", Originated), ("DialString", "x@loop"));
        await rig.SendAsync("DialEnd", ("DestChannel", Chan(Originated)), ("DestUniqueid", Originated),
            ("DestLinkedid", Originated), ("DialStatus", "ANSWER"));
        await rig.SendAsync("BridgeCreate", ("BridgeUniqueid", "br-o"), ("BridgeType", "basic"));
        await rig.SendAsync("BridgeEnter", ("BridgeUniqueid", "br-o"), ("BridgeNumChannels", "1"),
            ("Channel", Chan(Originated)), ("Uniqueid", Originated), ("Linkedid", Originated));
        await HangupAsync(rig, Originated, 16);

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotYetObserved, "an originated channel is no evidence");
        Warnings(log).Should().Be(0);
    }

    [Fact]
    public async Task Reception_ShouldBeReceivingWithNoWarning_WhenTheCapturedPermittedSessionCarriesCalls()
    {
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        await rig.ReplayAllAsync(Full);

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(DialplanStepReception.Receiving);
        Warnings(log).Should().Be(0);
        Recoveries(log).Should().Be(0, "nothing was missing before");
        rig.Events.OfType<CallLeftAloneEvent>().Should().ContainSingle("the c2-g call's caller is left alone");
    }

    [Fact]
    public async Task Reception_ShouldWarnOnceInTotal_WhenAReconnectFindsTheCapturedRestrictionAgain()
    {
        var log = new SignalingLogger<CallSessionManager>();
        var second = new BootingAsterisk { BootedAtLogin = true };
        await using var rig = await CallerCauseRig.StartAsync(second: second, managerLog: log);
        await rig.ReplayAllAsync(RestrictedEarlier);
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotReceiving, "premise: the first session is restricted");

        await ReconnectAsync(rig, second);
        var afterLogin = Reading(rig);
        var frames = Restricted("24.0.0");
        var first = FirstArrivedCallerBridged(frames);
        await rig.ReplayAllAsync(frames.Take(first).ToList());
        var beforeEvidence = Reading(rig);
        await rig.ReplayAllAsync(frames.Skip(first).ToList());

        using var scope = new AssertionScope();
        afterLogin.Reception.Should().Be(DialplanStepReception.NotYetObserved, "a login starts a session with no evidence");
        afterLogin.PreviousSessionReception.Should().Be(DialplanStepReception.NotReceiving, "the earlier verdict is readable");
        beforeEvidence.Reception.Should().Be(DialplanStepReception.NotYetObserved, "until the first arrived caller is bridged");
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotReceiving);
        Warnings(log).Should().Be(1, "a reconnect that verifies the same restriction does not warn again");
    }

    [Fact]
    public async Task Reception_ShouldRecoverWithOneInformationLine_WhenAReconnectGrantsTheCapturedDialplanClass()
    {
        var log = new SignalingLogger<CallSessionManager>();
        var second = new BootingAsterisk { BootedAtLogin = true };
        await using var rig = await CallerCauseRig.StartAsync(second: second, managerLog: log);
        await rig.ReplayAllAsync(RestrictedEarlier);

        await ReconnectAsync(rig, second);
        await rig.ReplayAllAsync(Full);

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(DialplanStepReception.Receiving);
        Reading(rig).PreviousSessionReception.Should().Be(DialplanStepReception.NotReceiving);
        Warnings(log).Should().Be(1, "only the restricted session warned");
        Recoveries(log).Should().Be(1, "the return to receiving is logged once");
    }

    [Fact]
    public async Task Reception_ShouldBeReceivingAgain_WhenAReconnectFindsTheCapturedPermittedSessionAgain()
    {
        var log = new SignalingLogger<CallSessionManager>();
        var second = new BootingAsterisk { BootedAtLogin = true };
        await using var rig = await CallerCauseRig.StartAsync(second: second, managerLog: log);
        await rig.ReplayAllAsync(Full);
        Reading(rig).Reception.Should().Be(DialplanStepReception.Receiving, "premise: the first session is permitted");

        await ReconnectAsync(rig, second);
        var afterLogin = Reading(rig);
        var frames = Full;
        var firstStep = frames.ToList().FindIndex(f => f.Is("Newexten"));
        await rig.ReplayAllAsync(frames.Take(firstStep + 1).ToList());
        var atFirstStep = Reading(rig);
        await rig.ReplayAllAsync(frames.Skip(firstStep + 1).ToList());

        // The first session's first step spent the engine's ask for a step; the new session asks again, or its first
        // step would never reach the engine.
        using var scope = new AssertionScope();
        afterLogin.Reception.Should().Be(DialplanStepReception.NotYetObserved, "a login starts a session with no evidence");
        atFirstStep.Reception.Should().Be(DialplanStepReception.Receiving, "the new session's first step is its evidence");
        Reading(rig).Reception.Should().Be(DialplanStepReception.Receiving, "the new session's steps are its evidence");
        Reading(rig).PreviousSessionReception.Should().Be(DialplanStepReception.Receiving);
        Warnings(log).Should().Be(0);
        Recoveries(log).Should().Be(0, "nothing was missing");
    }

    [Fact]
    public async Task Reception_ShouldWarn_WhenAReconnectLosesTheCapturedDialplanClass()
    {
        var log = new SignalingLogger<CallSessionManager>();
        var second = new BootingAsterisk { BootedAtLogin = true };
        await using var rig = await CallerCauseRig.StartAsync(second: second, managerLog: log);
        await rig.ReplayAllAsync(Full);
        Reading(rig).Reception.Should().Be(DialplanStepReception.Receiving, "premise: the first session is permitted");

        await ReconnectAsync(rig, second);
        await rig.ReplayAllAsync(Restricted("24.0.0"));

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotReceiving, "receiving does not survive the session");
        Reading(rig).PreviousSessionReception.Should().Be(DialplanStepReception.Receiving);
        Warnings(log).Should().Be(1, "a verified loss is a new fact");
    }

    [Fact]
    public async Task Reception_ShouldBeJudgedPerServer_WhenOneCapturedServerIsRestrictedAndTheOtherIsNot()
    {
        var log = new SignalingLogger<CallSessionManager>();
        await using var restricted = await CallerCauseRig.StartAsync(managerLog: log);
        await using var permitted = await CallerCauseRig.StartAsync(attach: false);
        restricted.Manager.AttachToServer(permitted.Server, "other");
        await permitted.FenceAsync();

        await restricted.ReplayAllAsync(Restricted("24.0.0"));
        await permitted.ReplayAllAsync(Full);

        using var scope = new AssertionScope();
        Reading(restricted).Reception.Should().Be(DialplanStepReception.NotReceiving);
        Reading(restricted, "other").Reception.Should().Be(DialplanStepReception.Receiving);
        Warnings(log).Should().Be(1, "only the restricted server warns");
        log.Entries.Single(e => e.Level == LogLevel.Warning).Line.Should().Contain(CallerCauseRig.ServerId)
            .And.NotContain("other");
    }

    [Fact]
    public async Task Reception_ShouldRecoverWithOneInformationLine_WhenAStepArrivesAfterTheVerdictInTheSameSession()
    {
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        await rig.ReplayAllAsync(RestrictedEarlier);
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotReceiving, "premise");

        // Written: the host widened its event mask, and a step of a held channel arrives on the same session.
        await ArriveAsync(rig, "late-1");
        await rig.SendAsync("Newexten", ("Channel", Chan("late-1")), ("Context", "from-pstn"), ("Extension", "600"),
            ("Exten", "600"), ("Priority", "2"), ("Application", "Wait"), ("AppData", "1"), ("Uniqueid", "late-1"),
            ("Linkedid", "late-1"));

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(DialplanStepReception.Receiving);
        Reading(rig).PreviousSessionReception.Should().BeNull("no earlier session verified anything");
        Warnings(log).Should().Be(1);
        Recoveries(log).Should().Be(1);
    }

    public static TheoryData<string> ShapingActions => new("Filter", "Events");

    /// <summary>
    /// Written and replayed: an <c>Events</c> or <c>Filter</c> action sent through the SDK's own connection before the
    /// first call, then the restricted capture. The action keeps the calls from the caller-cause proof, not from the
    /// visible-limit evidence: the session still names its AMI session, and a caller arrived on it.
    /// </summary>
    [Theory]
    [MemberData(nameof(ShapingActions))]
    public async Task Reception_ShouldBeNotReceivingWithOneWarning_WhenAnActionShapedTheRestrictedSessionBeforeItsCalls(
        string kind)
    {
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        ManagerAction action = kind == "Events"
            ? new EventsAction { EventMask = "on" }
            : new FilterAction { Operation = "Add", Filter = "!Event: Newexten" };
        await rig.Run.Connection.SendActionAsync(action, TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);

        await rig.ReplayAllAsync(Restricted("24.0.0"));

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotReceiving,
            "the restriction shows on a shaped session as on any other");
        Warnings(log).Should().Be(1);
    }

    /// <summary>
    /// Replayed over a plain wrapper of the connection, which names no AMI session: neither the permitted capture's
    /// steps nor the restricted capture's bridge entries are evidence, since a login there could not reset the value.
    /// </summary>
    [Fact]
    public async Task Reception_ShouldStayNotYetObserved_WhenTheConnectionNamesNoAmiSession()
    {
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(wrapped: true, managerLog: log);

        await rig.ReplayAllAsync(Full);
        var afterSteps = Reading(rig);
        await rig.ReplayAllAsync(Restricted("24.0.0"));

        using var scope = new AssertionScope();
        rig.Events.OfType<CallLeftAloneEvent>().Should().ContainSingle("premise: the steps reached the engine");
        afterSteps.Reception.Should().Be(DialplanStepReception.NotYetObserved,
            "a receiving value no login could reset would outlive a reconnect that lost the class");
        Reading(rig).Reception.Should().Be(DialplanStepReception.NotYetObserved);
        Warnings(log).Should().Be(0);
        Recoveries(log).Should().Be(0);
    }
}
