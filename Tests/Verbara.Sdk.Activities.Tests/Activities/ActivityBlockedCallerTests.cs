using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reactive.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Verbara.Sdk;
using Verbara.Sdk.Activities.Activities;
using Verbara.Sdk.Activities.Models;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Tests.Shared.Sockets;
using Verbara.Sdk.Tests.Shared.Threading;

#pragma warning disable CA2012 // NSubstitute setup requires evaluating the ValueTask
#pragma warning disable VSDK0010 // MeetmeActivity is obsolete and still ships

namespace Verbara.Sdk.Activities.Tests.Activities;

/// <summary>
/// A thread that runs a single-threaded <see cref="SynchronizationContext"/>, as a UI thread does, and blocks on an
/// activity's start or cancellation does not hang: no await of the activity's own resumes on the caller's context. What
/// follows its first asynchronous step, the announcement of its ending included, therefore happens off that context, while
/// a caller that awaits instead of blocking still resumes on it.
/// </summary>
/// <remarks>
/// Each blocking test ends on the call's completion, bounded by <see cref="Bound"/>, with the context's valve shut, so a
/// call that needed the blocked thread would still be running at the bound. Every channel and connection here answers
/// <see cref="Latency"/> late, so the await under test really suspends.
/// </remarks>
public sealed class ActivityBlockedCallerTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan Latency = TimeSpan.FromMilliseconds(100);

    private static readonly DialPlanExtension Extension = new("default", "100");

    /// <summary>Every shipped activity, by type name. <see cref="ExternalMediaActivity"/> needs an audio server and has its own rows.</summary>
    private static readonly Dictionary<string, Func<IActivity>> Activities = new()
    {
        [nameof(AttendedTransferActivity)] = () => new AttendedTransferActivity(LateAmi()) { Channel = "PJSIP/1", Destination = Extension },
        [nameof(BargeActivity)] = () => new BargeActivity(LateAgi()) { TargetChannel = "PJSIP/1" },
        [nameof(BlindTransferActivity)] = () => new BlindTransferActivity(LateAgi()) { Destination = Extension },
        [nameof(BridgeActivity)] = () => new BridgeActivity(LateAgi()) { TargetChannel = "PJSIP/1" },
        [nameof(ChanSpyActivity)] = () => new ChanSpyActivity(LateAgi()),
        [nameof(ConfBridgeActivity)] = () => new ConfBridgeActivity(LateAgi()) { RoomNumber = "1" },
        [nameof(DialActivity)] = () => new DialActivity(LateAgi()) { Target = new Verbara.Sdk.Activities.Models.EndPoint(TechType.PJSIP, "1") },
        [nameof(HangupActivity)] = () => new HangupActivity(LateAgi()),
        [nameof(HoldActivity)] = () => new HoldActivity(LateAgi()),
        [nameof(MeetmeActivity)] = () => new MeetmeActivity(LateAgi()) { RoomNumber = "1" },
        [nameof(ParkActivity)] = () => new ParkActivity(LateAgi()),
        [nameof(PlayMessageActivity)] = () => new PlayMessageActivity(LateAgi()) { FileName = "hello" },
        [nameof(QueueActivity)] = () => new QueueActivity(LateAgi()) { QueueName = "support" },
        [nameof(SnoopActivity)] = () => new SnoopActivity(LateAri()) { TargetChannelId = "1.1", App = "app" },
        [nameof(VoicemailActivity)] = () => new VoicemailActivity(LateAgi()) { Mailbox = "100" },

        // The second wait of an activity that has two: only the status read, or only the hangup with a cause, is late.
        ["DialActivity, status late"] = () => new DialActivity(LateAgi(execAtOnce: true)) { Target = new Verbara.Sdk.Activities.Models.EndPoint(TechType.PJSIP, "1") },
        ["QueueActivity, status late"] = () => new QueueActivity(LateAgi(execAtOnce: true)) { QueueName = "support" },
        ["HangupActivity, with a cause"] = () => new HangupActivity(LateAgi()) { CauseCode = 16 },
    };

    public static TheoryData<string> ActivityNames => [.. Activities.Keys];

    public static TheoryData<string, ActivityStatus> Endings
    {
        get
        {
            var rows = new TheoryData<string, ActivityStatus>();
            foreach (var activityBase in new[] { nameof(ActivityBase), nameof(AmiActivityBase), nameof(AriActivityBase) })
            {
                rows.Add(activityBase, ActivityStatus.Completed);
                rows.Add(activityBase, ActivityStatus.Failed);
                rows.Add(activityBase, ActivityStatus.Cancelled);
            }

            return rows;
        }
    }

    // ── Starting ────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ActivityNames))]
    public async Task StartAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt(string name)
    {
        await using var activity = Activities[name]();
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => activity.StartAsync().AsTask(), Bound);

        ShouldHaveEnded(blocking, BlockingCall.Returned);
        activity.Status.Should().Be(ActivityStatus.Completed);
    }

    /// <summary>The census behind the rows above: an activity added to the package needs a row.</summary>
    [Fact]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test code: lists the types of the Activities assembly, never trimmed here.")]
    public void ActivityRows_ShouldNameEveryShippedActivity()
    {
        var shipped = typeof(IActivity).Assembly.GetExportedTypes()
            .Where(t => t is { IsAbstract: false, IsClass: true } && t.IsAssignableTo(typeof(IActivity)))
            .Select(t => t.Name);

        Activities.Keys.Where(name => !name.Contains(',')).Append(nameof(ExternalMediaActivity)).Should().BeEquivalentTo(shipped);
    }

    [Theory]
    [InlineData(nameof(ActivityBase))]
    [InlineData(nameof(AmiActivityBase))]
    [InlineData(nameof(AriActivityBase))]
    public async Task StartAsync_ShouldThrowTheFailure_WhenAThreadWithASingleThreadedContextBlocksOnIt(string activityBase)
    {
        await using var activity = Ending(activityBase, ActivityStatus.Failed);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => activity.StartAsync().AsTask(), Bound);

        ShouldHaveEnded(blocking, $"{nameof(IOException)}: {LateFailure}");
        activity.Status.Should().Be(ActivityStatus.Failed);
    }

    /// <summary>
    /// The external media activity waits for the create, then for the stream: a late create with each overload, and a create
    /// answered at once, whose first wait is the one for the stream.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ExternalMediaStartAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt(bool createIsLate, bool withTransportData)
    {
        await using var rig = await ExternalMediaRig.CreateAsync(createIsLate, withTransportData);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => rig.Activity.StartAsync().AsTask(), Bound);

        ShouldHaveEnded(blocking, BlockingCall.Returned);
        rig.Activity.AudioStream.Should().NotBeNull("Asterisk connected to the audio server");
    }

    // ── Cancelling ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ExternalMediaCancelAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var rig = await ExternalMediaRig.CreateAsync();
        await rig.Activity.StartAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => rig.Activity.CancelAsync().AsTask(), Bound);

        ShouldHaveEnded(blocking, BlockingCall.Returned);
        await rig.Channels.Received(1).HangupAsync(rig.Activity.Channel!.Id, Arg.Any<CancellationToken>());
        rig.Activity.AudioStream!.IsConnected.Should().BeFalse("the cancellation disposes the stream");
    }

    // ── Disposing ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ExternalMediaDisposeAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var rig = await ExternalMediaRig.CreateAsync();
        await rig.Activity.StartAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        var stream = rig.Activity.AudioStream!;
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, rig.DisposeActivityAsync, Bound);

        ShouldHaveEnded(blocking, BlockingCall.Returned);
        stream.IsConnected.Should().BeFalse("the disposal disposes the stream");
    }

    // ── The other side, and the control ─────────────────────────────────────────────────────────────

    /// <summary>
    /// An async caller on a context that is free: what the start announces before its first asynchronous step reaches the
    /// observer on that context, its ending reaches it once and off that context, and the caller's own await resumes on it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Endings))]
    public async Task Ending_ShouldBeAnnouncedOffTheContext_WhenAnAsyncCallerAwaitsTheStart(string activityBase, ActivityStatus ending)
    {
        await using var activity = Ending(activityBase, ending);
        using var context = new ValvedSingleThreadContext();
        using var caller = new CancellationTokenSource();
        var seen = new ConcurrentQueue<(ActivityStatus Status, bool OnContext)>();
        using var subscription = activity.StatusChanges.Skip(1)
            .Subscribe(status => seen.Enqueue((status, SynchronizationContext.Current == context)));

        var onContext = await BlockingCall.AwaiterResumesOnAsync(context, async () =>
        {
            if (ending == ActivityStatus.Cancelled)
                _ = LateAsync(0, at: () => caller.Cancel()).AsTask();

            try
            {
                await activity.StartAsync(caller.Token);
            }
            catch (IOException) when (ending == ActivityStatus.Failed)
            {
                // The start rethrows the failure; the code after it runs where the awaits of this caller resume.
            }
        }, Bound);

        context.Close();
        using (new AssertionScope())
        {
            seen.Should().Equal([(ActivityStatus.Starting, true), (ActivityStatus.InProgress, true), (ending, false)]);
            onContext.Should().BeTrue("the caller's own await resumes on the context it awaited from");
        }
    }

    /// <summary>
    /// The disposal of an activity that has something to wait for, its audio stream: the completion of <c>StatusChanges</c>
    /// comes after that wait, so it reaches the observer once and off the context, like an ending.
    /// </summary>
    [Fact]
    public async Task Completion_ShouldBeAnnouncedOffTheContext_WhenAnAsyncCallerDisposesAnActivityWithALiveStream()
    {
        await using var rig = await ExternalMediaRig.CreateAsync();
        await rig.Activity.StartAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        using var context = new ValvedSingleThreadContext();
        var completions = new ConcurrentQueue<bool>();
        using var subscription = rig.Activity.StatusChanges
            .Subscribe(_ => { }, () => completions.Enqueue(SynchronizationContext.Current == context));
        // fence-allow: SIMULATED-WORK — a slow observer of the stream's end, so the disposal's wait for the stream is pending
        using var slow = rig.Activity.AudioStream!.StateChanges.Skip(1).Subscribe(_ => Thread.Sleep(Latency));

        var onContext = await BlockingCall.AwaiterResumesOnAsync(context, rig.DisposeActivityAsync, Bound);

        context.Close();
        using (new AssertionScope())
        {
            completions.Should().Equal([false], "the completion is announced once, off the context");
            onContext.Should().BeTrue("the caller's own await resumes on the context it awaited from");
        }
    }

    [Fact]
    public async Task StartAsync_ShouldResumeTheCallersAwaitOnItsContext_WhenAnAsyncCallerAwaitsIt()
    {
        await using var activity = Activities[nameof(DialActivity)]();
        using var context = new ValvedSingleThreadContext();

        var onContext = await BlockingCall.AwaiterResumesOnAsync(context, () => activity.StartAsync().AsTask(), Bound);

        context.Close();
        onContext.Should().BeTrue("the caller's own await resumes on the context it awaited from");
    }

    [Fact]
    public async Task StartAsync_ShouldComplete_WhenAThreadWithoutAContextBlocksOnIt()
    {
        await using var activity = Activities[nameof(DialActivity)]();

        var blocking = await BlockingCall.WithoutAContextAsync(() => activity.StartAsync().AsTask(), Bound);

        blocking.Should().Be(new BlockingCall(Done: true, PostedWhileBlocked: false, BlockingCall.Returned));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────

    private const string LateFailure = "the far end went away";

    private static void ShouldHaveEnded(BlockingCall blocking, string outcome)
    {
        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the call completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the call needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(outcome);
        }
    }

    /// <summary>Returns <paramref name="value"/> once <see cref="Latency"/> has passed and <paramref name="at"/> has run, off any context.</summary>
    private static async ValueTask<T> LateAsync<T>(T value, Action? at = null)
    {
        // fence-allow: SIMULATED-WORK — the far end's latency, so the activity's wait is pending when it answers
        await Task.Delay(Latency).ConfigureAwait(false);
        at?.Invoke();
        return value;
    }

    private static async ValueTask LateAsync() => await LateAsync(0).ConfigureAwait(false);

    /// <summary>An AGI channel that answers everything late; with <paramref name="execAtOnce"/>, everything but <c>EXEC</c>.</summary>
    private static IAgiChannel LateAgi(bool execAtOnce = false)
    {
        var channel = Substitute.For<IAgiChannel>();
        channel.ExecAsync(default!, default!, default).ReturnsForAnyArgs(_ => execAtOnce ? ValueTask.FromResult(0) : LateAsync(0));
        channel.GetVariableAsync(default!, default).ReturnsForAnyArgs(_ => LateAsync<string?>("ANSWER"));
        channel.StreamFileAsync(default!, default!, default).ReturnsForAnyArgs(_ => LateAsync('\0'));
        channel.HangupAsync(default).ReturnsForAnyArgs(_ => LateAsync());
        return channel;
    }

    private static IAmiConnection LateAmi()
    {
        var ami = Substitute.For<IAmiConnection>();
        ami.SendActionAsync(default!, default).ReturnsForAnyArgs(_ => LateAsync(new ManagerResponse { Response = "Success" }));
        return ami;
    }

    private static IAriClient LateAri()
    {
        var ari = Substitute.For<IAriClient>();
        var channels = Substitute.For<IAriChannelsResource>();
        channels.SnoopAsync(default!, default!).ReturnsForAnyArgs(_ => LateAsync(new AriChannel { Id = "snoop" }));
        ari.Channels.Returns(channels);
        return ari;
    }

    /// <summary>An activity over each base whose work ends late, as asked: it returns, throws, or waits for its cancellation.</summary>
    private static IActivity Ending(string activityBase, ActivityStatus ending)
    {
        Func<CancellationToken, ValueTask> work = ending switch
        {
            ActivityStatus.Completed => _ => LateAsync(),
            ActivityStatus.Failed => async _ => await LateAsync(0, at: () => throw new IOException(LateFailure)).ConfigureAwait(false),
            _ => async token => await new TaskCompletionSource().Task.WaitAsync(token).ConfigureAwait(false),
        };
        return activityBase switch
        {
            nameof(ActivityBase) => new LateAgiActivity(work),
            nameof(AmiActivityBase) => new LateAmiActivity(work),
            _ => new LateAriActivity(work),
        };
    }

    private sealed class LateAgiActivity(Func<CancellationToken, ValueTask> work) : ActivityBase(Substitute.For<IAgiChannel>())
    {
        protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => work(cancellationToken);
    }

    private sealed class LateAmiActivity(Func<CancellationToken, ValueTask> work) : AmiActivityBase(Substitute.For<IAmiConnection>())
    {
        protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => work(cancellationToken);
    }

    private sealed class LateAriActivity(Func<CancellationToken, ValueTask> work) : AriActivityBase(Substitute.For<IAriClient>())
    {
        protected override ValueTask ExecuteAsync(CancellationToken cancellationToken) => work(cancellationToken);
    }

    /// <summary>
    /// An external media activity over a real audio server: the substituted create answers, and then the far end connects to
    /// the server under the id the activity sent, as Asterisk does.
    /// </summary>
    private sealed class ExternalMediaRig(AudioSocketServer server, IAriChannelsResource channels, ExternalMediaActivity activity, TcpClient farEnd)
        : IAsyncDisposable
    {
        public ExternalMediaActivity Activity { get; } = activity;

        public IAriChannelsResource Channels { get; } = channels;

        private Task? _activityDisposal;

        /// <summary>Disposes the activity, once: the test's own disposal is the rig's too.</summary>
        public Task DisposeActivityAsync() => _activityDisposal ??= Activity.DisposeAsync().AsTask();

        public static async Task<ExternalMediaRig> CreateAsync(bool createIsLate = true, bool withTransportData = false)
        {
            var (server, port) = await LoopbackServerBind.StartAsync(
                p => new AudioSocketServer(
                    new AudioServerOptions { ListenAddress = "127.0.0.1", AudioSocketPort = p, UnservedStreamTimeout = Timeout.InfiniteTimeSpan },
                    NullLogger<AudioSocketServer>.Instance),
                s => s.StartAsync());
            var farEnd = new TcpClient();
            var channels = Substitute.For<IAriChannelsResource>();
            channels.CreateExternalMediaAsync(default!, default!, default!).ReturnsForAnyArgs(call => Create(call.ArgAt<string>(8)));
            channels.CreateExternalMediaAsync(default(AriExternalMediaRequest)!, default)
                .ReturnsForAnyArgs(call => Create(call.Arg<AriExternalMediaRequest>().ChannelId!));
            channels.HangupAsync(default!, default).ReturnsForAnyArgs(_ => LateAsync());
            var ari = Substitute.For<IAriClient>();
            ari.Channels.Returns(channels);
            var activity = new ExternalMediaActivity(ari, server)
            {
                App = "app",
                ExternalHost = "127.0.0.1:9092",
                TransportData = withTransportData ? "f(json)" : null,
                ConnectionTimeout = Bound,
            };
            return new ExternalMediaRig(server, channels, activity, farEnd);

            ValueTask<AriChannel> Create(string id)
            {
                _ = Task.Run(async () =>
                {
                    await LateAsync();
                    await farEnd.ConnectAsync(IPAddress.Loopback, port);
                    byte[] uuidFrame = [0x01, 0x00, 0x10, .. Guid.Parse(id).ToByteArray(bigEndian: true)];
                    await farEnd.GetStream().WriteAsync(uuidFrame);
                });
                var channel = new AriChannel { Id = id };
                return createIsLate ? LateAsync(channel) : ValueTask.FromResult(channel);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DisposeActivityAsync().WaitAsync(Bound);
            farEnd.Dispose();
            await server.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }
}
