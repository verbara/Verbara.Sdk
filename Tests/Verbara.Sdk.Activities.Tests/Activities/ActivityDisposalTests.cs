using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Verbara.Sdk;
using Verbara.Sdk.Activities.Activities;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Tests.Shared.Sockets;
using Verbara.Sdk.Tests.Shared.Threading;

#pragma warning disable CA2012 // NSubstitute setup requires evaluating the ValueTask

namespace Verbara.Sdk.Activities.Tests.Activities;

/// <summary>
/// An activity can be disposed more than once, and by two callers at the same moment: the first disposal stops it and
/// completes its statuses, and every other one throws nothing and announces nothing.
/// </summary>
/// <remarks>
/// One case per base class, because <see cref="ActivityBase"/>, <see cref="AmiActivityBase"/> and
/// <see cref="AriActivityBase"/> each carry their own disposal, and one for <see cref="ExternalMediaActivity"/>, the only
/// shipped activity that adds work to it.
/// </remarks>
public sealed class ActivityDisposalTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static readonly string[] Bases = [nameof(ActivityBase), nameof(AmiActivityBase), nameof(AriActivityBase)];

    private static readonly bool[] OnTheContext = [false, true];

    public static TheoryData<string> ActivityBases => new(Bases);

    public static TheoryData<string, ActivityStatus> BasesAndStates => new MatrixTheoryData<string, ActivityStatus>(
        Bases, [ActivityStatus.Pending, ActivityStatus.InProgress, ActivityStatus.Completed, ActivityStatus.Cancelled]);

    [Theory]
    [MemberData(nameof(BasesAndStates))]
    public async Task DisposeAsync_ShouldDoNothing_WhenTheActivityIsAlreadyDisposed(string activityBase, ActivityStatus state)
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activity = Create(activityBase, async token =>
        {
            running.TrySetResult();
            if (state != ActivityStatus.Completed)
                await new TaskCompletionSource().Task.WaitAsync(token);
        });
        var completions = 0;
        using var subscription = activity.StatusChanges.Subscribe(_ => { }, () => Interlocked.Increment(ref completions));
        var start = Task.CompletedTask;
        if (state != ActivityStatus.Pending)
        {
            start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();
            await running.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        }

        if (state == ActivityStatus.Cancelled)
            await activity.CancelAsync(TestContext.Current.CancellationToken);
        activity.Status.Should().Be(state, "the activity is disposed in the state the case names");
        await activity.DisposeAsync();

        var again = await Record.ExceptionAsync(() => activity.DisposeAsync().AsTask());

        using var scope = new AssertionScope();
        again.Should().BeNull("an activity already disposed has nothing left to dispose");
        Volatile.Read(ref completions).Should().Be(1, "the statuses complete once");
        await start.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The overlap is fixed by construction: the first disposal is held inside its cancellation, by a callback the
    /// execution registered, until the second one has returned.
    /// </summary>
    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task DisposeAsync_ShouldDisposeOnce_WhenTwoDisposalsOverlap(string activityBase)
    {
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var activity = Create(activityBase, async token =>
        {
            var parked = new TaskCompletionSource();
            await using var registration = token.Register(() =>
            {
                cancelling.TrySetResult();
                release.Wait(Bound);
                parked.TrySetCanceled(token);
            });
            await parked.Task;
        });
        var completions = 0;
        using var subscription = activity.StatusChanges.Subscribe(_ => { }, () => Interlocked.Increment(ref completions));
        var start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();

        var first = Task.Run(() => activity.DisposeAsync().AsTask(), TestContext.Current.CancellationToken);
        await cancelling.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var second = await Record.ExceptionAsync(() => activity.DisposeAsync().AsTask());
        var completionsBeforeTheFirstEnded = Volatile.Read(ref completions);
        release.Set();
        var held = await Record.ExceptionAsync(() => first.WaitAsync(Bound, TestContext.Current.CancellationToken));

        using var scope = new AssertionScope();
        second.Should().BeNull("the disposal under way does the work");
        held.Should().BeNull("another disposal takes nothing away from the one under way");
        completionsBeforeTheFirstEnded.Should().Be(0, "the statuses complete after the execution was told to stop");
        Volatile.Read(ref completions).Should().Be(1, "the statuses complete once");
        await start.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task DisposeAsync_ShouldDoNothing_WhenAnObserverCallsItOnTheCompletion(string activityBase)
    {
        var activity = Create(activityBase, _ => ValueTask.CompletedTask);
        Task<Exception?>? nested = null;
        var completions = 0;
        using var subscription = activity.StatusChanges.Subscribe(_ => { }, () =>
        {
            completions++;
            nested = Record.ExceptionAsync(() => activity.DisposeAsync().AsTask()).AsTask();
        });
        await activity.StartAsync(TestContext.Current.CancellationToken);

        await activity.DisposeAsync();

        using var scope = new AssertionScope();
        completions.Should().Be(1, "the statuses complete once");
        nested.Should().NotBeNull("the observer disposed the activity too");
        (await nested!).Should().BeNull("the disposal that announced the completion is the one that does the work");
    }

    /// <summary>
    /// The first disposal is the only one that works, so what a cancellation callback throws out of it must not leave the
    /// rest undone.
    /// </summary>
    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task DisposeAsync_ShouldCompleteTheStatuses_WhenACancellationCallbackThrows(string activityBase)
    {
        var activity = Create(activityBase, token =>
        {
            _ = token.Register(() => throw new IOException("the callback failed"));
            return ValueTask.CompletedTask;
        });
        var completions = 0;
        using var subscription = activity.StatusChanges.Subscribe(_ => { }, () => completions++);
        await activity.StartAsync(TestContext.Current.CancellationToken);

        var disposing = () => activity.DisposeAsync().AsTask();

        using var scope = new AssertionScope();
        (await disposing.Should().ThrowAsync<AggregateException>("the callback's failure reaches whoever disposed"))
            .WithInnerException<IOException>();
        completions.Should().Be(1, "the disposal goes on to the end");
        await disposing.Should().NotThrowAsync("nothing is left to dispose");
        completions.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalMediaDisposeAsync_ShouldDisposeOnce_WhenItIsCalledTwice(bool overlapping)
    {
        var (server, port) = await LoopbackServerBind.StartAsync(
            p => new AudioSocketServer(
                new AudioServerOptions { ListenAddress = "127.0.0.1", AudioSocketPort = p, UnservedStreamTimeout = Timeout.InfiniteTimeSpan },
                NullLogger<AudioSocketServer>.Instance),
            s => s.StartAsync(TestContext.Current.CancellationToken));
        await using var ownedServer = server;
        using var farEnd = new TcpClient();
        var channels = Substitute.For<IAriChannelsResource>();
        channels.CreateExternalMediaAsync(default!, default!, default!, cancellationToken: TestContext.Current.CancellationToken)
            .ReturnsForAnyArgs(call => ConnectAsync(call.ArgAt<string>(8)));
        var ari = Substitute.For<IAriClient>();
        ari.Channels.Returns(channels);
        var activity = new ExternalMediaActivity(ari, server) { App = "app", ExternalHost = "127.0.0.1:9092", ConnectionTimeout = Bound };
        var completions = 0;
        using var subscription = activity.StatusChanges.Subscribe(_ => { }, () => Interlocked.Increment(ref completions));
        await activity.StartAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var stream = activity.AudioStream!;

        var first = activity.DisposeAsync().AsTask();
        if (!overlapping)
            await first.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var disposing = () => Task.WhenAll(first, activity.DisposeAsync().AsTask()).WaitAsync(Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        await disposing.Should().NotThrowAsync("one of the two disposes the activity and the other finds it done");
        Volatile.Read(ref completions).Should().Be(1, "the statuses complete once");
        stream.IsConnected.Should().BeFalse("the disposal disposes the stream");

        async ValueTask<AriChannel> ConnectAsync(string id)
        {
            await farEnd.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
            byte[] uuidFrame = [0x01, 0x00, 0x10, .. Guid.Parse(id).ToByteArray(bigEndian: true)];
            await farEnd.GetStream().WriteAsync(uuidFrame, TestContext.Current.CancellationToken);
            return new AriChannel { Id = id };
        }
    }

    /// <summary>Every base, with an execution that answers its cancellation by throwing and one that returns.</summary>
    public static TheoryData<string, bool> BasesAndExits => new MatrixTheoryData<string, bool>(Bases, [true, false]);

    /// <summary>How the execution of a disposed activity ends.</summary>
    public enum Unwind
    {
        /// <summary>It throws the cancellation as soon as its token is cancelled.</summary>
        AtOnce,

        /// <summary>It swallows the cancellation and returns as soon as its token is cancelled.</summary>
        AtOnceReturning,

        /// <summary>It throws a cancellation once the disposal has returned.</summary>
        Late,

        /// <summary>It throws something else once the disposal has returned.</summary>
        LateFailing,

        /// <summary>It returns once the disposal has returned.</summary>
        LateReturning,
    }

    public static TheoryData<string, bool, bool, Unwind> RunningDisposals => new(
        from activityBase in Bases
        from startOnContext in OnTheContext
        from disposeOnContext in OnTheContext
        from unwind in Enum.GetValues<Unwind>()
        select (activityBase, startOnContext, disposeOnContext, unwind));

    /// <summary>
    /// The disposal of a running activity is a request to stop it, whichever thread starts it, whichever disposes it, and
    /// whether its execution ends inside the disposal or after it.
    /// </summary>
    [Theory]
    [MemberData(nameof(RunningDisposals))]
    public async Task DisposeAsync_ShouldEndTheActivityCancelledOnce_WhenItIsRunning(
        string activityBase, bool startOnContext, bool disposeOnContext, Unwind unwind)
    {
        using var context = new ValvedSingleThreadContext();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activity = Create(activityBase, async token =>
        {
            running.TrySetResult();
            await EndAsync(unwind, disposed.Task, token);
        });
        var seen = new ConcurrentQueue<string>();
        using var subscription = activity.StatusChanges.Subscribe(s => seen.Enqueue(s.ToString()), () => seen.Enqueue("completion"));
        var start = Task.CompletedTask;

        await OnAsync(startOnContext, () =>
        {
            start = activity.StartAsync().AsTask();
            return Task.CompletedTask;
        });
        await running.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await OnAsync(disposeOnContext, () => activity.DisposeAsync().AsTask());
        disposed.SetResult();
        var starting = await Record.ExceptionAsync(() => start.WaitAsync(Bound, TestContext.Current.CancellationToken));

        using var scope = new AssertionScope();
        starting.Should().BeNull("a disposal is a request to stop, so the start returns without throwing");
        seen.Should().Equal(["Pending", "Starting", "InProgress", "Cancelled", "completion"], "the requested ending is announced once, before the completion");

        Task OnAsync(bool onContext, Func<Task> call) => onContext
            ? BlockingCall.AwaiterResumesOnAsync(context, call, Bound)
            : Task.Run(call, TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The execution ends on another thread while the disposal is held inside its cancellation, before it has announced
    /// anything. The disposal announces the ending, on the thread that asked for it, and the start waits for that, so whoever
    /// awaits it finds the ending announced.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndExits))]
    public async Task DisposeAsync_ShouldAnnounceCancelledBeforeTheStartReturns_WhenTheExecutionEndsDuringIt(string activityBase, bool throws)
    {
        var start = Task.CompletedTask;
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activity = Create(activityBase, async token =>
        {
            var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Not disposed by the execution: that would wait for the callback, which holds the disposal.
            _ = token.Register(() =>
            {
                if (throws)
                    parked.TrySetCanceled(token);
                else
                    parked.TrySetResult();
                // A start that does not wait returns within this window; one that waits uses it up. It bounds how long
                // the test looks for the defect, and nothing that passes depends on it.
                _ = ((IAsyncResult)start).AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(250));
            });
            running.TrySetResult();
            await parked.Task;
        });
        bool? returnedFirst = null;
        int? announcedOn = null;
        int? disposedOn = null;
        using var subscription = activity.StatusChanges.Subscribe(status =>
        {
            if (status != ActivityStatus.Cancelled)
                return;

            announcedOn = Environment.CurrentManagedThreadId;
            returnedFirst = start.IsCompleted;
        });
        start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();
        await running.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        await Task.Run(() =>
        {
            disposedOn = Environment.CurrentManagedThreadId;
            return activity.DisposeAsync().AsTask();
        }, TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        await start.WaitAsync(Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        announcedOn.Should().Be(disposedOn, "the thread that asked for the ending announces it");
        returnedFirst.Should().BeFalse("the ending is announced before the start returns");
    }

    public static TheoryData<string, ActivityStatus> BasesAndEndings => new MatrixTheoryData<string, ActivityStatus>(
        Bases, [ActivityStatus.Completed, ActivityStatus.Failed, ActivityStatus.Cancelled]);

    /// <summary>
    /// An observer holds the announcement of the ending while another thread disposes the activity. The disposal returns
    /// without waiting for the observer, and the completion still comes after the ending, to every observer.
    /// </summary>
    [Theory]
    [MemberData(nameof(BasesAndEndings))]
    public async Task DisposeAsync_ShouldLeaveTheCompletionBehindTheEnding_WhenAnotherThreadIsAnnouncingIt(
        string activityBase, ActivityStatus ending)
    {
        var announcing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var caller = new CancellationTokenSource();
        var activity = Create(activityBase, async token =>
        {
            if (ending == ActivityStatus.Failed)
                throw new IOException("the far end went away");
            if (ending == ActivityStatus.Cancelled)
                await new TaskCompletionSource().Task.WaitAsync(token);
        });
        using var holding = activity.StatusChanges.Subscribe(status =>
        {
            if (status != ending)
                return;

            announcing.TrySetResult();
            release.Wait(Bound);
        });
        var seen = new ConcurrentQueue<string>();
        using var subscription = activity.StatusChanges.Subscribe(s => seen.Enqueue(s.ToString()), () => seen.Enqueue("completion"));

        var start = Task.Run(async () =>
        {
            var starting = activity.StartAsync(caller.Token).AsTask();
            if (ending == ActivityStatus.Cancelled)
                EndInline(caller);
            await starting;
        }, TestContext.Current.CancellationToken);
        await announcing.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var disposal = Task.Run(() => activity.DisposeAsync().AsTask(), TestContext.Current.CancellationToken);
        var disposing = await Record.ExceptionAsync(() => disposal.WaitAsync(Bound / 2, TestContext.Current.CancellationToken));
        release.Set();
        await Record.ExceptionAsync(() => start.WaitAsync(Bound, TestContext.Current.CancellationToken));

        using var scope = new AssertionScope();
        disposing.Should().BeNull("a disposal does not wait for an observer");
        seen.Should().Equal("Pending", "Starting", "InProgress", ending.ToString(), "completion");
    }

    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task DisposeAsync_ShouldLeaveTheCompletionBehindTheEnding_WhenAnObserverCallsItOnTheEnding(string activityBase)
    {
        var activity = Create(activityBase, _ => ValueTask.CompletedTask);
        Task<Exception?>? nested = null;
        using var disposing = activity.StatusChanges.Subscribe(status =>
        {
            if (status == ActivityStatus.Completed)
                nested = Record.ExceptionAsync(() => activity.DisposeAsync().AsTask()).AsTask();
        });
        var seen = new ConcurrentQueue<string>();
        using var subscription = activity.StatusChanges.Subscribe(s => seen.Enqueue(s.ToString()), () => seen.Enqueue("completion"));

        await activity.StartAsync(TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        nested.Should().NotBeNull("the observer disposed the activity");
        (await nested!).Should().BeNull();
        seen.Should().Equal("Pending", "Starting", "InProgress", "Completed", "completion");
    }

    /// <summary>
    /// A status the execution wrote itself is an ending too: the disposal adds none to it, and the execution's later end, on
    /// the thread that disposed the activity, finds the status stream gone and says nothing.
    /// </summary>
    [Theory]
    [MemberData(nameof(ActivityBases))]
    public async Task DisposeAsync_ShouldAnnounceNoEnding_WhenTheExecutionWroteItsOwn(string activityBase)
    {
        var parked = new TaskCompletionSource();
        IActivity activity = null!;
        activity = Create(activityBase, async _ =>
        {
            ((IOwnStatus)activity).Write(ActivityStatus.Failed);
            await parked.Task;
        });
        var seen = new ConcurrentQueue<ActivityStatus>();
        using var subscription = activity.StatusChanges.Subscribe(seen.Enqueue);
        var start = activity.StartAsync(TestContext.Current.CancellationToken).AsTask();

        var thread = TestThread.Create(() =>
        {
            activity.DisposeAsync().AsTask().GetAwaiter().GetResult();
            parked.SetException(new IOException("the far end went away"));
        }, "Disposing thread");
        thread.Start();
        thread.Wait(Bound).Should().BeTrue();
        thread.ThrowIfFaulted();
        var starting = await Record.ExceptionAsync(() => start.WaitAsync(Bound, TestContext.Current.CancellationToken));

        using var scope = new AssertionScope();
        starting.Should().BeNull("the disposal asked the activity to stop");
        seen.Should().Equal(ActivityStatus.Pending, ActivityStatus.Starting, ActivityStatus.InProgress, ActivityStatus.Failed);
    }

    /// <summary>Cancels on this thread, so the execution unwinds inside the call.</summary>
    private static void EndInline(CancellationTokenSource source) => source.Cancel();

    private static async Task EndAsync(Unwind unwind, Task disposed, CancellationToken token)
    {
        if (unwind is Unwind.AtOnce or Unwind.AtOnceReturning)
        {
            try
            {
                await new TaskCompletionSource().Task.WaitAsync(token);
            }
            catch (OperationCanceledException) when (unwind == Unwind.AtOnceReturning)
            {
                // The execution treats the stop as its normal end.
            }

            return;
        }

        await disposed;
        if (unwind == Unwind.Late)
            token.ThrowIfCancellationRequested();
        if (unwind == Unwind.LateFailing)
            throw new IOException("the far end went away");
    }

    private static IActivity Create(string activityBase, Func<CancellationToken, ValueTask> execute) => activityBase switch
    {
        nameof(ActivityBase) => new AgiWork(execute),
        nameof(AmiActivityBase) => new AmiWork(execute),
        _ => new AriWork(execute),
    };

    /// <summary>Lets the test's execution write a status of its own, as a derived activity can.</summary>
    private interface IOwnStatus
    {
        void Write(ActivityStatus status);
    }

    private sealed class AgiWork(Func<CancellationToken, ValueTask> execute) : ActivityBase(Substitute.For<IAgiChannel>()), IOwnStatus
    {
        public void Write(ActivityStatus status) => SetStatus(status);

        protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => execute(cancellationToken);
    }

    private sealed class AmiWork(Func<CancellationToken, ValueTask> execute) : AmiActivityBase(Substitute.For<IAmiConnection>()), IOwnStatus
    {
        public void Write(ActivityStatus status) => SetStatus(status);

        protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => execute(cancellationToken);
    }

    private sealed class AriWork(Func<CancellationToken, ValueTask> execute) : AriActivityBase(Substitute.For<IAriClient>()), IOwnStatus
    {
        public void Write(ActivityStatus status) => SetStatus(status);

        protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => execute(cancellationToken);
    }
}
