using System.Reactive.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ari.Client;
using Verbara.Sdk.Ari.Tests.TestSupport;
using Verbara.Sdk.Enums;

namespace Verbara.Sdk.Ari.Tests.Client;

/// <summary>
/// A thread that runs a single-threaded <see cref="SynchronizationContext"/>, as a UI thread does, and blocks on an
/// awaitable of an <see cref="AriClient"/> does not hang: no await inside the ARI package resumes on the caller's context,
/// so nothing the call needs is posted to the thread that is blocked waiting for it. That holds for connecting,
/// disconnecting, disposing, creating a client through its factory and sending a user event; the REST resources have
/// their own census. A caller that awaits instead of blocking still resumes on its own context.
/// </summary>
/// <remarks>
/// The peer is an <see cref="AriFarEnd"/> on loopback that answers the upgrade, a close and a request only after
/// <see cref="BlockedCaller.AnswerLatency"/>. Every wait is bounded by <see cref="BlockedCaller.Bound"/> and ends on its
/// signal.
/// </remarks>
public sealed class AriClientBlockedCallerTests
{
    [Fact]
    public async Task ConnectAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var farEnd = LateFarEnd();
        await using var client = Client(farEnd);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => client.ConnectAsync().AsTask());

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "connect");
            client.State.Should().Be(AriConnectionState.Connected);
        }
    }

    [Fact]
    public async Task DisconnectAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var farEnd = LateFarEnd();
        await using var client = await ConnectedClientAsync(farEnd);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => client.DisconnectAsync().AsTask());

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "disconnect");
            client.State.Should().Be(AriConnectionState.Disconnected);
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var farEnd = LateFarEnd();
        await using var client = await ConnectedClientAsync(farEnd);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = client.Subscribe(System.Reactive.Observer.Create<AriEvent>(_ => { }, completed.SetResult));
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => client.DisposeAsync().AsTask());

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "disposal");
            client.State.Should().Be(AriConnectionState.Disconnected);
            completed.Task.IsCompleted.Should().BeTrue("the disposal completes the event subscription before it returns");
        }
    }

    /// <summary>A disposal of a client that lost its connection and waits out a reconnect backoff has no close to send: it only stops the loop.</summary>
    [Fact]
    public async Task DisposeAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWhileTheClientReconnects()
    {
        await using var farEnd = LateFarEnd();
        // The backoff waits on a clock that never moves, so only the disposal ends it.
        var backoff = new FakeTimeProvider();
        await using var client = new AriClient(
            Options.Create(OptionsFor(farEnd, autoReconnect: true)), NullLogger<AriClient>.Instance)
        {
            ReconnectDelayTimeProvider = backoff,
        };
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await farEnd.WhenUpgraded(1).WaitAsync(BlockedCaller.Bound, TestContext.Current.CancellationToken);
        farEnd.Drop();
        await backoff.TimersCreated.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(BlockedCaller.Bound, TestContext.Current.CancellationToken);
        client.State.Should().Be(AriConnectionState.Reconnecting, "premise: the client lost its connection and waits to dial again");
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => client.DisposeAsync().AsTask());

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "disposal");
            client.State.Should().Be(AriConnectionState.Disconnected);
        }
    }

    [Fact]
    public async Task GenerateUserEventAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var farEnd = LateFarEnd();
        await using var client = Client(farEnd);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => client.GenerateUserEventAsync("ping", "test-app").AsTask());

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "user event");
            farEnd.Requests.Should().ContainSingle().Which.Should().StartWith("POST /ari/events/user/ping?");
        }
    }

    [Fact]
    public async Task CreateAndConnectAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var farEnd = LateFarEnd();
        var factory = new AriClientFactory(NullLoggerFactory.Instance);
        IAriClient? client = null;
        using var context = new ValvedSingleThreadContext();

        // The lambda's own await leaves the context too: it is the test's code, not the factory's, and a resume posted by
        // it would read as the factory's.
        var blocking = await BlockedCaller.OnAsync(context,
            async () => client = await factory.CreateAndConnectAsync(OptionsFor(farEnd)).ConfigureAwait(false));

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "create and connect");
            client?.State.Should().Be(AriConnectionState.Connected);
        }

        if (client is not null)
            await client.DisposeAsync();
    }

    /// <summary>The factory releases a client whose connect failed before it rethrows: that path completes too.</summary>
    [Fact]
    public async Task CreateAndConnectAsync_ShouldThrow_WhenAThreadWithASingleThreadedContextBlocksOnItAndTheDialIsRefused()
    {
        var farEnd = LateFarEnd();
        var options = OptionsFor(farEnd);
        await farEnd.DisposeAsync();
        var factory = new AriClientFactory(NullLoggerFactory.Instance);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => factory.CreateAndConnectAsync(options).AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking call fails without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the call needed was posted to the blocked thread's context");
            blocking.Outcome.Should().StartWith("WebSocketException", "the dial's own error reaches the caller");
        }
    }

    [Fact]
    public async Task RestCall_ShouldThrowAriNotFoundException_WhenAThreadWithASingleThreadedContextBlocksOnItAndAsteriskAnswers404()
    {
        await using var farEnd = LateFarEnd(_ => (404, """{"message":"Channel not found"}"""));
        await using var client = Client(farEnd);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => client.Channels.GetAsync("gone").AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking call fails without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the call needed was posted to the blocked thread's context");
            blocking.Outcome.Should().StartWith(nameof(AriNotFoundException), "an async caller gets the same exception");
        }
    }

    // ── The other side, and the control ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The guard of the other side: a caller on a single-threaded context that awaits the connect, rather than blocking on
    /// it, resumes on its own context, as any await does. The client's own awaits leave the context; the caller's do not.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldResumeTheCallersAwaitOnItsContext_WhenAnAsyncCallerAwaitsIt()
    {
        await using var farEnd = LateFarEnd();
        await using var client = Client(farEnd);
        using var context = new ValvedSingleThreadContext();
        var resumed = new TaskCompletionSource<(bool OnContext, Exception? Thrown)>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The caller's body runs on the context's thread; its own task is observed through resumed.
        context.Post(_ => _ = AwaitOnTheContextAsync(), null);

        var done = await BlockedCaller.CompletesWithinBoundAsync(resumed.Task);
        var (onContext, thrown) = done ? await resumed.Task : (false, null);

        async Task AwaitOnTheContextAsync()
        {
            try
            {
                await client.ConnectAsync();
                resumed.TrySetResult((SynchronizationContext.Current == context, null));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                resumed.TrySetResult((SynchronizationContext.Current == context, ex));
            }
        }
        context.Close();

        using (new AssertionScope())
        {
            done.Should().BeTrue("an awaiting caller holds no thread, so its connect completes");
            BlockedCaller.Describe(thrown).Should().Be(BlockedCaller.Returned, "the peer answers the upgrade");
            onContext.Should().BeTrue("the caller's own await resumes on the context it awaited from");
        }
    }

    /// <summary>
    /// The control of the blocking tests: the same blocking connect, from a thread that has no
    /// <see cref="SynchronizationContext"/>, completes. A hang would belong to the context, not to blocking as such.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldComplete_WhenAThreadWithoutAContextBlocksOnIt()
    {
        await using var farEnd = LateFarEnd();
        await using var client = Client(farEnd);

        var blocking = await BlockedCaller.WithoutAContextAsync(() => client.ConnectAsync().AsTask());

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "connect");
            client.State.Should().Be(AriConnectionState.Connected);
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────

    private static void ShouldHaveReturned(BlockedCall blocking, string call)
    {
        blocking.Done.Should().BeTrue($"the blocking {call} completes without the thread that is blocked on it");
        blocking.PostedWhileBlocked.Should().BeFalse($"nothing the {call} needed was posted to the blocked thread's context");
        blocking.Outcome.Should().Be(BlockedCaller.Returned, $"the peer answers the {call}");
    }

    private static AriFarEnd LateFarEnd(Func<string, (int Status, string Body)>? respond = null) => new()
    {
        AnswerLatency = BlockedCaller.AnswerLatency,
        Respond = respond ?? (_ => (200, "{}")),
    };

    private static AriClient Client(AriFarEnd farEnd) =>
        new(Options.Create(OptionsFor(farEnd)), NullLogger<AriClient>.Instance);

    private static async Task<AriClient> ConnectedClientAsync(AriFarEnd farEnd)
    {
        var client = Client(farEnd);
        await client.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(BlockedCaller.Bound, TestContext.Current.CancellationToken);
        return client;
    }

    private static AriClientOptions OptionsFor(AriFarEnd farEnd, bool autoReconnect = false) => new()
    {
        BaseUrl = farEnd.BaseUrl,
        Username = "u",
        Password = "p",
        Application = "test-app",
        AutoReconnect = autoReconnect,
    };
}
