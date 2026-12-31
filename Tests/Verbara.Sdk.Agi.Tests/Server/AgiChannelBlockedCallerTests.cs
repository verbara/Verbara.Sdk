using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Agi.Tests.TestSupport;
using Verbara.Sdk.Tests.Shared.Threading;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// A thread that runs a single-threaded <see cref="SynchronizationContext"/>, as a UI thread does, and blocks on an AGI
/// command, or on the public reader or writer, does not hang: none of their awaits resumes on the caller's context, so
/// nothing the call needs is posted to the thread that is blocked waiting for it. A caller that awaits instead of blocking
/// still resumes on its own context.
/// </summary>
/// <remarks>
/// Each blocking test ends on the call's completion, bounded by <see cref="Bound"/>, with the context's valve shut, so a
/// call that needed the blocked thread would still be running at the bound. The far end acts
/// <see cref="LateAgiPeer.Latency"/> after the call began to wait, so the await under test really suspends.
/// </remarks>
public sealed class AgiChannelBlockedCallerTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private const string ByText = "SendCommandAsync(String)";
    private const string ByObject = "SendCommandAsync(AgiCommandBase)";

    /// <summary>A fenced read's fence, after its command, as the rows below compare the commands received.</summary>
    private const string ThenFence = "|GET FULL VARIABLE \"<N>\"";

    /// <summary>Every awaitable method of <see cref="AgiChannel"/>, by name and first parameter where overloaded.</summary>
    private static readonly Dictionary<string, (Func<AgiChannel, Task> Call, string Sent)> Commands = new()
    {
        ["AnswerAsync"] = (c => c.AnswerAsync().AsTask(), "ANSWER"),
        ["HangupAsync"] = (c => c.HangupAsync().AsTask(), "HANGUP"),
        ["GetVariableAsync"] = (c => c.GetVariableAsync("v").AsTask(), "GET VARIABLE \"v\"" + ThenFence),
        ["GetFullVariableAsync"] = (c => c.GetFullVariableAsync("${v}").AsTask(), "GET FULL VARIABLE \"${v}\"" + ThenFence),
        ["SetVariableAsync"] = (c => c.SetVariableAsync("v", "1").AsTask(), "SET VARIABLE \"v\" \"1\""),
        ["StreamFileAsync"] = (c => c.StreamFileAsync("f").AsTask(), "STREAM FILE \"f\" \"\""),
        ["GetDataAsync"] = (c => c.GetDataAsync("f").AsTask(), "GET DATA \"f\"" + ThenFence),
        ["ReceiveTextAsync"] = (c => c.ReceiveTextAsync(TimeSpan.FromSeconds(1)).AsTask(), "RECEIVE TEXT 1000" + ThenFence),
        ["SpeechRecognizeAsync"] = (c => c.SpeechRecognizeAsync("p", TimeSpan.FromSeconds(3)).AsTask(), "SPEECH RECOGNIZE \"p\" 3" + ThenFence),
        ["DatabaseGetAsync"] = (c => c.DatabaseGetAsync("f", "k").AsTask(), "DATABASE GET \"f\" \"k\"" + ThenFence),
        ["ExecAsync"] = (c => c.ExecAsync("NoOp", "x").AsTask(), "EXEC \"NoOp\" \"x\""),
        [ByText] = (c => c.SendCommandAsync("NOOP").AsTask(), "NOOP"),
        [ByObject] = (c => c.SendCommandAsync(new AnswerCommand()).AsTask(), "ANSWER"),
    };

    public static TheoryData<string> CommandNames => [.. Commands.Keys];

    public static TheoryData<string> SendOverloads => [ByText, ByObject];

    [Theory]
    [MemberData(nameof(CommandNames))]
    public async Task Command_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt(string command)
    {
        await using var peer = new LateAgiPeer(Reply);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => Commands[command].Call(peer.Channel), Bound);

        ShouldHaveCompleted(blocking);
        string.Join('|', Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.MaskFences(peer.Received))
            .Should().Be(Commands[command].Sent, "the command went out once, a fenced read's fence after it");
    }

    /// <summary>The typed overload's other path: a command class it sends with the fence.</summary>
    [Fact]
    public async Task SendCommandAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnACommandItFences()
    {
        await using var peer = new LateAgiPeer(Reply);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(
            context, () => peer.Channel.SendCommandAsync(new ReceiveTextCommand { Timeout = 1000 }).AsTask(), Bound);

        ShouldHaveCompleted(blocking);
        string.Join('|', Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.MaskFences(peer.Received))
            .Should().Be("RECEIVE TEXT 1000" + ThenFence, "the command went out once, its fence after it");
    }

    /// <summary>The call after a cancelled digits read, through each of the channel's three senders: it first sends a fence.</summary>
    [Theory]
    [InlineData(ByText)]
    [InlineData(ByObject)]
    [InlineData("GetVariableAsync")]
    public async Task Command_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItAfterACancelledDigitsRead(string command)
    {
        // A clock that never moves: the peer's latency cannot reach the first fence's limit, so one fence is sent.
        await using var peer = new LateAgiPeer(Reply, time: new FakeTimeProvider());
        using var context = new ValvedSingleThreadContext();
        using var cts = new CancellationTokenSource();
        var read = peer.Channel.GetDataAsync("f", cancellationToken: cts.Token).AsTask();
        await cts.CancelAsync();
        await read.Awaiting(r => r.WaitAsync(Bound)).Should().ThrowAsync<OperationCanceledException>();

        var blocking = await BlockingCall.OnAsync(context, () => Commands[command].Call(peer.Channel), Bound);

        ShouldHaveCompleted(blocking);
        string.Join('|', Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.MaskFences(peer.Received))
            .Should().Be("GET DATA \"f\"" + ThenFence + "|" + Commands[command].Sent, "one fence, then the call's own command");
    }

    /// <summary>The census behind the rows above: a command added to the channel needs a row.</summary>
    [Fact]
    public void CommandRows_ShouldNameEveryAwaitableMethodOfTheChannel()
    {
        var awaitable = typeof(AgiChannel)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.ReturnType.Name.StartsWith(nameof(ValueTask), StringComparison.Ordinal)
                || m.ReturnType.IsAssignableTo(typeof(Task)))
            .Select(m => m.Name == nameof(AgiChannel.SendCommandAsync) ? $"{m.Name}({m.GetParameters()[0].ParameterType.Name})" : m.Name);

        Commands.Keys.Should().BeEquivalentTo(awaitable);
    }

    [Theory]
    [MemberData(nameof(SendOverloads))]
    public async Task SendCommandAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWaitingItsTurn(string overload)
    {
        await using var peer = new LateAgiPeer(Reply, holdsAnswers: true);
        using var context = new ValvedSingleThreadContext();
        var before = peer.Channel.SendCommandAsync("VERBOSE \"before\"", TestContext.Current.CancellationToken).AsTask();
        before.IsCompleted.Should().BeFalse("premise: the command before holds the turn");

        var blocking = await BlockingCall.OnAsync(context, () =>
        {
            peer.AnswerLate();
            return Commands[overload].Call(peer.Channel);
        }, Bound);

        ShouldHaveCompleted(blocking);
        await before.WaitAsync(Bound, TestContext.Current.CancellationToken);
        peer.Received.Should().Equal(["VERBOSE \"before\"", Commands[overload].Sent], "the blocked call took its turn after the command before");
    }

    [Theory]
    [MemberData(nameof(SendOverloads))]
    public async Task SendCommandAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItAndThePeerIsBehind(string overload)
    {
        await using var peer = new LateAgiPeer(Reply, behind: true);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => Commands[overload].Call(peer.Channel), Bound);

        ShouldHaveCompleted(blocking);
        peer.Received.Should().Equal([Commands[overload].Sent], "the command went out once");
    }

    // ── The public writer and reader ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Writer_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItAndThePeerIsBehind()
    {
        var wire = new Pipe(new PipeOptions(pauseWriterThreshold: 2, resumeWriterThreshold: 1));
        var writer = new FastAgiWriter(wire.Writer);
        var sent = "";
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () =>
        {
            _ = LateAgiPeer.LateAsync(async () =>
            {
                var read = await wire.Reader.ReadAsync();
                sent = Encoding.UTF8.GetString(read.Buffer);
                wire.Reader.AdvanceTo(read.Buffer.End);
            });
            return writer.SendCommandAsync("NOOP").AsTask();
        }, Bound);

        ShouldHaveCompleted(blocking);
        sent.Should().Be("NOOP\n", "the command went out once");
    }

    /// <summary>Each reading method, over bytes that arrive late: the first part, then the rest.</summary>
    [Theory]
    [InlineData("ReadLineAsync", "a li", "ne\n")]
    [InlineData("ReadRequestAsync", "agi_channel: x\n", "\n")]
    [InlineData("TryReadRequestAsync", "agi_channel: x\n", "\n")]
    [InlineData("ReadReplyAsync", "200 res", "ult=0\n")]
    [InlineData("ReadReplyAsync", "520-Invalid command syntax.\n", "520 End of proper usage.\n")]
    public async Task Reader_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt(string method, string first, string rest)
    {
        // The first part of a usage block is there when the call begins, so the wait is the block's own.
        var firstIsThere = first.StartsWith("520-", StringComparison.Ordinal);
        var wire = new Pipe();
        var reader = new FastAgiReader(wire.Reader);
        if (firstIsThere)
            await WriteAsync(wire, first);
        object? result = null;
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () =>
        {
            _ = LateAgiPeer.LateAsync(async () =>
            {
                if (!firstIsThere)
                    await WriteAsync(wire, first);
                await LateAgiPeer.LateAsync(() => WriteAsync(wire, rest));
            });
            return ReadAsync();
        }, Bound);

        ShouldHaveCompleted(blocking);
        result.Should().NotBeNull("the call returns what the stream carried");

        // The test's own await leaves the context too: a resume posted by it would read as the reader's.
        async Task ReadAsync() => result = method switch
        {
            "ReadLineAsync" => await reader.ReadLineAsync().ConfigureAwait(false),
            "ReadRequestAsync" => await reader.ReadRequestAsync().ConfigureAwait(false),
            "TryReadRequestAsync" => await reader.TryReadRequestAsync().ConfigureAwait(false),
            _ => await reader.ReadReplyAsync().ConfigureAwait(false),
        };
    }

    // ── The other side, and the control ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Command_ShouldResumeTheCallersAwaitOnItsContext_WhenAnAsyncCallerAwaitsIt()
    {
        await using var peer = new LateAgiPeer(Reply);
        using var context = new ValvedSingleThreadContext();

        var onContext = await BlockingCall.AwaiterResumesOnAsync(context, () => peer.Channel.GetVariableAsync("v").AsTask(), Bound);

        context.Close();
        onContext.Should().BeTrue("the caller's own await resumes on the context it awaited from");
    }

    [Fact]
    public async Task Command_ShouldComplete_WhenAThreadWithoutAContextBlocksOnIt()
    {
        await using var peer = new LateAgiPeer(Reply);

        var blocking = await BlockingCall.WithoutAContextAsync(() => peer.Channel.GetVariableAsync("v").AsTask(), Bound);

        blocking.Should().Be(new BlockingCall(Done: true, PostedWhileBlocked: false, BlockingCall.Returned));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────

    private static string Reply(string command) =>
        Verbara.Sdk.Tests.Shared.Agi.AgiExecCapture.FenceTextOf(command) is { } fence ? $"200 result=1 ({fence})"
        : command.StartsWith("GET VARIABLE", StringComparison.Ordinal) || command.StartsWith("GET FULL VARIABLE", StringComparison.Ordinal)
            || command.StartsWith("DATABASE GET", StringComparison.Ordinal)
            ? "200 result=1 (value)"
        : command.StartsWith("RECEIVE TEXT", StringComparison.Ordinal) ? "200 result=-1"
        : command.StartsWith("SPEECH RECOGNIZE", StringComparison.Ordinal) ? "200 result=1 (timeout) endpos=0"
            : "200 result=1";

    private static async Task WriteAsync(Pipe wire, string text) =>
        await wire.Writer.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));

    private static void ShouldHaveCompleted(BlockingCall blocking)
    {
        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the call completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the call needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(BlockingCall.Returned);
        }
    }
}
