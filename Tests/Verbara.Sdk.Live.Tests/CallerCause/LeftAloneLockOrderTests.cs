using System.Diagnostics;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Channels;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using static Verbara.Sdk.Live.Tests.CallerCause.SyntheticCall;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The lock order of the session engine: a channel's lock, then a call's. The walks of
/// <see cref="CallSessionManager.AdmitExistingCalls"/> and <see cref="CallSessionManager.RegisterReconstructedSession"/>
/// hold the first while they take the second, so a report's handler, which holds the call's lock while it asks Live for
/// the caller's next step, withdraws that ask or reads whether its hang-up began, must take no channel lock: otherwise the
/// two wait for each other for good, and the thread that delivers the server's reports is lost.
/// </summary>
/// <remarks>
/// The overlap is made, not waited for: the reporting thread takes the call's lock (which is re-entrant, so its own
/// handler runs inside it, as a handler delayed there would), starts the walk, waits until the walk holds the caller's
/// channel lock, and only then lets the handler go on. <see cref="Bound"/> is a hang bound, reached only by a defect.
/// </remarks>
public sealed class LeftAloneLockOrderTests
{
    private const string Caller = "c-1";
    private const string Agent = "a-1";
    private const string Queue = "q1";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>A report whose handler asks Live something about the caller's channel under the call's lock.</summary>
    public enum Report
    {
        /// <summary>The caller leaves its bridge empty: the call is marked and Live asked for its next step.</summary>
        BridgeLeave,

        /// <summary>The caller of a marked call dials: the ask is withdrawn.</summary>
        Dial,

        /// <summary>The caller of a marked call enters a bridge: the ask is withdrawn.</summary>
        BridgeEntry,

        /// <summary>The caller of a marked call joins a queue: the ask is withdrawn.</summary>
        QueueJoin,

        /// <summary>The caller of a marked call takes its next step: whether its hang-up began is read.</summary>
        Step,

        /// <summary>The caller leaves a queue unanswered: whether its hang-up began is read.</summary>
        QueueLeave,
    }

    [Theory]
    [InlineData(Report.BridgeLeave, CallSessionState.Connected)]
    [InlineData(Report.Dial, CallSessionState.Connected)]
    [InlineData(Report.BridgeEntry, CallSessionState.Connected)]
    [InlineData(Report.QueueJoin, CallSessionState.Queued)]
    [InlineData(Report.Step, CallSessionState.LeftAlone)]
    [InlineData(Report.QueueLeave, CallSessionState.LeftAlone)]
    public async Task AdmitExistingCalls_ShouldFinishWithTheReport_WhenItsWalkHoldsTheCallersChannel(Report report,
        CallSessionState expected)
    {
        var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await HangupAsync(rig, Agent, 16, Caller);
        if (report is Report.QueueLeave)
        {
            await rig.SendAsync("QueueCallerJoin", ("Channel", Chan(Caller)), ("Uniqueid", Caller),
                ("Linkedid", Caller), ("Queue", Queue), ("Position", "1"), ("Count", "1"));
            await rig.SendAsync("QueueCallerAbandon", ("Channel", Chan(Caller)), ("Uniqueid", Caller),
                ("Linkedid", Caller), ("Queue", Queue), ("Position", "1"), ("OriginalPosition", "1"), ("HoldTime", "3"));
        }
        else if (report is not Report.BridgeLeave)
        {
            await LeaveBridgeAsync(rig, Caller, Caller);
        }

        var call = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!;
        call.AwaitsStepAfterEmptyLeave.Should().Be(report is not (Report.BridgeLeave or Report.QueueLeave), "premise");

        var overlap = await OverlapAsync(rig, call, report,
            () => rig.Manager.AdmitExistingCalls(CallerCauseRig.ServerId).AsTask().Wait());

        using (new AssertionScope())
        {
            overlap.WalkHeldTheChannel.Should().BeTrue("premise: the walk held the channel while the handler ran");
            overlap.Finished.Should().BeTrue($"the walk and the handling of a {report} both finish");
        }

        call.State.Should().Be(expected, "the report was handled as it is with no walk");
        call.AwaitsStepAfterEmptyLeave.Should().Be(report is Report.BridgeLeave);
        // Not disposed on a failure: a disposal would wait for the threads the defect left waiting for each other.
        await rig.DisposeAsync();
    }

    [Theory]
    [InlineData(Report.BridgeLeave)]
    [InlineData(Report.BridgeEntry)]
    public async Task RegisterReconstructedSession_ShouldFinishWithTheReport_WhenItsWalkHoldsTheCallersChannel(Report report)
    {
        // The caller's channel is up on the server before the manager attaches, and the host registers the call it
        // rebuilt; no live call exists for it until then.
        var rig = await CallerCauseRig.StartAsync(attach: false);
        await ArriveAsync(rig, Caller, "6", "Up");
        await rig.SendAsync("BridgeCreate", ("BridgeUniqueid", Bridge(Caller)), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("BridgeNumChannels", "0"));
        await EnterAsync(rig, Caller, Caller);
        rig.Attach();
        await rig.FenceAsync();
        var call = new CallSession("restored", Caller, CallerCauseRig.ServerId, CallDirection.Inbound);
        call.Transition(CallSessionState.Dialing);
        call.Transition(CallSessionState.Connected);
        call.AddParticipant(new SessionParticipant
        {
            UniqueId = Caller,
            Channel = Chan(Caller),
            Technology = "PJSIP",
            Role = ParticipantRole.Caller,
            JoinedAt = DateTimeOffset.UtcNow,
        });

        var overlap = await OverlapAsync(rig, call, report, () =>
        {
            var registered = rig.Manager.RegisterReconstructedSession(call);
            registered.Should().BeTrue("premise: the call registers");
        }, marks: report is Report.BridgeEntry, registration: true);

        using (new AssertionScope())
        {
            overlap.WalkHeldTheChannel.Should().BeTrue("premise: the walk held the channel while the handler ran");
            overlap.Finished.Should().BeTrue($"the registration and the handling of a {report} both finish");
        }

        call.AwaitsStepAfterEmptyLeave.Should().Be(report is Report.BridgeLeave);
        await rig.DisposeAsync();
    }

