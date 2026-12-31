using System.IO.Pipelines;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;
using KeepingLogger = Verbara.Sdk.Agi.Tests.Server.AgiChannelFencedCommandTests.KeepingLogger;
using LivePeer = Verbara.Sdk.Agi.Tests.Server.AgiChannelFencedReadTests.LivePeer;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// The call after a cancelled digits read (<see cref="AgiChannel.GetDataAsync"/>, or a <see cref="GetDataCommand"/> through
/// the typed overload): before its own command it sends a fence and drops every line up to the echo of the last fence it
/// sent, so no reply Asterisk still owed is read as its own. It waits 250 ms for the first echo and 5 s for that of a second
/// fence, on a clock the tests move by hand. The replies come from sessions a real Asterisk had with a server that did the
/// same (Recordings/agi-exec-reply/README.md, "A digits read cancelled, then a fence"); a test that writes its own says so.
/// </summary>
public sealed class AgiChannelDigitsResyncTests
{
    // Written out, not read from the channel: these tests pin the two limits.
    private static readonly TimeSpan FirstLimit = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SecondLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan OneTick = TimeSpan.FromTicks(1);

    // Real time. Bounds what must happen, so a channel that does not do it fails on the assertion instead of hanging.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    // Real time. How long a test watches for a command that must not be sent.
    private static readonly TimeSpan Watch = TimeSpan.FromMilliseconds(100);

    private const string OwnCommand = "GET VARIABLE \"CELLTWO\"";
    private const string OwnReply = "200 result=1 (two)\n";

