using FluentAssertions;
using Verbara.Sdk.Live.Channels;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using Verbara.Sdk.Tests.Shared.Sessions;

namespace Verbara.Sdk.Live.Tests.Server;

/// <summary>
/// The edges of a late arrival (see <see cref="DelayedArrivalEndingResidualTests"/>): the session engine handles a
/// channel's <c>ChannelAdded</c> after it already handled that channel's <c>ChannelRemoved</c>, and what the engine does
/// about it must leave no other call or index entry wrong — a second leg that finds the arrival's call, a release that
/// lets go of the ended call the arrival replaced, and a removal delivered to an attachment that is no longer active.
/// </summary>
/// <remarks>
/// Every fact produces the overtaking the same way: a subscriber before the engine holds X's <c>ChannelAdded</c> while a
/// second thread hangs X up, and the outbox raises the removal once its bounded turn wait runs out.
/// </remarks>
public sealed class LateArrivalWithdrawalTests(ITestOutputHelper output)
{
    private const string ServerId = "server";

    [Fact]
    public async Task OnChannelAdded_ShouldLeaveTheSecondLegOnAnAnnouncedCall_WhenItFindsTheLateArrivalsCall()
    {
        await using var rig = await EndingBaselineRig.CreateAsync();
        using var added = new NotificationGate();
        using var published = new NotificationGate();
        rig.Run.Server.Channels.ChannelAdded += c => { if (c.UniqueId == "X") added.Hold(); };
        rig.Attach();
        var zFound = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Manager.StepHook = (step, _, id) =>
        {
            if (step == HandlerStep.ArrivalPublished && id == "X") published.Hold();
            if (step == HandlerStep.JoinFound && id == "Z") zFound.TrySetResult(Thread.CurrentThread);
        };
        var workers = new List<Task>();
        CallSession? zCall = null;
        try
        {
            await NotificationGate.RunAsync([added, published], workers, async () =>
            {
                workers.Add(Task.Run(() => rig.Add("X")));
                await added.Entered.Task.WaitAsync(EndingBaselineRig.Bound);
                var hangup = Task.Run(() => rig.Hangup("X"));
                workers.Add(hangup);
                // The removal overtakes the held arrival and finds no call for L.
                await hangup.WaitAsync(EndingBaselineRig.Bound);
                added.Release();
                await published.Entered.Task.WaitAsync(EndingBaselineRig.Bound);
                var second = Task.Run(() => rig.Add("Z"));
                workers.Add(second);
                // Z found X's call by L. It joins that call at once if nothing holds the call's lock, or it waits for
                // the lock, which X's arrival holds from its publish to its decision; wait for one of the two.
                var zThread = await zFound.Task.WaitAsync(EndingBaselineRig.Bound);
                await UntilAsync(() => second.IsCompleted
                    || zThread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin));
                output.WriteLine($"Z found X's call while X's call was published and not yet decided (Z returned: "
                    + $"{second.IsCompleted}): " + Describe(rig, rig.Manager.GetByChannelId(ServerId, "Z")));
                published.Release();
                await workers[0].WaitAsync(EndingBaselineRig.Bound);
                await second.WaitAsync(EndingBaselineRig.Bound);
                zCall = rig.Manager.GetByChannelId(ServerId, "Z");
                output.WriteLine("after X's arrival returned: " + Describe(rig, zCall));
                rig.Hangup("Z");
                output.WriteLine("after Z hung up: " + Describe(rig, zCall));
            });
        }
        finally
        {
            rig.Manager.StepHook = null;
        }