    /// <summary>
    /// Runs <paramref name="walk"/> and the handling of <paramref name="report"/> so that the walk holds the caller's
    /// channel lock while the handler is inside the call's.
    /// </summary>
    private static async Task<(bool WalkHeldTheChannel, bool Finished)> OverlapAsync(CallerCauseRig rig, CallSession call,
        Report report, Action walk, bool marks = false, bool registration = false)
    {
        var channel = rig.Server.Channels.GetByUniqueId(Caller)!;
        var held = false;
        var inside = false;
        Task? walking = null;
        using var claimed = new ManualResetEventSlim();
        using var taken = new ManualResetEventSlim();
        if (registration)
        {
            rig.Manager.StepHook = (step, _, _) =>
            {
                if (step is HandlerStep.RegistrationLegClaimed)
                    claimed.Set();
            };
        }

        void Enter()
        {
            if (inside) return;
            inside = true;
            if (registration)
            {
                // In the engine's own order, channel then call: the registration writes its indexes, then its walk stops at
                // the channel, so it cannot take the call's lock before this thread does.
                channel.SyncRoot.Enter();
                walking = Start(walk);
                claimed.Wait(Bound).Should().BeTrue("premise: the registration claims its leg");
                call.SyncRoot.Enter();
                if (marks)
                    rig.Server.Bridges.OnChannelLeft(Bridge(Caller), Caller);
                channel.SyncRoot.Exit();
            }
            else
            {
                call.SyncRoot.Enter();
                walking = Start(walk);
            }

            // fence-allow: LOOP-DRIVER — waits for the walk to take the channel's lock, which it announces nowhere else; the premise is asserted
            held = SpinWait.SpinUntil(() => IsHeldByAnother(channel), Bound);
            taken.Set();
        }

        var reporting = Start(() =>
        {
            Action<AsteriskChannel>? onStep = null;
            try
            {
                switch (report)
                {
                    case Report.BridgeLeave:
                        Enter();
                        rig.Server.Bridges.OnChannelLeft(Bridge(Caller), Caller);
                        break;
                    case Report.BridgeEntry:
                        Enter();
                        rig.Server.Bridges.OnChannelEntered(Bridge(Caller), Caller);
                        break;
                    case Report.QueueJoin:
                        Enter();
                        rig.Server.Queues.OnCallerJoined(Queue, Chan(Caller), "5550100", 1, Caller, rig.Server.ReadEventLossEpoch());
                        break;
                    case Report.QueueLeave:
                        Enter();
                        rig.Server.Queues.OnCallerLeaveReported(Caller, Queue, Chan(Caller), rig.Server.ReadEventLossEpoch());
                        break;
                    case Report.Dial:
                        // The table applies a dial and a step under the channel's own lock first, so these two enter the
                        // call's lock where their handler does, once that lock is released.
                        rig.Manager.StepHook = (step, _, _) =>
                        {
                            if (step is HandlerStep.DialBeginFound)
                                Enter();
                        };
                        rig.Server.Channels.OnDialBegin(Caller, Agent, Chan(Agent), "1001");
                        break;
                    case Report.Step:
                        onStep = _ => Enter();
                        rig.Server.Channels.ChannelDialplanStep += onStep;
                        rig.Server.Channels.OnNewExten(Caller, "from-pstn", "600", 3);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(report), report, null);
                }
            }
            finally
            {
                if (onStep is not null)
                    rig.Server.Channels.ChannelDialplanStep -= onStep;
                if (inside)
                    call.SyncRoot.Exit();
            }
        });

        var clock = Stopwatch.StartNew();
        taken.Wait(Bound + Bound).Should().BeTrue("premise: the reporting thread entered the call's lock");
        var finished = await Finishes(reporting, clock) && await Finishes(walking!, clock);
        if (finished)
        {
            await reporting;
            await walking!;
            rig.Manager.StepHook = null;
        }

        return (held, finished);
    }

    private static async Task<bool> Finishes(Task work, Stopwatch clock)
    {
        var left = Bound + Bound - clock.Elapsed;
        return await BoundedWait.WhenAnyAsync(work, token => Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.Zero, token)) == work; // fence-allow: GUARD-TIMEOUT — a hang bound: only two threads waiting for each other for good reach it
    }

    private static Task Start(Action work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // Reads whether another thread holds the channel's lock: the walk is the only one that takes it here.
    private static bool IsHeldByAnother(AsteriskChannel channel)
    {
        if (!channel.SyncRoot.TryEnter())
            return true;
        channel.SyncRoot.Exit();
        return false;
    }
}