    private static readonly string FirstFence = new('0', 32);
    private static readonly string SecondFence = new('1', 32);

    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    public static TheoryData<string, string> ByVersion(params string[] kinds)
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in kinds)
            foreach (var version in AgiExecCapture.Versions)
                data.Add(kind, version);
        return data;
    }

    // ── The fence goes first ────────────────────────────────────────────────────────────────────────

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(ByVersion), new object[] { new[] { "during-prompt", "during-wait" } })]
    public async Task NextCall_ShouldSendTheFenceBeforeItsCommand_WhenADigitsReadWasCancelled(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = await AgiExecCapture.CancelledReadLinesAsync(kind, version, ct);
        var peer = new LivePeer(time: new FakeTimeProvider());
        await CancelADigitsReadAsync(peer, ct);

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        var fence = await FenceBeforeTheCommandAsync(peer, next, ct);
        await ShouldSendNothingAsync(peer, "the call's own command waits for the echo", ct);
        await peer.SendAsync(lines[0].Replace(FirstFence, fence, StringComparison.Ordinal), ct);

        (await ItsOwnValueAsync(peer, next, lines[^1], ct)).Should().Be("two");
    }

    /// <summary>Each way a digits read is sent, and each sender the next call can go through.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(false, "NOOP")]
    [InlineData(false, "ANSWER")]
    [InlineData(true, "NOOP")]
    [InlineData(true, "ANSWER")]
    public async Task NextCall_ShouldSendTheFenceOnce_WhenACommandFollowsACancelledDigitsRead(bool typedRead, string command)
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer(time: new FakeTimeProvider());
        await CancelADigitsReadAsync(peer, ct, typedRead);

        var next = command == "ANSWER"
            ? peer.Channel.SendCommandAsync(new AnswerCommand(), ct).AsTask()
            : peer.Channel.SendCommandAsync(command, ct).AsTask();
        var fence = await FenceBeforeTheCommandAsync(peer, next, ct);
        await ShouldSendNothingAsync(peer, "the call's own command waits for the echo", ct);
        await EchoAsync(peer, fence, ct);
        (await peer.CommandWithinAsync(Limit, ct)).Should().Be(command);
        await peer.SendAsync("200 result=7\n", ct);
        (await next).Result.Should().Be("7");

        var third = peer.Channel.SendCommandAsync("VERBOSE \"third\"", ct).AsTask();
        (await peer.CommandWithinAsync(Limit, ct)).Should().Be("VERBOSE \"third\"", "the channel is in step: a third call sends no such fence");
        await peer.SendAsync("200 result=1\n", ct);
        await third;
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task NextCall_ShouldReadItsOwnDigits_WhenADigitsReadFollowsACancelledOne(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = await AgiExecCapture.CancelledReadLinesAsync("after-keys", version, ct);
        var peer = new LivePeer(time: new FakeTimeProvider());
        await CancelADigitsReadAsync(peer, ct);

        var next = peer.Channel.GetDataAsync("", 600, 4, ct).AsTask();
        var fence = await FenceBeforeTheCommandAsync(peer, next, ct);
        await peer.SendAsync(lines[0].Replace(FirstFence, fence, StringComparison.Ordinal), ct);
        (await peer.CommandWithinAsync(Limit, ct)).Should().Be("GET DATA \"\" 600 4");
        await peer.SendAsync(lines[1], ct);
        await EchoAsync(peer, await AgiChannelFencedCommandTests.ShouldSendTheFenceAsync(peer, ct), ct);

        (await next).Should().Be(new AgiDigitsResult("3", true));
    }

    [Fact(Timeout = 30_000)]
    public async Task NextCall_ShouldReadToTheNewEcho_WhenTheDigitsReadWasCancelledWaitingForItsOwn()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer(time: new FakeTimeProvider());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var read = peer.Channel.GetDataAsync("beep", cancellationToken: cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        await peer.SendAsync("200 result=12 (timeout)\n", ct);
        var readsFence = await AgiChannelFencedCommandTests.ShouldSendTheFenceAsync(peer, ct);
        await cts.CancelAsync();
        await ShouldHaveBeenCancelledAsync(read, cts.Token);

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        var fence = await FenceBeforeTheCommandAsync(peer, next, ct);
        fence.Should().NotBe(readsFence);
        await EchoAsync(peer, readsFence, ct);
        await ShouldSendNothingAsync(peer, "the echo of the cancelled read's fence is not the one awaited", ct);
        await EchoAsync(peer, fence, ct);

        (await ItsOwnValueAsync(peer, next, OwnReply, ct)).Should().Be("two");
    }

    /// <summary>The read is cancelled inside the write of its command, which was handed over.</summary>
    [Fact(Timeout = 30_000)]
    public async Task NextCall_ShouldSendTheFenceFirst_WhenTheDigitsReadIsCancelledDuringItsFlush()
    {
        var ct = TestContext.Current.CancellationToken;
        HeldWriter? writer = null;
        var peer = new LivePeer(time: new FakeTimeProvider(), wrapWriter: inner => writer = new HeldWriter(inner) { Held = true });
        await CancelADigitsReadAsync(peer, ct);
        writer!.Held = false;

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        await EchoAsync(peer, await FenceBeforeTheCommandAsync(peer, next, ct), ct);

        (await ItsOwnValueAsync(peer, next, OwnReply, ct)).Should().Be("two");
    }

    /// <summary>A control: nothing was handed over, so nothing is owed and no fence is sent.</summary>
    [Fact(Timeout = 30_000)]
    public async Task NextCall_ShouldSendItsCommandAtOnce_WhenTheDigitsReadWasCancelledBeforeItWasWritten()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var peer = new LivePeer(new CancelWhenSendingLogger(cts), time: new FakeTimeProvider());
        await ShouldHaveBeenCancelledAsync(peer.Channel.GetDataAsync("beep", cancellationToken: cts.Token).AsTask(), cts.Token);

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();

        (await ItsOwnValueAsync(peer, next, OwnReply, ct)).Should().Be("two");
    }

    // ── Two callers ─────────────────────────────────────────────────────────────────────────────────

    [Fact(Timeout = 30_000)]
    public async Task WaitingCall_ShouldSendTheFenceFirst_WhenTheDigitsReadBeforeItIsCancelled()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer(time: new FakeTimeProvider());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var read = peer.Channel.GetDataAsync("beep", cancellationToken: cts.Token).AsTask();
        await peer.NextCommandAsync(ct);
        var waiting = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        await ShouldSendNothingAsync(peer, "the second caller waits its turn", ct);
        await cts.CancelAsync();
        await ShouldHaveBeenCancelledAsync(read, cts.Token);

        var fence = await FenceBeforeTheCommandAsync(peer, waiting, ct);
        await ShouldSendNothingAsync(peer, "the waiting call's own command waits for the echo", ct);
        await EchoAsync(peer, fence, ct);

        (await ItsOwnValueAsync(peer, waiting, OwnReply, ct)).Should().Be("two");
    }

    [Fact(Timeout = 30_000)]
    public async Task ConcurrentCalls_ShouldSendOneFenceAndEachReadItsOwnReply_WhenTwoFollowACancelledDigitsRead()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer(time: new FakeTimeProvider());
        await CancelADigitsReadAsync(peer, ct);

        var first = peer.Channel.SendCommandAsync("NOOP", ct).AsTask();
        var second = peer.Channel.SendCommandAsync("ANSWER", ct).AsTask();
        var fence = await FenceBeforeTheCommandAsync(peer, first, ct);
        await ShouldSendNothingAsync(peer, "the turn is held until the echo, so neither call's command goes out", ct);
        await EchoAsync(peer, fence, ct);
        (await peer.CommandWithinAsync(Limit, ct)).Should().Be("NOOP");
        await ShouldSendNothingAsync(peer, "the second call waits for the first one's reply", ct);
        await peer.SendAsync("200 result=1\n", ct);
        (await peer.CommandWithinAsync(Limit, ct)).Should().Be("ANSWER", "the channel is in step, so the second call sends no fence");
        await peer.SendAsync("200 result=2\n", ct);

        ((await first).Result, (await second).Result).Should().Be(("1", "2"));
    }

    // ── What comes before the echo is dropped ───────────────────────────────────────────────────────

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(ByVersion), new object[] { new[] { "late-timeout", "late-digits" } })]
    public async Task NextCall_ShouldDropTheReplyThatCameAnyway_WhenADigitsReadWasCancelled(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = await AgiExecCapture.CancelledReadLinesAsync(kind, version, ct);

        var (value, hangup, log) = await ReadAfterAsync(fence => string.Concat(lines[..^1]).Replace(FirstFence, fence, StringComparison.Ordinal), OwnReply, ct);

        (value, hangup).Should().Be(("two", false));
        log.Should().NotContain(e => e.Contains(lines[0].TrimEnd('\n'), StringComparison.Ordinal), "a dropped line is not logged");
    }

    /// <summary>Written for the test: forms the sessions do not hold.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData("200 result=1\n2 (timeout)\n{FENCE}\n", "2 (timeout)")] // digits holding a line feed
    [InlineData("200 result=1\n200 result=9\n{FENCE}\n", "result=9")] // the same, forging a reply
    [InlineData("200 result=1\r\n200 result=9\r\n{FENCE}\r\n", "result=9")]
    [InlineData("520-Invalid command syntax.  Proper usage follows:\n200 result=9\n520 End of proper usage.\n{FENCE}\n", "result=9")]
    [InlineData("200 result=9{FENCE}\n", "result=9")] // text glued to the echo
    public async Task NextCall_ShouldDropEveryLineBeforeTheEcho_WhenTheLateReplyIsNotOneLine(string replies, string dropped)
    {
        var ct = TestContext.Current.CancellationToken;

        var (value, hangup, log) = await ReadAfterAsync(fence => replies.Replace("{FENCE}", $"200 result=1 ({fence})", StringComparison.Ordinal), OwnReply, ct);

        (value, hangup).Should().Be(("two", false));
        log.Should().NotContain(e => e.Contains(dropped, StringComparison.Ordinal), "a dropped line is not logged");
    }

    /// <summary>
    /// A value read after a cancelled digits read, whose fence the peer answers with <paramref name="beforeTheReply"/> of
    /// its number: the value, whether a hang-up was recorded, and every log entry.
    /// </summary>
    private static async Task<(string? Value, bool Hangup, IReadOnlyCollection<string> Log)> ReadAfterAsync(
        Func<string, string> beforeTheReply, string reply, CancellationToken ct)
    {
        var logger = new KeepingLogger();
        var peer = new LivePeer(logger, time: new FakeTimeProvider());
        await CancelADigitsReadAsync(peer, ct);

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        await peer.SendAsync(beforeTheReply(await FenceBeforeTheCommandAsync(peer, next, ct)), ct);

        var value = await ItsOwnValueAsync(peer, next, reply, ct);
        return (value, peer.Channel.HangupNoticeReceived, logger.Entries);
    }

    // ── A command that is refused ───────────────────────────────────────────────────────────────────

    [Theory(Timeout = 30_000)]
    [InlineData("a line break")]
    [InlineData("a NUL")]
    [InlineData("too long")]
    public async Task NextCall_ShouldThrowAndSendNothing_WhenItsOwnCommandIsRefused(string why)
    {
        var ct = TestContext.Current.CancellationToken;
        var command = why switch { "a line break" => "NOOP\nNOOP", "a NUL" => "NOOP\0", _ => "NOOP " + new string('x', 8191) };
        var peer = new LivePeer(time: new FakeTimeProvider());
        await CancelADigitsReadAsync(peer, ct);

        var refused = async () => await peer.Channel.SendCommandAsync(command, ct).AsTask().WaitAsync(Limit, ct);
        await refused.Should().ThrowExactlyAsync<ArgumentException>();
        await ShouldSendNothingAsync(peer, "a refused command sends no fence either", ct);

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        await EchoAsync(peer, await FenceBeforeTheCommandAsync(peer, next, ct), ct);
        (await ItsOwnValueAsync(peer, next, OwnReply, ct)).Should().Be("two");
    }

    // ── The second fence ────────────────────────────────────────────────────────────────────────────

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Versions))]
    public async Task NextCall_ShouldSendASecondFenceAndReadToItsEcho_WhenNoEchoComesAndTheReplyIsAhead(string version)
    {
        var ct = TestContext.Current.CancellationToken;

        var value = await ReadOverTwoFencesAsync(await AgiExecCapture.CancelledReadLinesAsync("stalled", version, ct), ct);

        value.Should().Be("two", "its command went out after the second echo, so it read its own reply");
    }

    /// <summary>The same lines without the reply ahead of the two echoes: written for the test.</summary>
    [Fact(Timeout = 30_000)]
    public async Task NextCall_ShouldSendASecondFenceAndReadToItsEcho_WhenNoEchoComes()
    {
        var ct = TestContext.Current.CancellationToken;

        var value = await ReadOverTwoFencesAsync([$"200 result=1 ({FirstFence})\n", $"200 result=1 ({SecondFence})\n", OwnReply], ct);

        value.Should().Be("two", "its command went out after the second echo, so it read its own reply");
    }

    /// <summary>
    /// Sends no echo for the first limit, then every line up to the first fence's echo, and the second one's only near the
    /// end of the second limit. Returns the value the call read.
    /// </summary>
    private static async Task<string?> ReadOverTwoFencesAsync(string[] lines, CancellationToken ct)
    {
        var time = new FakeTimeProvider();
        var peer = new LivePeer(time: time);
        await CancelADigitsReadAsync(peer, ct);

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        var first = await FenceBeforeTheCommandAsync(peer, next, ct);
        time.Advance(FirstLimit - OneTick);
        await ShouldSendNothingAsync(peer, "the first limit has not passed", ct);
        time.Advance(OneTick);
        var second = await FenceBeforeTheCommandAsync(peer, next, ct);
        second.Should().NotBe(first, "each fence has its own number");

        await peer.SendAsync(string.Concat(lines[..^2]).Replace(FirstFence, first, StringComparison.Ordinal), ct);
        await ShouldSendNothingAsync(peer, "the echo of the first fence does not release the command: the second one's is still to come", ct);
        time.Advance(SecondLimit - OneTick);
        await ShouldSendNothingAsync(peer, "nor does the rest of the wait", ct);
        await peer.SendAsync(lines[^2].Replace(SecondFence, second, StringComparison.Ordinal), ct);

        return await ItsOwnValueAsync(peer, next, lines[^1], ct);
    }

    // ── No confirmation ─────────────────────────────────────────────────────────────────────────────

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)] // neither fence's write completes: the limits cover the writes
    public async Task NextCall_ShouldRefuseForGood_WhenTheSecondFenceIsNotEchoed(bool writesHeld)
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        HeldWriter? writer = null;
        var peer = new LivePeer(time: time, wrapWriter: inner => writer = new HeldWriter(inner));
        await CancelADigitsReadAsync(peer, ct);
        writer!.Held = writesHeld;

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        await FenceBeforeTheCommandAsync(peer, next, ct);
        time.Advance(FirstLimit);
        var second = await FenceBeforeTheCommandAsync(peer, next, ct);
        time.Advance(SecondLimit - OneTick);
        await Task.WhenAny(next, Task.Delay(Watch, ct)); // fence-allow: GUARD-TIMEOUT — a call that goes on waiting shows only as not ending in a bounded wait
        next.IsCompleted.Should().BeFalse("the second limit has not passed");
        time.Advance(OneTick);

        await ShouldRefuseAsync(next, ct);
        writer.Held = false;
        await EchoAsync(peer, second, ct);
        await ShouldRefuseAsync(peer.Channel.SendCommandAsync("NOOP", ct).AsTask(), ct);
        await ShouldRefuseAsync(peer.Channel.SendCommandAsync(new AnswerCommand(), ct).AsTask(), ct);
        await ShouldSendNothingAsync(peer, "a channel that was not confirmed sends no more commands, an echo that comes too late included", ct);
    }

    /// <summary>The late reply is written for the test.</summary>
    [Fact(Timeout = 30_000)]
    public async Task NextCall_ShouldRefuseWithoutQuotingTheDroppedReply_WhenALateReplyComesAndNoEcho()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var logger = new KeepingLogger();
        var peer = new LivePeer(logger, sendWaitsUntilRead: true, time: time);
        await CancelADigitsReadAsync(peer, ct);

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        await FenceBeforeTheCommandAsync(peer, next, ct);
        await peer.SendAsync("200 result=12 (timeout)\n", ct).WaitAsync(Limit, ct); // returns once the channel read it
        time.Advance(FirstLimit);
        await FenceBeforeTheCommandAsync(peer, next, ct);
        time.Advance(SecondLimit);

        string[] said =
        [
            await ShouldRefuseAsync(next, ct),
            await ShouldRefuseAsync(peer.Channel.SendCommandAsync("NOOP", ct).AsTask(), ct),
            .. logger.Entries,
        ];
        said.Should().NotContain(text => text.Contains("12", StringComparison.Ordinal) || text.Contains("(timeout)", StringComparison.Ordinal));
    }

    [Theory(Timeout = 30_000)]
    [InlineData("closed", false)]
    [InlineData("closed", true)]
    [InlineData("failed", false)]
    [InlineData("failed", true)]
    [InlineData("reset", false)]
    [InlineData("write failed", false)]
    [InlineData("write reset", false)]
    public async Task NextCall_ShouldThrowHangup_WhenTheConnectionEndsBeforeTheEcho(string end, bool afterTheSecondFence)
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var peer = new LivePeer(time: time);
        await CancelADigitsReadAsync(peer, ct);
        Exception? failure = end switch
        {
            "closed" => null,
            "reset" or "write reset" => new SocketException((int)SocketError.ConnectionReset),
            _ => new IOException("the connection failed"),
        };
        var failsTheWrite = end.StartsWith("write", StringComparison.Ordinal);
        if (failsTheWrite)
            peer.FailCommands(failure!);

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        if (!failsTheWrite)
        {
            await FenceBeforeTheCommandAsync(peer, next, ct);
            if (afterTheSecondFence)
            {
                time.Advance(FirstLimit);
                await FenceBeforeTheCommandAsync(peer, next, ct);
            }

            await peer.EndAsync(failure);
        }

        var call = async () => await next.WaitAsync(Limit, ct);
        (await call.Should().ThrowExactlyAsync<AgiHangupException>()).Which.InnerException.Should().BeSameAs(failure);
        await ShouldRefuseAsync(peer.Channel.SendCommandAsync("NOOP", ct).AsTask(), ct, "the connection closed");
        if (!failsTheWrite)
            await ShouldSendNothingAsync(peer, "neither command was sent", ct);
    }

    /// <summary>
    /// An error that is not the connection's leaves the channel unconfirmed all the same, and the refusal does not say that
    /// Asterisk was late: no limit passed.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task NextCall_ShouldRethrowAndRefuseForGood_WhenTheReadFailsWithAnotherError()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new LivePeer(time: new FakeTimeProvider());
        await CancelADigitsReadAsync(peer, ct);
        var failure = new InvalidOperationException("another error");

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        await FenceBeforeTheCommandAsync(peer, next, ct);
        await peer.EndAsync(failure);

        var call = async () => await next.WaitAsync(Limit, ct);
        (await call.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        var said = await ShouldRefuseAsync(peer.Channel.SendCommandAsync("NOOP", ct).AsTask(), ct, "an error stopped the channel");
        said.Should().NotContain("in time");
    }

    // ── The call that resynchronises is cancelled ───────────────────────────────────────────────────

    [Theory(Timeout = 30_000)]
    [InlineData(0)] // the token is cancelled before the call
    [InlineData(1)] // after its first fence
    [InlineData(2)] // after its second fence
    public async Task CallAfter_ShouldStartAgain_WhenTheResynchronisingCallIsCancelled(int fencesSent)
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var peer = new LivePeer(time: time);
        await CancelADigitsReadAsync(peer, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (fencesSent == 0)
            await cts.CancelAsync();

        var cancelled = peer.Channel.SendCommandAsync("NOOP", cts.Token).AsTask();
        var earlier = new List<string>();
        for (var i = 0; i < fencesSent; i++)
        {
            if (i > 0)
                time.Advance(FirstLimit);
            earlier.Add(await FenceBeforeTheCommandAsync(peer, cancelled, ct));
        }

        await cts.CancelAsync();
        await ShouldHaveBeenCancelledAsync(cancelled, cts.Token);

        var next = peer.Channel.GetVariableAsync("CELLTWO", ct).AsTask();
        var fence = await FenceBeforeTheCommandAsync(peer, next, ct);
        earlier.Should().NotContain(fence);
        foreach (var old in earlier)
            await EchoAsync(peer, old, ct);
        await ShouldSendNothingAsync(peer, "only the echo of this call's own fence releases its command", ct);
        await EchoAsync(peer, fence, ct);

        (await ItsOwnValueAsync(peer, next, OwnReply, ct)).Should().Be("two");
    }

    // ── A hang-up around the echo ───────────────────────────────────────────────────────────────────

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(ByVersion), new object[] { new[] { "hangup-before-echo", "hangup-after-echo" } })]
    public async Task NextCall_ShouldRecordTheHangup_WhenItComesAroundTheEcho(string kind, string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var lines = await AgiExecCapture.CancelledReadLinesAsync(kind, version, ct);
        lines.Should().Contain("HANGUP\n", "premise: the session holds the notice");

        var (value, hangup, _) = await ReadAfterAsync(
            fence => string.Concat(lines[..^1]).Replace(FirstFence, fence, StringComparison.Ordinal), lines[^1], ct);

        (value, hangup).Should().Be(("two", true));
    }

    /// <summary>Written for the test: the sessions hold no <c>511</c>.</summary>
    [Fact(Timeout = 30_000)]
    public async Task NextCall_ShouldRecordTheHangup_WhenTheLateReplyIsADeadChannels()
    {
        var ct = TestContext.Current.CancellationToken;

        var (value, hangup, _) = await ReadAfterAsync(
            fence => $"511 Command Not Permitted on a dead channel or intercept routine\n200 result=1 ({fence})\n", OwnReply, ct);

        (value, hangup).Should().Be(("two", true));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A digits read whose command the peer received, cancelled while the peer holds its reply: it throws at once, with the
    /// caller's own token, and sends nothing more.
    /// </summary>
    private static async Task CancelADigitsReadAsync(LivePeer peer, CancellationToken ct, bool typed = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task read = typed
            ? peer.Channel.SendCommandAsync(new GetDataCommand { File = "beep", Timeout = 5000, MaxDigits = 4 }, cts.Token).AsTask()
            : peer.Channel.GetDataAsync("beep", 5000, 4, cts.Token).AsTask();
        (await peer.CommandWithinAsync(Limit, ct)).Should().Be("GET DATA \"beep\" 5000 4");
        await cts.CancelAsync();
        await ShouldHaveBeenCancelledAsync(read, cts.Token);
    }

    private static async Task ShouldHaveBeenCancelledAsync(Task call, CancellationToken token)
    {
        var wait = async () => await call.WaitAsync(Limit, CancellationToken.None);
        (await wait.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(token);
    }

    /// <summary>The number of the fence <paramref name="call"/> must send before anything else.</summary>
    private static async Task<string> FenceBeforeTheCommandAsync(LivePeer peer, Task call, CancellationToken ct)
    {
        var command = await peer.CommandWithinAsync(Limit, ct);
        return AgiExecCapture.FenceTextOf(command ?? "")
            ?? throw new Xunit.Sdk.XunitException(
                $"The call must send a fence before its own command, but it sent {command ?? "nothing"}; the call: {call.Status}, {call.Exception?.InnerException?.Message}");
    }

    private static Task EchoAsync(LivePeer peer, string fence, CancellationToken ct) => peer.SendAsync($"200 result=1 ({fence})\n", ct);

    private static async Task ShouldSendNothingAsync(LivePeer peer, string because, CancellationToken ct) =>
        (await peer.CommandWithinAsync(Watch, ct)).Should().BeNull(because);

    /// <summary>What the next call's own read returns: its command goes out now, and <paramref name="reply"/> answers it.</summary>
    private static async Task<string?> ItsOwnValueAsync(LivePeer peer, Task<string?> next, string reply, CancellationToken ct)
    {
        (await peer.CommandWithinAsync(Limit, ct)).Should().Be(OwnCommand);
        await peer.SendAsync(reply, ct);
        await EchoAsync(peer, await AgiChannelFencedCommandTests.ShouldSendTheFenceAsync(peer, ct), ct);
        return await next.WaitAsync(Limit, ct);
    }

    /// <summary>The call throws that the channel is out of step after a cancelled digits read; returns the message.</summary>
    private static async Task<string> ShouldRefuseAsync(Task call, CancellationToken ct, string cause = "did not confirm in time")
    {
        var refused = async () => await call.WaitAsync(Limit, ct);
        return (await refused.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should()
            .Contain("out of step").And.Contain("a digits read").And.Contain(cause).And.Subject!;
    }

    /// <summary>Cancels a caller's token once the channel says it is sending a command, before the command is written.</summary>
    private sealed class CancelWhenSendingLogger(CancellationTokenSource caller) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("Sending:", StringComparison.Ordinal))
                caller.Cancel();
        }
    }

    /// <summary>
    /// A writer whose flushes, while <see cref="Held"/>, reach the wire and never return to the caller, who can only cancel
    /// the wait, as a socket write that does not complete.
    /// </summary>
    private sealed class HeldWriter(PipeWriter inner) : PipeWriter
    {
        private volatile bool _held;

        public bool Held { get => _held; set => _held = value; }

        public override void Advance(int bytes) => inner.Advance(bytes);

        public override void CancelPendingFlush() => inner.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);

        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);

        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            var result = await inner.FlushAsync(cancellationToken);
            if (_held)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // fence-allow: GUARD-TIMEOUT — ends with the token of the write
            return result;
        }
    }
}
