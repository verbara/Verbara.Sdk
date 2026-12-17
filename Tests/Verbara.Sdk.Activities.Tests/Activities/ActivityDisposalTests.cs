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

    private static IActivity Create(string activityBase, Func<CancellationToken, ValueTask> execute) => activityBase switch
    {
        nameof(ActivityBase) => new AgiWork(execute),
        nameof(AmiActivityBase) => new AmiWork(execute),
        _ => new AriWork(execute),
    };

    private sealed class AgiWork(Func<CancellationToken, ValueTask> execute) : ActivityBase(Substitute.For<IAgiChannel>())
    {
        protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => execute(cancellationToken);
    }

    private sealed class AmiWork(Func<CancellationToken, ValueTask> execute) : AmiActivityBase(Substitute.For<IAmiConnection>())
    {
        protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => execute(cancellationToken);
    }

    private sealed class AriWork(Func<CancellationToken, ValueTask> execute) : AriActivityBase(Substitute.For<IAriClient>())
    {
        protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => execute(cancellationToken);
    }
}
