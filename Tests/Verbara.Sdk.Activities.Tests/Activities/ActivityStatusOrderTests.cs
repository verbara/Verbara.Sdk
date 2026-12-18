using System.Collections.Concurrent;
using System.Reactive.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using NSubstitute;
using Verbara.Sdk;
using Verbara.Sdk.Activities.Activities;
using Verbara.Sdk.Tests.Shared.Threading;

namespace Verbara.Sdk.Activities.Tests.Activities;

/// <summary>
/// The order of an activity's statuses when a request to stop meets another status on its way to the observers: the
/// requested <see cref="ActivityStatus.Cancelled"/> comes after it, nothing comes after <c>Cancelled</c>, and the start
/// returns behind it.
/// </summary>
/// <remarks>
/// Every case runs once per base class, because each carries its own start, cancellation and disposal. Where an order
/// between two threads matters it is fixed by construction: an observer or a cancellation callback holds one of them.
/// </remarks>
public sealed class ActivityStatusOrderTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a test looks for a start that returns too early. A correct start uses it up, and nothing that passes
    /// depends on it.
    /// </summary>
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(250);

    private static readonly string[] Bases = [nameof(ActivityBase), nameof(AmiActivityBase), nameof(AriActivityBase)];

    private static readonly bool[] Either = [false, true];

    /// <summary>The three requests to stop: <c>CancelAsync</c>, a disposal, and the token passed to the start.</summary>
    private static readonly string[] Stops = [nameof(IActivity.CancelAsync), nameof(IAsyncDisposable.DisposeAsync), "token"];

    public static TheoryData<string> ActivityBases => new(Bases);

    public static TheoryData<string, bool> BasesAndExits => new MatrixTheoryData<string, bool>(Bases, Either);

    public static TheoryData<string, bool> BasesAndCallers => new MatrixTheoryData<string, bool>(Bases, Either);

    public static TheoryData<string, string> BasesAndStops => new MatrixTheoryData<string, string>(Bases, Stops);

    public static TheoryData<string, ActivityStatus, bool> StartStatuses => new(
        from activityBase in Bases
        from status in new[] { ActivityStatus.Starting, ActivityStatus.InProgress }
        from sameThread in Either
        select (activityBase, status, sameThread));

    /// <summary>A derived activity reports its own failure while it unwinds, after <c>CancelAsync</c> has returned.</summary>
    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task SetStatus_ShouldChangeNothing_WhenTheActivityEndedCancelled(string activityBase)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var activity = OwnStatusActivity.Create(activityBase, async (own, _) =>
        {
            await cancelled.Task;
            own.Write(ActivityStatus.Failed);
            throw new IOException("the far end went away");
        });
        var seen = new ConcurrentQueue<ActivityStatus>();
        using var subscription = activity.StatusChanges.Subscribe(seen.Enqueue);
        var start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();

        await activity.CancelAsync(TestContext.Current.CancellationToken);
        cancelled.SetResult();
        await start.WaitAsync(Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        activity.Status.Should().Be(ActivityStatus.Cancelled, "the requested ending is the last status");
        seen.Should().Equal(
            [ActivityStatus.Pending, ActivityStatus.Starting, ActivityStatus.InProgress, ActivityStatus.Cancelled],
            "no status follows Cancelled, a derived activity's own included");
    }

    /// <summary>Only <c>Cancelled</c> is final for a derived activity: one that goes on reporting after its start completed still can.</summary>
    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task SetStatus_ShouldAnnounceTheStatus_WhenTheActivityEndedCompleted(string activityBase)
    {
        IOwnStatus? own = null;
        await using var activity = OwnStatusActivity.Create(activityBase, (self, _) =>
        {
            own = self;
            return ValueTask.CompletedTask;
        });
        var seen = new ConcurrentQueue<ActivityStatus>();
        using var subscription = activity.StatusChanges.Subscribe(seen.Enqueue);
        await activity.StartAsync(TestContext.Current.CancellationToken);

        own!.Write(ActivityStatus.InProgress);
        await activity.CancelAsync(TestContext.Current.CancellationToken);

        seen.Should().Equal(
            ActivityStatus.Pending, ActivityStatus.Starting, ActivityStatus.InProgress, ActivityStatus.Completed,
            ActivityStatus.InProgress, ActivityStatus.Cancelled);
    }

    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task StartAsync_ShouldAnnounceNoCompleted_WhenTheExecutionWroteItsOwnEndingAndReturns(string activityBase)
    {
        await using var activity = OwnStatusActivity.Create(activityBase, (own, _) =>
        {
            own.Write(ActivityStatus.Failed);
            return ValueTask.CompletedTask;
        });
        var seen = new ConcurrentQueue<ActivityStatus>();
        using var subscription = activity.StatusChanges.Subscribe(seen.Enqueue);

        await activity.StartAsync(TestContext.Current.CancellationToken);

        seen.Should().Equal(ActivityStatus.Pending, ActivityStatus.Starting, ActivityStatus.InProgress, ActivityStatus.Failed);
    }

    /// <summary>An observer that cancels the activity from inside a status finds it cancelled when that call returns.</summary>
    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task CancelAsync_ShouldLeaveTheActivityCancelled_WhenAnObserverCallsItFromInsideAStatus(string activityBase)
    {
        await using var activity = OwnStatusActivity.Create(activityBase, async (_, token) => await new TaskCompletionSource().Task.WaitAsync(token));
        ActivityStatus? afterCancelling = null;
        using var subscription = activity.StatusChanges.Subscribe(status =>
        {
            if (status != ActivityStatus.InProgress)
                return;

            activity.CancelAsync().AsTask().GetAwaiter().GetResult();
            afterCancelling = activity.Status;
        });

        await activity.StartAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);

        afterCancelling.Should().Be(ActivityStatus.Cancelled);
    }

    /// <summary>
    /// An observer holds <c>Starting</c> or <c>InProgress</c> while the activity is disposed, by another thread or by
    /// itself. A second observer, which has not received that status yet, must not see the ending before it.
    /// </summary>
    [Theory]
    [MemberData(nameof(StartStatuses))]
    public async Task DisposeAsync_ShouldAnnounceCancelledAfterTheStatus_WhenAStartStatusIsBeingAnnounced(
        string activityBase, ActivityStatus status, bool sameThread)
    {
        var executed = false;
        var activity = OwnStatusActivity.Create(activityBase, (_, _) =>
        {
            executed = true;
            return ValueTask.CompletedTask;
        });
        var disposedInTime = false;
        using var holding = activity.StatusChanges.Subscribe(s =>
        {
            if (s != status)
                return;

            var disposal = sameThread ? activity.DisposeAsync().AsTask() : Task.Run(() => activity.DisposeAsync().AsTask());
            disposedInTime = ((IAsyncResult)disposal).AsyncWaitHandle.WaitOne(Bound / 2);
        });
        var seen = new ConcurrentQueue<string>();
        using var subscription = activity.StatusChanges.Subscribe(s => seen.Enqueue(s.ToString()), () => seen.Enqueue("completion"));

        var start = Task.Run(() => activity.StartAsync().AsTask(), TestContext.Current.CancellationToken);
        var starting = await Record.ExceptionAsync(() => start.WaitAsync(Bound, TestContext.Current.CancellationToken));

        string[] before = status == ActivityStatus.Starting ? ["Pending", "Starting"] : ["Pending", "Starting", "InProgress"];
        using var scope = new AssertionScope();
        starting.Should().BeNull("a disposal is a request to stop, so the start returns without throwing");
        disposedInTime.Should().BeTrue("a disposal does not wait for an observer");
        seen.Should().Equal([.. before, "Cancelled", "completion"], "the ending follows the status that was on its way");
        executed.Should().BeFalse("an activity disposed before it executed never executes");
    }

    /// <summary>The disposal's <c>Cancelled</c> is still on its way to a slow observer when the start has nothing left to do.</summary>
    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task StartAsync_ShouldReturnAfterCancelledIsAnnounced_WhenTheActivityIsDisposedDuringStarting(string activityBase)
    {
        using var starting = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var activity = OwnStatusActivity.Create(activityBase, (_, _) => ValueTask.CompletedTask);
        Task? start = null;
        bool? returnedFirst = null;
        using var subscription = activity.StatusChanges.Subscribe(status =>
        {
            if (status == ActivityStatus.Starting)
            {
                starting.Set();
                goOn.Wait(Bound);
            }

            if (status == ActivityStatus.Cancelled)
            {
                goOn.Set();
                returnedFirst = ((IAsyncResult)Volatile.Read(ref start)!).AsyncWaitHandle.WaitOne(Window);
            }
        });
        Volatile.Write(ref start, Task.Run(() => activity.StartAsync().AsTask(), TestContext.Current.CancellationToken));
        starting.Wait(Bound, TestContext.Current.CancellationToken).Should().BeTrue();

        await Task.Run(() => activity.DisposeAsync().AsTask(), TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        goOn.Set();
        await start!.WaitAsync(Bound, TestContext.Current.CancellationToken);

        returnedFirst.Should().BeFalse("the ending is announced before the start returns");
    }

    /// <summary>
    /// The execution returns or fails while nobody is disposing, and a disposal takes the ending in the instant before the
    /// start can announce its own. <c>CancelAsync</c>, held inside its cancellation, keeps the start at that point.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndExits))]
    public async Task StartAsync_ShouldReturnAfterCancelledIsAnnounced_WhenADisposalTakesTheEnding(string activityBase, bool throws)
    {
        using var cancelling = new ManualResetEventSlim();
        using var releaseCancellation = new ManualResetEventSlim();
        var parked = new TaskCompletionSource();
        var activity = OwnStatusActivity.Create(activityBase, async (self, token) =>
        {
            // Not disposed by the execution: that would wait for the callback.
            _ = token.Register(() =>
            {
                cancelling.Set();
                releaseCancellation.Wait(Bound);
            });
            await parked.Task;
        });
        bool? returnedFirst = null;
        Task? start = null;
        using var subscription = activity.StatusChanges.Subscribe(status =>
        {
            if (status != ActivityStatus.Cancelled)
                return;

            releaseCancellation.Set();
            returnedFirst = ((IAsyncResult)start!).AsyncWaitHandle.WaitOne(Window);
        });
        start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();
        var cancel = Task.Run(() => activity.CancelAsync().AsTask(), TestContext.Current.CancellationToken);
        cancelling.Wait(Bound, TestContext.Current.CancellationToken).Should().BeTrue();

        // The execution ends on a thread of its own, which the activity's lock then blocks.
        var ending = TestThread.Start(() =>
        {
            if (throws)
                parked.SetException(new IOException("the far end went away"));
            else
                parked.SetResult();
        }, "Ending thread");
        // fence-allow: GUARD-TIMEOUT — ends on the state of the thread; the bound is for a defect
        SpinWait.SpinUntil(() => ending.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Bound)
            .Should().BeTrue("the start waits for the lock that CancelAsync holds");
        await Task.Run(() => activity.DisposeAsync().AsTask(), TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        await start.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await Record.ExceptionAsync(() => cancel.WaitAsync(Bound, TestContext.Current.CancellationToken));
        ending.Join(Bound).Should().BeTrue();

        returnedFirst.Should().BeFalse("the ending is announced before the start returns");
    }

    /// <summary>
    /// <c>CancelAsync</c> is announcing <c>Cancelled</c>, held by an observer, when the execution unwinds inside a disposal
    /// on another thread. The disposal has nothing to wait for; the start does.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndExits))]
    public async Task DisposeAsync_ShouldReturn_WhenTheExecutionEndsInsideItAndCancelAsyncIsAnnouncing(string activityBase, bool throws)
    {
        using var disposing = new ManualResetEventSlim();
        using var announcing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var activity = OwnStatusActivity.Create(activityBase, async (self, token) =>
        {
            var parked = new TaskCompletionSource();
            _ = token.Register(() =>
            {
                disposing.Set();
                announcing.Wait(Bound);
                if (throws)
                    parked.SetCanceled(token);
                else
                    parked.SetResult();
            });
            await parked.Task;
        });
        using var holding = activity.StatusChanges.Subscribe(status =>
        {
            if (status != ActivityStatus.Cancelled)
                return;

            announcing.Set();
            release.Wait(Bound);
        });
        var seen = new ConcurrentQueue<string>();
        using var subscription = activity.StatusChanges.Subscribe(s => seen.Enqueue(s.ToString()), () => seen.Enqueue("completion"));
        var start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();

        var disposal = Task.Run(() => activity.DisposeAsync().AsTask(), TestContext.Current.CancellationToken);
        disposing.Wait(Bound, TestContext.Current.CancellationToken).Should().BeTrue();
        var cancel = Task.Run(() => activity.CancelAsync().AsTask(), TestContext.Current.CancellationToken);
        var returned = await Record.ExceptionAsync(() => disposal.WaitAsync(Bound / 2, TestContext.Current.CancellationToken));
        var startedReturned = start.IsCompleted;
        release.Set();
        await Task.WhenAll(start, cancel, disposal).WaitAsync(Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        returned.Should().BeNull("a disposal does not wait for an observer");
        startedReturned.Should().BeFalse("the ending is still being announced");
        seen.Should().Equal("Pending", "Starting", "InProgress", "Cancelled", "completion");
    }

    /// <summary>
    /// The execution reports its own failure because of the disposal, on another thread and before the disposal announces
    /// anything. The activity was running when the stop was requested, so the request is how it ends.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndExits))]
    public async Task DisposeAsync_ShouldEndTheActivityCancelled_WhenTheExecutionWritesItsOwnStatusDuringIt(string activityBase, bool throws)
    {
        using var written = new ManualResetEventSlim();
        var activity = OwnStatusActivity.Create(activityBase, async (own, token) =>
        {
            var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = token.Register(() =>
            {
                parked.SetResult();
                written.Wait(Bound);
            });
            await parked.Task;
            own.Write(ActivityStatus.Failed);
            written.Set();
            if (throws)
                throw new IOException("the far end went away");
        });
        var seen = new ConcurrentQueue<string>();
        using var subscription = activity.StatusChanges.Subscribe(s => seen.Enqueue(s.ToString()), () => seen.Enqueue("completion"));
        var start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();

        await Task.Run(() => activity.DisposeAsync().AsTask(), TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        await start.WaitAsync(Bound, TestContext.Current.CancellationToken);

        seen.Should().Equal("Pending", "Starting", "InProgress", "Failed", "Cancelled", "completion");
    }

    /// <summary>
    /// The execution had reported its own failure before the disposal, so the activity was no longer running: that ending
    /// stays, also when the execution unwinds inside the disposal.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndExits))]
    public async Task DisposeAsync_ShouldLeaveTheEnding_WhenTheExecutionWroteItBefore(string activityBase, bool throws)
    {
        IOwnStatus? self = null;
        var activity = OwnStatusActivity.Create(activityBase, async (own, token) =>
        {
            self = own;
            own.Write(ActivityStatus.Failed);
            var parked = new TaskCompletionSource();
            _ = token.Register(() =>
            {
                if (throws)
                    parked.SetCanceled(token);
                else
                    parked.SetResult();
            });
            await parked.Task;
        });
        var seen = new ConcurrentQueue<string>();
        using var subscription = activity.StatusChanges.Subscribe(s => seen.Enqueue(s.ToString()), () => seen.Enqueue("completion"));
        var start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();

        await activity.DisposeAsync();
        await start.WaitAsync(Bound, TestContext.Current.CancellationToken);

        var late = () => self!.Write(ActivityStatus.InProgress);

        using var scope = new AssertionScope();
        late.Should().NotThrow("a status of a disposed activity reaches nobody");
        seen.Should().Equal("Pending", "Starting", "InProgress", "Failed", "completion");
    }

    /// <summary>
    /// A derived activity's own status is on its way to the observers when another thread stops the activity. The ending
    /// waits its turn, and neither call waits for the observer.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndExits))]
    public async Task Stop_ShouldAnnounceCancelledAfterTheStatus_WhenAnOwnStatusIsBeingAnnounced(string activityBase, bool dispose)
    {
        var stopping = false;
        var activity = OwnStatusActivity.Create(activityBase, async (own, token) =>
        {
            await Task.Yield();
            Volatile.Write(ref stopping, true);
            own.Write(ActivityStatus.InProgress);
            token.ThrowIfCancellationRequested();
        });
        var stoppedInTime = false;
        using var holding = activity.StatusChanges.Subscribe(_ =>
        {
            if (!Volatile.Read(ref stopping))
                return;

            Volatile.Write(ref stopping, false);
            var stop = Task.Run(() => dispose ? activity.DisposeAsync().AsTask() : activity.CancelAsync().AsTask());
            stoppedInTime = ((IAsyncResult)stop).AsyncWaitHandle.WaitOne(Bound / 2);
        });
        var seen = new ConcurrentQueue<ActivityStatus>();
        using var subscription = activity.StatusChanges.Subscribe(seen.Enqueue);

        var start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();
        await start.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await activity.DisposeAsync();

        using var scope = new AssertionScope();
        stoppedInTime.Should().BeTrue("a stop does not wait for an observer");
        seen.Should().Equal(
            ActivityStatus.Pending, ActivityStatus.Starting, ActivityStatus.InProgress, ActivityStatus.InProgress, ActivityStatus.Cancelled);
    }

    /// <summary>
    /// <c>CancelAsync</c> leaves its <c>Cancelled</c> to the thread that is announcing a status of the derived activity's own.
    /// What has not been announced yet is decided all the same, so the activity reads <c>Cancelled</c> from then on, also when
    /// an observer makes that call from inside another status.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndCallers))]
    public async Task CancelAsync_ShouldLeaveTheActivityCancelled_WhenAnotherThreadIsAnnouncingAStatus(string activityBase, bool insideAnObserver)
    {
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var activity = OwnStatusActivity.Create(activityBase, async (_, token) => await new TaskCompletionSource().Task.WaitAsync(token));
        var own = (IOwnStatus)activity;
        var start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();
        ActivityStatus? whileCancelling = null;
        ActivityStatus? afterCancelling = null;
        if (activity is AriWork ari)
            ari.Cancelling = () => whileCancelling = activity.Status;

        void Cancel()
        {
            activity.CancelAsync().AsTask().GetAwaiter().GetResult();
            afterCancelling = activity.Status;
        }

        var announced = 0;
        using var subscription = activity.StatusChanges.Skip(1).Subscribe(_ =>
        {
            switch (Interlocked.Increment(ref announced))
            {
                case 1:
                    held.Set();
                    release.Wait(Bound);
                    break;
                case 2 when insideAnObserver:
                    Cancel();
                    break;
            }
        });
        var seen = new ConcurrentQueue<ActivityStatus>();
        using var recording = activity.StatusChanges.Subscribe(seen.Enqueue);

        var announcing = Task.Run(() => own.Write(ActivityStatus.InProgress), TestContext.Current.CancellationToken);
        held.Wait(Bound, TestContext.Current.CancellationToken).Should().BeTrue();
        var cancelling = Task.Run(() =>
        {
            if (insideAnObserver)
                own.Write(ActivityStatus.InProgress);
            else
                Cancel();
        }, TestContext.Current.CancellationToken);
        var returned = await Record.ExceptionAsync(() => cancelling.WaitAsync(Bound / 2, TestContext.Current.CancellationToken));
        release.Set();
        await Task.WhenAll(announcing, cancelling, start).WaitAsync(Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        returned.Should().BeNull("CancelAsync does not wait for an observer on another thread");
        if (activity is AriWork)
            whileCancelling.Should().Be(ActivityStatus.Cancelled, "the cancellation work runs on a cancelled activity");

        afterCancelling.Should().Be(ActivityStatus.Cancelled, "the activity is cancelled when the call returns");
        seen.Should().EndWith(ActivityStatus.Cancelled).And.ContainSingle(status => status == ActivityStatus.Cancelled);
    }

    /// <summary>
    /// <c>CancelAsync</c> is still cancelling, the execution has answered with a failure of its own, and a disposal comes
    /// before <c>Cancelled</c> is announced. The activity was running when it was asked to stop, so that is how it ends.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndExits))]
    public async Task CancelAsync_ShouldEndTheActivityCancelled_WhenADisposalComesBeforeItsAnnouncement(string activityBase, bool throws)
    {
        using var release = new ManualResetEventSlim();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activity = OwnStatusActivity.Create(activityBase, async (own, token) =>
        {
            var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = token.Register(() =>
            {
                parked.SetResult();
                release.Wait(Bound);
            });
            await parked.Task;
            own.Write(ActivityStatus.Failed);
            written.SetResult();
            if (throws)
                throw new IOException("the far end went away");
        });
        var seen = new ConcurrentQueue<string>();
        using var subscription = activity.StatusChanges.Subscribe(s => seen.Enqueue(s.ToString()), () => seen.Enqueue("completion"));
        var start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();

        var cancel = Task.Run(() => activity.CancelAsync().AsTask(), TestContext.Current.CancellationToken);
        await written.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await Task.Run(() => activity.DisposeAsync().AsTask(), TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        release.Set();
        await Task.WhenAll(start, cancel).WaitAsync(Bound, TestContext.Current.CancellationToken);

        seen.Should().Equal("Pending", "Starting", "InProgress", "Failed", "Cancelled", "completion");
    }

    /// <summary>
    /// An activity that ended <c>Completed</c> and was set back to <c>Pending</c> runs again. Neither that ending nor a
    /// <c>Cancelled</c> the derived activity wrote itself counts as the ending of the second run, whose <c>Cancelled</c> waits
    /// behind a status an observer is handling.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndExits))]
    public async Task StartAsync_ShouldReturnAfterCancelledIsAnnounced_WhenTheActivityRunsASecondTime(string activityBase, bool dispose)
    {
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var secondRun = false;
        await using var activity = OwnStatusActivity.Create(activityBase, async (_, token) =>
        {
            if (!secondRun)
                return;

            var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = token.Register(() => parked.SetResult());
            await parked.Task;
        });
        var own = (IOwnStatus)activity;
        await activity.StartAsync(TestContext.Current.CancellationToken);
        own.Write(ActivityStatus.Cancelled);
        own.Write(ActivityStatus.Pending);
        secondRun = true;
        var start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();
        bool? returnedFirst = null;
        using var subscription = activity.StatusChanges.Skip(1).Subscribe(status =>
        {
            if (status == ActivityStatus.Cancelled)
            {
                returnedFirst = ((IAsyncResult)start).AsyncWaitHandle.WaitOne(Window);
                return;
            }

            held.Set();
            release.Wait(Bound);
        });

        var announcing = Task.Run(() => own.Write(ActivityStatus.InProgress), TestContext.Current.CancellationToken);
        held.Wait(Bound, TestContext.Current.CancellationToken).Should().BeTrue();
        await Task.Run(() => dispose ? activity.DisposeAsync().AsTask() : activity.CancelAsync().AsTask(), TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        release.Set();
        await Task.WhenAll(announcing, start).WaitAsync(Bound, TestContext.Current.CancellationToken);

        returnedFirst.Should().BeFalse("the ending is announced before the start returns");
    }

    /// <summary>The caller's token reaches only the execution: one that returns normally all the same has done its work.</summary>
    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task StartAsync_ShouldEndCompleted_WhenTheExecutionReturnsNormallyAfterTheCallersTokenIsCancelled(string activityBase)
    {
        using var caller = new CancellationTokenSource();
        await using var activity = OwnStatusActivity.Create(activityBase, (_, _) =>
        {
            CancelInline(caller);
            return ValueTask.CompletedTask;
        });

        await activity.StartAsync(caller.Token);

        activity.Status.Should().Be(ActivityStatus.Completed);
    }

    /// <summary>
    /// An observer that awaits the start from inside a status the derived activity wrote itself, while another observer is
    /// still handling that status and another thread stops the activity. The start returns once <c>Cancelled</c> is
    /// announced, so the await resumes after the other observer has received it.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndStops))]
    public async Task StartAsync_ShouldReturnAfterCancelled_WhenAnObserverAwaitsItInsideAnOwnStatus(string activityBase, string stop)
    {
        using var caller = new CancellationTokenSource();
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var activity = OwnStatusActivity.Create(activityBase, async (_, token) => await new TaskCompletionSource().Task.WaitAsync(token));
        var own = (IOwnStatus)activity;
        var start = activity.StartAsync(caller.Token).AsTask();
        var seen = new ConcurrentQueue<ActivityStatus>();
        Task<bool>? awaited = null;

        async Task<bool> AwaitStart()
        {
            await start;
            return seen.Contains(ActivityStatus.Cancelled);
        }

        using var awaiting = activity.StatusChanges.Skip(1).Subscribe(_ => awaited ??= AwaitStart());
        using var holding = activity.StatusChanges.Skip(1).Subscribe(status =>
        {
            seen.Enqueue(status);
            if (held.IsSet)
                return;

            held.Set();
            release.Wait(Bound);
        });

        var announcing = Task.Run(() => own.Write(ActivityStatus.InProgress), TestContext.Current.CancellationToken);
        try
        {
            held.Wait(Bound, TestContext.Current.CancellationToken).Should().BeTrue();
            await Stop(activity, stop, caller).WaitAsync(Bound / 2, TestContext.Current.CancellationToken);
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(announcing, start).WaitAsync(Bound, TestContext.Current.CancellationToken);

        awaited.Should().NotBeNull("the observer received the status");
        var cancelledFirst = await awaited!.WaitAsync(Bound, TestContext.Current.CancellationToken);
        using var scope = new AssertionScope();
        cancelledFirst.Should().BeTrue("the start returns after Cancelled is announced");
        seen.Should().Equal(ActivityStatus.InProgress, ActivityStatus.Cancelled);
    }

    /// <summary>
    /// An observer that blocks on the start from inside a status the derived activity wrote itself, when another thread stops
    /// the activity. <c>Cancelled</c> follows that status and the start follows <c>Cancelled</c>, so while the observer blocks
    /// neither comes: it waits for good unless its wait is bounded, as here. Once it returns, both do.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndStops))]
    public async Task StartAsync_ShouldReturnOnceTheObserverReturns_WhenThatObserverBlockedOnItInsideAnOwnStatus(string activityBase, string stop)
    {
        using var caller = new CancellationTokenSource();
        using var held = new ManualResetEventSlim();
        using var stopped = new ManualResetEventSlim();
        await using var activity = OwnStatusActivity.Create(activityBase, async (_, token) => await new TaskCompletionSource().Task.WaitAsync(token));
        var own = (IOwnStatus)activity;
        var start = activity.StartAsync(caller.Token).AsTask();
        var seen = new ConcurrentQueue<ActivityStatus>();
        bool? returnedWhileBlocked = null;
        bool? cancelledWhileBlocked = null;
        using var blocking = activity.StatusChanges.Skip(1).Subscribe(_ =>
        {
            if (held.IsSet)
                return;

            held.Set();
            stopped.Wait(Bound);
            returnedWhileBlocked = ((IAsyncResult)start).AsyncWaitHandle.WaitOne(Window);
            cancelledWhileBlocked = seen.Contains(ActivityStatus.Cancelled);
        });
        using var recording = activity.StatusChanges.Subscribe(seen.Enqueue);

        var announcing = Task.Run(() => own.Write(ActivityStatus.InProgress), TestContext.Current.CancellationToken);
        try
        {
            held.Wait(Bound, TestContext.Current.CancellationToken).Should().BeTrue();
            await Stop(activity, stop, caller).WaitAsync(Bound / 2, TestContext.Current.CancellationToken);
        }
        finally
        {
            stopped.Set();
        }

        await Task.WhenAll(announcing, start).WaitAsync(Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        returnedWhileBlocked.Should().BeFalse("the start returns after Cancelled, which waits for the observer");
        cancelledWhileBlocked.Should().BeFalse("Cancelled follows the status the observer is handling");
        seen.Should().Equal(ActivityStatus.InProgress, ActivityStatus.InProgress, ActivityStatus.Cancelled);
    }

    /// <summary>Stops the activity from another thread, the way the test names it.</summary>
    private static Task Stop(IActivity activity, string stop, CancellationTokenSource caller) => stop switch
    {
        nameof(IActivity.CancelAsync) => Task.Run(() => activity.CancelAsync().AsTask()),
        nameof(IAsyncDisposable.DisposeAsync) => Task.Run(() => activity.DisposeAsync().AsTask()),
        _ => Task.Run(() => CancelInline(caller)),
    };

    private static void CancelInline(CancellationTokenSource source) => source.Cancel();
}

/// <summary>Lets a test's execution write a status of its own, as a derived activity can.</summary>
file interface IOwnStatus
{
    void Write(ActivityStatus status);
}

/// <summary>One activity per base class, each running the body the test hands it.</summary>
file static class OwnStatusActivity
{
    public static IActivity Create(string activityBase, Func<IOwnStatus, CancellationToken, ValueTask> execute) => activityBase switch
    {
        nameof(ActivityBase) => new AgiWork(execute),
        nameof(AmiActivityBase) => new AmiWork(execute),
        nameof(AriActivityBase) => new AriWork(execute),
        _ => throw new ArgumentOutOfRangeException(nameof(activityBase), activityBase, "no such activity base"),
    };
}

file sealed class AgiWork(Func<IOwnStatus, CancellationToken, ValueTask> execute) : ActivityBase(Substitute.For<IAgiChannel>()), IOwnStatus
{
    public void Write(ActivityStatus status) => SetStatus(status);

    protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => execute(this, cancellationToken);
}

file sealed class AmiWork(Func<IOwnStatus, CancellationToken, ValueTask> execute) : AmiActivityBase(Substitute.For<IAmiConnection>()), IOwnStatus
{
    public void Write(ActivityStatus status) => SetStatus(status);

    protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => execute(this, cancellationToken);
}

file sealed class AriWork(Func<IOwnStatus, CancellationToken, ValueTask> execute) : AriActivityBase(Substitute.For<IAriClient>()), IOwnStatus
{
    /// <summary>The activity's cancellation work, which only this base lets a derived activity add.</summary>
    public Action? Cancelling { get; set; }

    public void Write(ActivityStatus status) => SetStatus(status);

    protected override ValueTask OnCancellingAsync(CancellationToken cancellationToken)
    {
        Cancelling?.Invoke();
        return ValueTask.CompletedTask;
    }

    protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => execute(this, cancellationToken);
}