        new
        {
            ZPresent = zCall is not null && zCall.Participants.Any(p => p.UniqueId == "Z"),
            ZCallHeld = zCall is not null && ReferenceEquals(rig.Manager.GetById(zCall.SessionId), zCall),
            ZCallStarts = zCall is null ? 0 : StartsOf(rig, zCall),
            ZCallEndings = zCall is null ? 0 : rig.Ends(zCall),
            Starts = rig.Starts(),
            Active = rig.Manager.ActiveSessions.Count(s => s.LinkedId == "L"),
        }.Should().BeEquivalentTo(new { ZPresent = true, ZCallHeld = true, ZCallStarts = 1, ZCallEndings = 1, Starts = 1, Active = 0 },
            "a leg that finds a late arrival's call is never stranded: its call is held and announced, and its own "
            + "hangup ends it once");
    }

    [Theory]
    [InlineData(nameof(HandlerStep.WithdrawalRollingBack))]
    [InlineData(nameof(HandlerStep.WithdrawalRolledBack))]
    [InlineData(nameof(HandlerStep.WithdrawalFinished))]
    public async Task OnChannelAdded_ShouldLeaveNoLinkedIdEntryForL_WhenTheReplacedEndedCallIsReleasedDuringTheWithdrawal(
        string stepName)
    {
        var point = Enum.Parse<HandlerStep>(stepName);
        // An ending stamps its completion with the wall clock, so the release walk's clock starts there.
        var clock = new UtcOnlyTimeProvider(DateTimeOffset.UtcNow);
        await using var rig = await EndingBaselineRig.CreateAsync(clock: clock);
        using var added = new NotificationGate();
        using var removed = new NotificationGate();
        rig.Run.Server.Channels.ChannelAdded += c => { if (c.UniqueId == "X") added.Hold(); };
        rig.Attach(); rig.Add("W");
        var ended = rig.Manager.GetByLinkedId("L")!;
        rig.Run.Server.Channels.ChannelRemoved += c => { if (c.UniqueId == "X") removed.Hold(); };
        var releases = 0;
        var heldAfterRelease = true;
        rig.Manager.StepHook = (step, _, id) =>
        {
            if (step != point || id != "X" || Interlocked.Exchange(ref releases, 1) != 0) return;
            // The release walk lets go of the ended call here, on the withdrawing thread, at this point of the rollback.
            clock.Advance(new SessionOptions().CompletedRetention + TimeSpan.FromMinutes(1));
            rig.Manager.EvictStaleCompleted();
            heldAfterRelease = rig.Manager.GetById(ended.SessionId) is not null;
        };
        var workers = new List<Task>();
        try
        {
            await NotificationGate.RunAsync([added, removed], workers, async () =>
            {
                workers.Add(Task.Run(() => rig.Add("X")));
                await added.Entered.Task.WaitAsync(EndingBaselineRig.Bound);
                workers.Add(Task.Run(() => rig.Hangup("X")));
                await removed.Entered.Task.WaitAsync(EndingBaselineRig.Bound);
                var hangup = Task.Run(() => rig.Hangup("W"));
                workers.Add(hangup);
                await hangup.WaitAsync(EndingBaselineRig.Bound);
                output.WriteLine($"{point}: the call ended, X's removal handled, its arrival held: " + Describe(rig, ended));
                added.Release();
                await workers[0].WaitAsync(EndingBaselineRig.Bound);
                output.WriteLine($"{point}: after the arrival returned: " + Describe(rig, ended));
            });
        }
        finally
        {
            rig.Manager.StepHook = null;
        }

        var entry = rig.Manager.GetByLinkedId(ServerId, "L");
        new
        {
            Releases = releases,
            HeldAfterRelease = heldAfterRelease,
            LinkedIdEntry = entry is null ? "none" : ReferenceEquals(entry, ended) ? "the released call" : "the arrival's call",
            IndexInvariant = Record.Exception(() => SessionIndexInvariant.Assert(rig.Manager))?.Message,
        }.Should().BeEquivalentTo(new { Releases = 1, HeldAfterRelease = false, LinkedIdEntry = "none", IndexInvariant = (string?)null },
            $"a withdrawal whose replaced call is let go of at {point} leaves L naming neither that call nor the withdrawn one");
    }

    [Fact]
    public async Task OnChannelAdded_ShouldNotJoinTheCall_WhenItsRemovalReachedAnAttachmentThatIsNoLongerActive()
    {
        await using var rig = await EndingBaselineRig.CreateAsync();
        var channels = rig.Run.Server.Channels;
        using var arrivals = new NotificationGate();
        using var removed = new NotificationGate();
        AsteriskChannel? x = null;
        // Before the engine: P's notification is held, and X is admitted from inside it, so X's arrival is raised only
        // after P's returns — with the subscribers of that moment — while X's removal, posted from another thread,
        // overtakes it once its turn wait runs out, with the subscribers of its own moment.
        channels.ChannelAdded += c =>
        {
            if (c.UniqueId != "P") return;
            rig.Add("X");
            x = channels.GetByUniqueId("X");
            arrivals.Hold();
        };
        channels.ChannelRemoved += c => { if (c.UniqueId == "X") removed.Hold(); };
        rig.Attach(); rig.Add("W"); rig.Add("Y");
        var call = rig.Manager.GetByLinkedId("L")!;
        var workers = new List<Task>();
        var recordedAfterStaleRemoval = true;
        var presentAfterArrival = false;
        var inProgressAfterArrival = false;
        await NotificationGate.RunAsync([arrivals, removed], workers, async () =>
        {
            workers.Add(Task.Run(() => rig.Add("P", "P")));
            await arrivals.Entered.Task.WaitAsync(EndingBaselineRig.Bound);
            workers.Add(Task.Run(() => rig.Hangup("X")));
            await removed.Entered.Task.WaitAsync(EndingBaselineRig.Bound);
            // The removal is being raised to the first attachment's subscribers; a new attachment replaces it.
            rig.Manager.DetachFromServer(ServerId, DetachedCalls.Keep);
            rig.Attach();
            removed.Release();
            await workers[1].WaitAsync(EndingBaselineRig.Bound);
            recordedAfterStaleRemoval = DepartureRecorded(call, x!);
            output.WriteLine("removal delivered to the replaced attachment: " + Describe(rig, call));
            arrivals.Release();
            await workers[0].WaitAsync(EndingBaselineRig.Bound);
            lock (call.SyncRoot)
                presentAfterArrival = call.Participants.Any(p => p.UniqueId == "X" && p.LeftAt is null);
            inProgressAfterArrival = rig.Manager.ActiveSessions.Contains(call);
            output.WriteLine("X's arrival raised to the new attachment: " + Describe(rig, call));
            rig.Hangup("W");
            rig.Hangup("Y");
            output.WriteLine("after W and Y hung up: " + Describe(rig, call));
        });

        new
        {
            RecordedAfterStaleRemoval = recordedAfterStaleRemoval,
            PresentAfterArrival = presentAfterArrival,
            InProgressAfterArrival = inProgressAfterArrival,
            Starts = rig.Starts(),
            Endings = rig.Ends(call),
        }.Should().BeEquivalentTo(new
        {
            RecordedAfterStaleRemoval = false,
            PresentAfterArrival = false,
            InProgressAfterArrival = true,
            Starts = 1,
            Endings = 1,
        }, "a removal the engine handled refuses the late join even when that removal's own decision recorded nothing");
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + EndingBaselineRig.Bound;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("the condition did not hold within the bound");
            await Task.Delay(1);
        }
    }

    private static int StartsOf(EndingBaselineRig rig, CallSession call) =>
        rig.Events.OfType<CallStartedEvent>().Count(e => e.SessionId == call.SessionId);

    private static bool DepartureRecorded(CallSession call, AsteriskChannel channel)
    {
        lock (call.SyncRoot)
            return call.HasRecordedDeparture(channel.UniqueId, channel.AdmissionMark);
    }

    private static string Describe(EndingBaselineRig rig, CallSession? call)
    {
        if (call is null) return "no call";
        lock (call.SyncRoot)
        {
            return $"call={call.SessionId}/{call.State}; held={ReferenceEquals(rig.Manager.GetById(call.SessionId), call)}; "
                + $"participants=[{string.Join(',', call.Participants.Select(p => p.UniqueId + (p.LeftAt is null ? "" : "(left)")))}]; "
                + $"starts={StartsOf(rig, call)}; endings={rig.Ends(call)}; "
                + $"linkedL={rig.Manager.GetByLinkedId(ServerId, "L")?.SessionId ?? "none"}";
        }
    }
}
