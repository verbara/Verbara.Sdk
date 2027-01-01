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
using Verbara.Sdk.Tests.Shared.Threading;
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
    public async Task Reception_ShouldBeReceivingAgain_WhenTheFirstServerReturnsAfterAReplacement(bool wrapped)
    {
        // Written: a host swaps the server back, its AMI session, which delivered steps, never having ended.
        await using var rig = await CallerCauseRig.StartAsync();
        await using var other = await CallerCauseRig.StartAsync(attach: false, wrapped: wrapped);
        await VerifyAsync(rig, DialplanStepReception.Receiving);

        rig.Detach();
        rig.Manager.AttachToServer(other.Server, CallerCauseRig.ServerId);
        var replaced = Reading(rig);
        rig.Detach();
        rig.Attach();
        var back = Reading(rig);
        await StepAsync(rig, "v-1");

        using var scope = new AssertionScope();
        replaced.Reception.Should().Be(DialplanStepReception.NotYetObserved);
        back.Reception.Should().Be(DialplanStepReception.Receiving, "receiving is final for the session the server returned on");
        Reading(rig).Should().Be(back, "a later step verifies the same thing");
    }

    [Fact]
    public async Task Reception_ShouldLogTheRecoveryAtTheNextStep_WhenAReceivingServerReturnsAfterARestrictedOne()
    {
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        await using var other = await CallerCauseRig.StartAsync(attach: false);
        await VerifyAsync(rig, DialplanStepReception.Receiving);
        rig.Detach();
        rig.Manager.AttachToServer(other.Server, CallerCauseRig.ServerId);
        await ArriveAsync(other, "o-1");
        await ConnectAsync(other, "o-1", "agent-of-o-1");
        Warnings(log).Should().Be(1, "premise: the replacement is restricted");

        rig.Detach();
        rig.Attach();
        var back = Reading(rig);
        await StepAsync(rig, "v-1");
        await StepAsync(rig, "v-1");

        using var scope = new AssertionScope();
        back.Reception.Should().Be(DialplanStepReception.Receiving);
        back.PreviousSessionReception.Should().Be(DialplanStepReception.NotReceiving);
        Recoveries(log).Should().Be(1, "the return to receiving is logged once, at the first step that shows it");
        Warnings(log).Should().Be(1);
    }

    /// <summary>What stood under the server id between the first server's detach and its return.</summary>
    public enum Between
    {
        /// <summary>No server.</summary>
        Nothing,

        /// <summary>A server over another SDK connection to another Asterisk.</summary>
        OtherAsterisk,

        /// <summary>A server over another SDK connection to the same Asterisk, which lists the kept call.</summary>
        SameAsterisk,

        /// <summary>The same, over a connection that names no AMI session.</summary>
        SameAsteriskWrapped,

        /// <summary>A server that never started.</summary>
        NeverStarted,
    }

    public static TheoryData<Between, bool, bool> Returns
    {
        get
        {
            var rows = new TheoryData<Between, bool, bool>();
            foreach (var between in Enum.GetValues<Between>())
            {
                rows.Add(between, true, false);
                rows.Add(between, false, false);
                rows.Add(between, false, true);
            }

            return rows;
        }
    }

    /// <summary>
    /// Written: a caller arrives on the first server, which is detached with the call kept, and attached again on the same
    /// AMI session; the caller is bridged after the return. Its dialplan step came before the detach or while the server
    /// was detached, where no one reads it, so its bridge entry shows nothing about the session.
    /// </summary>
    [Theory]
    [MemberData(nameof(Returns))]
    public async Task Reception_ShouldNotBeNotReceiving_WhenACallKeptAcrossTheReturnIsBridged(Between between,
        bool stepSeen, bool shaped)
    {
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        await using var other = await CallerCauseRig.StartAsync(attach: false,
            wrapped: between is Between.SameAsteriskWrapped, first: new BootingAsterisk
            {
                BootedAtLogin = true,
                StatusChannels = between is Between.SameAsterisk or Between.SameAsteriskWrapped
                    ? [new StatusChannel("v-1", Chan("v-1"), "v-1", 4)]
                    : [],
            });
        await using var neverStarted = new VerbaraServer(other.Run.Connection, NullLogger<VerbaraServer>.Instance);
        if (shaped)
        {
            await rig.Run.Connection.SendActionAsync(new EventsAction { EventMask = "on" }, TestContext.Current.CancellationToken)
                .AsTask().WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        }

        await ArriveAsync(rig, "v-1");
        if (stepSeen)
            await StepAsync(rig, "v-1");
        rig.Detach();
        if (!stepSeen)
            await StepAsync(rig, "v-1");
        if (between is not Between.Nothing)
        {
            rig.Manager.AttachToServer(between is Between.NeverStarted ? neverStarted : other.Server, CallerCauseRig.ServerId);
            rig.Detach();
        }

        rig.Attach();
        await ConnectAsync(rig, "v-1", "agent-of-v-1");

        using var scope = new AssertionScope();
        Reading(rig).Reception.Should().Be(stepSeen ? DialplanStepReception.Receiving : DialplanStepReception.NotYetObserved);
        Warnings(log).Should().Be(0);

        // Control: a caller that arrives after the return is evidence as on any attachment.
        await ArriveAsync(rig, "v-2");
        await ConnectAsync(rig, "v-2", "agent-of-v-2");
        Reading(rig).Reception.Should().Be(stepSeen ? DialplanStepReception.Receiving : DialplanStepReception.NotReceiving);
        Warnings(log).Should().Be(stepSeen ? 0 : 1);
    }

    [Theory]
    [InlineData(DialplanStepReception.Receiving)]
    [InlineData(DialplanStepReception.NotReceiving)]
    public async Task Reception_ShouldStayTheNewServers_WhenAStepOfTheReplacedServerIsHandledLate(DialplanStepReception verified)
    {
        // The step's notice stops before the engine's handler, which a detach does not wait for, until the replacement
        // is attached and its reading verified.
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(attach: false, managerLog: log);
        await using var other = await CallerCauseRig.StartAsync(attach: false);
        using var inside = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        rig.Server.Channels.DialplanStepNoticed += _ =>
        {
            inside.Set();
            go.Wait(CallerCauseRig.Bound);
        };
        rig.Attach();
        rig.Server.Channels.OnNewChannel("x-1", Chan("x-1"), Verbara.Sdk.Enums.ChannelState.Up);
        var late = TestThread.Start(() => rig.Server.Channels.OnNewExten("x-1", "from-pstn", "600", 1));
        inside.Wait(CallerCauseRig.Bound, TestContext.Current.CancellationToken).Should().BeTrue("premise: the step is being raised");
        rig.Detach();
        rig.Manager.AttachToServer(other.Server, CallerCauseRig.ServerId);
        await ArriveAsync(other, "o-1");
        if (verified is DialplanStepReception.Receiving)
            await StepAsync(other, "o-1");
        await ConnectAsync(other, "o-1", "agent-of-o-1");
        var before = Reading(rig);
        before.Reception.Should().Be(verified, "premise");

        go.Set();
        late.Join(CallerCauseRig.Bound).Should().BeTrue("premise: the late handler ends");
        var after = Reading(rig);
        await ArriveAsync(other, "o-2");
        await ConnectAsync(other, "o-2", "agent-of-o-2");

        using var scope = new AssertionScope();
        after.Should().Be(before, "the reading is the attached server's");
        Reading(rig).Should().Be(before);
        Warnings(log).Should().Be(verified is DialplanStepReception.NotReceiving ? 1 : 0);
        Recoveries(log).Should().Be(0);
    }

    [Fact]
    public async Task Reception_ShouldStayTheNewServers_WhenACallersBridgeEntryOfTheReplacedServerIsHandledLate()
    {
        // The replacement is another connection to the same Asterisk, so the kept call goes on under it; the first
        // server's report of the caller's bridge entry has found the call and stops there.
        var log = new SignalingLogger<CallSessionManager>();
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        await using var other = await CallerCauseRig.StartAsync(attach: false, first: new BootingAsterisk
        {
            BootedAtLogin = true,
            StatusChannels = [new StatusChannel("v-1", Chan("v-1"), "v-1", 4)],
        });
        await ArriveAsync(rig, "v-1");
        rig.Server.Bridges.OnBridgeCreated(Bridge("v-1"), "basic", "simple_bridge", null, null);
        using var inside = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        rig.Manager.StepHook = (step, _, _) =>
        {
            if (step is not HandlerStep.BridgeEntryFound || inside.IsSet)
                return;
            inside.Set();
            go.Wait(CallerCauseRig.Bound);
        };
        var late = TestThread.Start(() => rig.Server.Bridges.OnChannelEntered(Bridge("v-1"), "v-1"));
        inside.Wait(CallerCauseRig.Bound, TestContext.Current.CancellationToken).Should().BeTrue("premise: the entry is being handled");
        rig.Detach();
        rig.Manager.AttachToServer(other.Server, CallerCauseRig.ServerId);
        var before = Reading(rig);

        go.Set();
        late.Join(CallerCauseRig.Bound).Should().BeTrue("premise: the late handler ends");

        using var scope = new AssertionScope();
        rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, "v-1").Should().NotBeNull("premise: the call is kept");
        before.Reception.Should().Be(DialplanStepReception.NotYetObserved, "premise");
        Reading(rig).Should().Be(before, "the entry says nothing about the attached server");
        Warnings(log).Should().Be(0);
    }

    [Fact]
    public async Task Reception_ShouldStayTheNewSessions_WhenAHostsReadIsHeldAcrossAReconnect()
    {
        var log = new SignalingLogger<CallSessionManager>();
        var second = new BootingAsterisk { BootedAtLogin = true };
        await using var rig = await CallerCauseRig.StartAsync(second: second, managerLog: log);
        await VerifyAsync(rig, DialplanStepReception.Receiving);
        using var inside = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        DialplanStepReceptionInfo? held = null;
        var reader = TestThread.Start(() =>
        {
            var mine = Environment.CurrentManagedThreadId;
            rig.Manager.StepHook = (step, _, _) =>
            {
                if (step is not HandlerStep.ReceptionReadStarted || Environment.CurrentManagedThreadId != mine)
                    return;
                inside.Set();
                go.Wait(CallerCauseRig.Bound);
            };
            held = Reading(rig);
        });
        inside.Wait(CallerCauseRig.Bound, TestContext.Current.CancellationToken).Should().BeTrue("premise: the read started");
        await ReconnectAsync(rig, second);
        await ArriveAsync(rig, "v-2");
        await StepAsync(rig, "v-2");

        go.Set();
        reader.Join(CallerCauseRig.Bound).Should().BeTrue("premise: the read ends");
        await ConnectAsync(rig, "v-2", "agent-of-v-2");

        using var scope = new AssertionScope();
        held!.Reception.Should().Be(DialplanStepReception.Receiving, "the value read is the current session's");
        Reading(rig).Should().Be(held);
        Warnings(log).Should().Be(0);
    }

    [Fact]
    public async Task Reception_ShouldStayNotYetObserved_WhenAStepOfTheLostSessionIsHandledAfterTheReconnect()
    {
        // The handler of the first session's step stops once it has read that session; the connection reconnects meanwhile.
        var log = new SignalingLogger<CallSessionManager>();
        var second = new BootingAsterisk { BootedAtLogin = true };
        await using var rig = await CallerCauseRig.StartAsync(second: second, managerLog: log);
        rig.Server.Channels.OnNewChannel("x-1", Chan("x-1"), Verbara.Sdk.Enums.ChannelState.Up);
        using var inside = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        rig.Manager.StepHook = (step, _, _) =>
        {
            if (step is not HandlerStep.DialplanStepSessionRead || inside.IsSet)
                return;
            inside.Set();
            go.Wait(CallerCauseRig.Bound);
        };
        var late = TestThread.Start(() => rig.Server.Channels.OnNewExten("x-1", "from-pstn", "600", 1));
        inside.Wait(CallerCauseRig.Bound, TestContext.Current.CancellationToken).Should().BeTrue("premise: the step is being handled");
        await ReconnectAsync(rig, second);

        go.Set();
        late.Join(CallerCauseRig.Bound).Should().BeTrue("premise: the late handler ends");
        var after = Reading(rig);
        await ArriveAsync(rig, "v-2");
        await StepAsync(rig, "v-2");

        using var scope = new AssertionScope();
        after.Reception.Should().Be(DialplanStepReception.NotYetObserved, "the step was the lost session's");
        Reading(rig).Reception.Should().Be(DialplanStepReception.Receiving, "the new session's own first step is still asked for");
        Warnings(log).Should().Be(0);
    }

    [Theory]
    [InlineData(DialplanStepReception.Receiving)]
    [InlineData(DialplanStepReception.NotReceiving)]
    public async Task Reception_ShouldBeLoggedOutsideItsGate_WhenTheHostsLoggerWaitsForAThreadThatReadsIt(
        DialplanStepReception line)
    {
        // Written: a logger that takes a lock another thread of the host holds while it asks the engine for the reading.
        CallSessionManager? manager = null;
        var read = new List<bool>();
        var log = new HookedLogger(line is DialplanStepReception.NotReceiving ? "No dialplan steps arrive" : "Dialplan steps arrive", () =>
        {
            var reader = TestThread.Start(() => manager!.GetDialplanStepReception(CallerCauseRig.ServerId));
            read.Add(reader.Join(TimeSpan.FromSeconds(5)));
        });
        await using var rig = await CallerCauseRig.StartAsync(managerLog: log);
        manager = rig.Manager;

        await VerifyAsync(rig, DialplanStepReception.NotReceiving);
        if (line is DialplanStepReception.Receiving)
            await StepAsync(rig, "v-1");

        read.Should().Equal([true], "one line, and the host's other thread is not held by the engine while it is written");
    }

    private sealed class HookedLogger(string text, Action onLine) : ILogger<CallSessionManager>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith(text, StringComparison.Ordinal))
                onLine();
        }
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
