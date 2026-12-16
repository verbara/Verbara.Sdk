using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Enums;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// A thread that runs a single-threaded <see cref="SynchronizationContext"/>, as a UI thread does, and blocks on an
/// <see cref="AmiConnection"/> call does not hang: no await inside the connection resumes on the caller's context, so
/// nothing the call needs is posted to the thread that is blocked waiting for it. That holds for
/// <see cref="AmiConnection.ConnectAsync"/> with no loss in progress, <see cref="AmiConnection.SendActionAsync(Verbara.Sdk.Ami.Actions.ManagerAction, CancellationToken)"/>
/// in both forms, <see cref="AmiConnection.DisconnectAsync"/>, <see cref="AmiConnection.DisposeAsync"/> and
/// <see cref="AmiConnectionFactory.CreateAndConnectAsync"/>. A caller that awaits instead of blocking still resumes on
/// its own context.
/// </summary>
/// <remarks>
/// <para>
/// Each blocking test ends on the call's completion, bounded by <see cref="Bound"/>, with the context's valve shut: what
/// is posted to the context cannot run while its thread is blocked, so a call that needed it would still be running at
/// the bound. The test also reads whether anything was posted to the context while its thread was blocked; the valve is
/// opened only by the context's disposal, which releases a call that hung. The control: the same blocking connect from a
/// thread with no context completes.
/// </para>
/// <para>
/// Each peer is an in-memory <see cref="PipedSocket"/> that completes the login and answers every later action. Every wait
/// is bounded by <see cref="Bound"/> and ends on its signal; no thread is left blocked when a test ends.
/// </para>
/// </remarks>
public sealed class AmiConnectionBlockingConnectTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long the peer takes to answer an action after the login. Without it the answer can arrive before the call
    /// awaits it, and an await of a completed task resumes nowhere: the call would pass on the defect by luck.
    /// </summary>
    private static readonly TimeSpan AnswerLatency = TimeSpan.FromMilliseconds(100);

    [Fact]
    public async Task ConnectAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWithNoLoss()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets);
        var served = ServeNextPeerAsync(sockets, peerCts.Token);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => connection.ConnectAsync().AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking connect completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the connect needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the call logs in");
            connection.State.Should().Be(AmiConnectionState.Connected);
        }

        await peerCts.CancelAsync();
        await served.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendActionAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt(bool typed)
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets);
        var served = ServeNextPeerAsync(sockets, peerCts.Token);
        await connection.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, typed
            ? () => connection.SendActionAsync<ManagerResponse>(new PingAction()).AsTask()
            : () => connection.SendActionAsync(new PingAction()).AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking send completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the send needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the peer answers the action");
        }

        await peerCts.CancelAsync();
        await served.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(nameof(AmiConnection.DisconnectAsync))]
    [InlineData(nameof(AmiConnection.DisposeAsync))]
    public async Task Ending_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt(string ending)
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets);
        var served = ServeNextPeerAsync(sockets, peerCts.Token);
        await connection.ConnectAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, ending == nameof(AmiConnection.DisposeAsync)
            ? () => connection.DisposeAsync().AsTask()
            : () => connection.DisconnectAsync().AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue($"the blocking {ending} completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse($"nothing {ending} needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, $"{ending} ends the session");
            connection.State.Should().Be(AmiConnectionState.Disconnected);
        }

        await peerCts.CancelAsync();
        await served.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CreateAndConnectAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        var factory = new AmiConnectionFactory(sockets, NullLoggerFactory.Instance);
        var served = ServeNextPeerAsync(sockets, peerCts.Token);
        using var context = new ValvedSingleThreadContext();
        IAmiConnection? created = null;

        // The lambda's own await leaves the context too: it is the test's code, not the factory's, and a resume posted
        // by it would read as the factory's.
        var blocking = await BlockOnAsync(context, async () => created = await factory.CreateAndConnectAsync(Options()).ConfigureAwait(false));

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking create-and-connect completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the connect needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the call logs in");
            created.Should().NotBeNull();
            created?.State.Should().Be(AmiConnectionState.Connected);
        }

        context.Dispose();
        if (created is not null)
            await created.DisposeAsync().AsTask().WaitAsync(Bound, TestContext.Current.CancellationToken);
        await peerCts.CancelAsync();
        await served.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The guard of the other side: a caller on a single-threaded context that awaits the connect, rather than blocking on
    /// it, resumes on its own context, as any await does. The connection's own awaits leave the context; the caller's do not.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldResumeTheCallersAwaitOnItsContext_WhenAnAsyncCallerAwaitsIt()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets);
        var served = ServeNextPeerAsync(sockets, peerCts.Token);
        using var context = new ValvedSingleThreadContext();
        var resumed = new TaskCompletionSource<(bool OnContext, Exception? Thrown)>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The caller's body runs on the context's thread; its own task is observed through resumed.
        context.Post(_ => _ = AwaitOnTheContextAsync(), null);

        var done = await CompletesWithinBoundAsync(resumed.Task);
        var (onContext, thrown) = done ? await resumed.Task : (false, null);

        async Task AwaitOnTheContextAsync()
        {
            try
            {
                await connection.ConnectAsync();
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
            Describe(thrown).Should().Be(Returned, "the call logs in");
            onContext.Should().BeTrue("the caller's own await resumes on the context it awaited from");
            connection.State.Should().Be(AmiConnectionState.Connected);
        }

        await peerCts.CancelAsync();
        await served.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The control of the blocking tests: the same blocking call, from a thread that has no
    /// <see cref="SynchronizationContext"/>, completes. A hang would belong to the context, not to blocking as such.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldComplete_WhenAThreadWithoutAContextBlocksOnIt()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets);
        var loggedIn = LogInNextPeerAsync(sockets, peerCts.Token);
        var blocked = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = TestThread.Create(() =>
        {
            try
            {
                connection.ConnectAsync().AsTask().GetAwaiter().GetResult();
                blocked.TrySetResult(null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                blocked.TrySetResult(ex);
            }
        }, "Blocking caller without a context");

        thread.Start();
        var done = await CompletesWithinBoundAsync(blocked.Task);
        var outcome = done ? Describe(await blocked.Task) : StillBlocked;
        var peerLoggedIn = await CompletesWithinBoundAsync(loggedIn);

        using (new AssertionScope())
        {
            done.Should().BeTrue("with no context to resume on, the blocking call completes");
            outcome.Should().Be(Returned, "the call logs in");
            peerLoggedIn.Should().BeTrue("the peer completes the login");
            thread.Join(Bound).Should().BeTrue("the calling thread returns");
            connection.State.Should().Be(AmiConnectionState.Connected);
        }
    }

    /// <summary>What a blocking call did: whether it completed within <see cref="Bound"/>, whether anything was posted to the context while its thread was blocked, and how it ended.</summary>
    private sealed record Blocking(bool Done, bool PostedWhileBlocked, string Outcome);

    /// <summary>
    /// Blocks the context's thread on <paramref name="call"/> and waits, bounded by <see cref="Bound"/>, for it to
    /// complete. The valve stays shut: the context's disposal opens it.
    /// </summary>
    private static async Task<Blocking> BlockOnAsync(ValvedSingleThreadContext context, Func<Task> call)
    {
        var blocked = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ =>
        {
            try
            {
                call().GetAwaiter().GetResult();
                blocked.TrySetResult(null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                blocked.TrySetResult(ex);
            }
        }, null);

        var done = await CompletesWithinBoundAsync(blocked.Task);
        var posted = context.PostedWhileBusy.IsCompleted;
        var outcome = done ? Describe(await blocked.Task) : StillBlocked;
        return new Blocking(done, posted, outcome);
    }

    private static AmiConnectionOptions Options() => new()
    {
        Hostname = "localhost",
        Username = "admin",
        Password = "secret",
        EnableHeartbeat = false,
        AutoReconnect = false,
        // A limit, never a wait: the hang is shown by the bound, and no attempt here runs until it.
        ConnectionTimeout = TimeSpan.FromMinutes(1),
        DefaultResponseTimeout = TimeSpan.FromMinutes(1),
    };

    /// <summary>
    /// Plays the next peer through the login, then answers every action with success, each after
    /// <see cref="AnswerLatency"/>, until the socket closes.
    /// </summary>
    private static Task ServeNextPeerAsync(PipedSocketFactory sockets, CancellationToken ct) =>
        Task.Run(async () =>
        {
            try
            {
                var peer = await sockets.NextAsync(ct);
                await peer.CompleteLoginAsync(ct);
                while (await peer.ReadActionAsync(ct) is { } action)
                {
                    await Task.Delay(AnswerLatency, ct); // fence-allow: SIMULATED-WORK — the peer's answer latency, so the caller's wait for the answer is pending when it comes
                    await peer.RespondAsync("Success", PipedSocket.ActionIdOf(action));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The test is over.
            }
        }, CancellationToken.None);

    private static AmiConnection Create(PipedSocketFactory sockets) =>
        new(Microsoft.Extensions.Options.Options.Create(Options()), sockets, NullLogger<AmiConnection>.Instance);

    private static Task LogInNextPeerAsync(PipedSocketFactory sockets, CancellationToken ct) =>
        Task.Run(async () =>
        {
            var peer = await sockets.NextAsync(ct);
            await peer.CompleteLoginAsync(ct);
        }, ct);

    private const string Returned = "returned";

    private const string StillBlocked = "still blocked";

    /// <summary>What the blocking call ended with: <see cref="Returned"/>, or the exception's type and message.</summary>
    private static string Describe(Exception? thrown) =>
        thrown is null ? Returned : $"{thrown.GetType().Name}: {thrown.Message}";

    private static async Task<bool> CompletesWithinBoundAsync(Task task)
    {
        try
        {
            await task.WaitAsync(Bound);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
