using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Threading.Channels;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Tests.Shared.Agi;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// An <see cref="AgiChannel"/> runs one command at a time: a caller that sends while another command is still waiting
/// for its reply waits its turn, so Asterisk never receives a command while it owes a reply, and each caller reads its
/// own reply. Asterisk itself reads the next command while one runs: a command sent while <c>STREAM FILE</c> plays cuts
/// the playback, and the <c>STREAM FILE</c> gets no result line. The replies to <c>GET VARIABLE</c> are the lines a real
/// Asterisk sent (Recordings/agi-exec-reply/README.md); the peer answers in the order the commands arrived, as Asterisk
/// does.
/// </summary>
public sealed class AgiChannelOneCommandAtATimeTests
{
    /// <summary>Bounds every wait on the channel, so a call that never completes fails the test instead of hanging it.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>The reply Asterisk sends to a <c>STREAM FILE</c> that played to its end.</summary>
    private const string StreamFileReply = "200 result=0 endpos=800";

    /// <summary>The reply Asterisk sent to <c>CHANNEL STATUS</c> once the channel had hung up (Recordings/agi-exec-reply/README.md).</summary>
    private const string DeadChannelReply = "511 Command Not Permitted on a dead channel or intercept routine";

    /// <summary>A reply to <c>ANSWER</c>, written for the test.</summary>
    private const string AnswerReply = "200 result=0";

    private const string PlayCommand = "STREAM FILE beep \"\"";

    /// <summary>A <c>GOSUB</c> sent as a raw line, whose reply is the interim line and the final one.</summary>
    private const string GosubLine = "GOSUB sub s 1";

    /// <summary>A read sent as a raw line, whose reply's value holds a line feed.</summary>
    private const string LineFeedRead = "GET VARIABLE V_NL";

    private static readonly string[] FourNames = ["V_CLOSE", "V_PAREN", "V_ZERO", "V_UNSET"];

    /// <summary>A value read's fence as <see cref="AgiExecCapture.MaskFences"/> writes it.</summary>
    private const string FenceSent = "GET FULL VARIABLE \"<N>\"";

    public static TheoryData<string> Versions() => new(AgiExecCapture.Versions);

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldEachReturnItsOwnValue_WhenASecondCallerSendsWhileTheFirstIsStillFlushing(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(version, ct);
        var flushGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = peer.Channel(new FirstFlushHeldWriter(peer.CommandWriter, flushGate.Task));

        // The first command is on the wire and answered, but its caller is still inside its flush (a slow socket).
        var first = channel.GetVariableAsync("V_CLOSE", ct).AsTask();
        await peer.WhenAnsweredAsync(1).WaitAsync(Limit, ct);
        var second = channel.GetVariableAsync("V_PAREN", ct).AsTask();
        flushGate.SetResult();

        (await first.WaitAsync(Limit, ct)).Should().Be("a)b", "the first caller reads the reply to its own command");
        (await second.WaitAsync(Limit, ct)).Should().Be("(x)", "the second caller reads the reply to its own command");
        peer.Received.Should().Equal("GET VARIABLE \"V_CLOSE\"", FenceSent, "GET VARIABLE \"V_PAREN\"", FenceSent);
        await peer.StopAsync();
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task GetVariableAsync_ShouldEachReturnItsOwnValue_WhenFourCallersReadAtOnce(string version)
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(version, ct);
        var channel = peer.Channel();

        var reads = FourNames
            .Select(name => channel.GetVariableAsync(name, ct).AsTask())
            .ToArray();
        var values = await Task.WhenAll(reads).WaitAsync(Limit, ct);

        values.Should().Equal("a)b", "(x)", "0", null);
        peer.CommandsReceivedWhileOneWasUnanswered.Should().Be(0, "a command is sent only once the one before it is answered");
        await peer.StopAsync();
    }

    [Fact]
    public async Task SendCommandAsync_ShouldSendTheNextCommandOnlyOnceTheFileEnds_WhenACallerSendsWhileAFilePlays()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(AgiExecCapture.Versions[0], ct, holds: PlayCommand);
        var channel = peer.Channel();

        var play = channel.SendCommandAsync(PlayCommand, ct).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var read = channel.GetVariableAsync("V_CLOSE", ct).AsTask();
        peer.ReleaseHeldReply();

        (await play.WaitAsync(Limit, ct)).RawLine.Should().Be(StreamFileReply, "the file played to its end");
        (await read.WaitAsync(Limit, ct)).Should().Be("a)b");
        peer.CommandsReceivedWhileOneWasUnanswered.Should().Be(0, "a command sent while the file plays would cut the playback");
        peer.Received.Should().Equal(PlayCommand, "GET VARIABLE \"V_CLOSE\"", FenceSent);
        await peer.StopAsync();
    }

    [Fact]
    public async Task SendCommandAsync_ShouldWaitItsTurn_WhenACommandObjectIsSentWhileAFilePlays()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(
            AgiExecCapture.Versions[0], ct, holds: PlayCommand, extra: ("ANSWER", AnswerReply));
        var channel = peer.Channel();

        var play = channel.SendCommandAsync(PlayCommand, ct).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var answer = channel.SendCommandAsync(new AnswerCommand(), ct).AsTask();
        peer.ReleaseHeldReply();

        (await play.WaitAsync(Limit, ct)).RawLine.Should().Be(StreamFileReply);
        (await answer.WaitAsync(Limit, ct)).RawLine.Should().Be(AnswerReply);
        peer.CommandsReceivedWhileOneWasUnanswered.Should().Be(0);
        await peer.StopAsync();
    }

    [Fact]
    public async Task GetVariableAsync_ShouldWaitItsTurn_WhenACommandObjectIsStillWaitingForItsReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(
            AgiExecCapture.Versions[0], ct, holds: "ANSWER", extra: ("ANSWER", AnswerReply));
        var channel = peer.Channel();

        var answer = channel.SendCommandAsync(new AnswerCommand(), ct).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var read = channel.GetVariableAsync("V_CLOSE", ct).AsTask();
        peer.ReleaseHeldReply();

        (await answer.WaitAsync(Limit, ct)).RawLine.Should().Be(AnswerReply);
        (await read.WaitAsync(Limit, ct)).Should().Be("a)b");
        peer.CommandsReceivedWhileOneWasUnanswered.Should().Be(0);
        await peer.StopAsync();
    }

    [Fact]
    public async Task GetVariableAsync_ShouldThrowAndSendNothing_WhenCancelledWhileWaitingItsTurn()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(AgiExecCapture.Versions[0], ct, holds: PlayCommand);
        var channel = peer.Channel();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var play = channel.SendCommandAsync(PlayCommand, ct).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var read = channel.GetVariableAsync("V_PAREN", waiting.Token).AsTask();
        await waiting.CancelAsync();

        var act = async () => await read.WaitAsync(Limit, ct);
        await act.Should().ThrowAsync<OperationCanceledException>();
        peer.ReleaseHeldReply();
        (await play.WaitAsync(Limit, ct)).RawLine.Should().Be(StreamFileReply);
        (await channel.GetVariableAsync("V_CLOSE", ct).AsTask().WaitAsync(Limit, ct))
            .Should().Be("a)b", "a caller cancelled before its turn sent nothing, so the channel stays in step");
        peer.Received.Should().Equal(PlayCommand, "GET VARIABLE \"V_CLOSE\"", FenceSent);
        await peer.StopAsync();
    }

    [Fact]
    public async Task GetVariableAsync_ShouldThrowAndSendNothing_WhenTheTokenIsCancelledBeforeTheCall()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(AgiExecCapture.Versions[0], ct);
        var channel = peer.Channel();

        var act = async () => await channel.GetVariableAsync("V_PAREN", new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await channel.GetVariableAsync("V_CLOSE", ct).AsTask().WaitAsync(Limit, ct)).Should().Be("a)b");
        peer.Received.Should().Equal("GET VARIABLE \"V_CLOSE\"", FenceSent);
        await peer.StopAsync();
    }

    [Fact]
    public async Task GetVariableAsync_ShouldThrowAndSendNothing_WhenCancelledJustAfterItsTurnComes()
    {
        // The channel logs the command once the turn is its own and before it writes; the logger cancels the caller's
        // token there, which is the instant between getting the turn and writing. The command must not be left in the
        // writer to go out with the next caller's.
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(AgiExecCapture.Versions[0], ct, holds: PlayCommand);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hook = new CancelOnSendingLogger("GET VARIABLE \"V_PAREN\"", caller);
        var channel = peer.Channel(logger: hook);

        var play = channel.SendCommandAsync(PlayCommand, ct).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var read = channel.GetVariableAsync("V_PAREN", caller.Token).AsTask();
        peer.ReleaseHeldReply();

        (await play.WaitAsync(Limit, ct)).RawLine.Should().Be(StreamFileReply);
        var act = async () => await read.WaitAsync(Limit, ct);
        await act.Should().ThrowAsync<OperationCanceledException>();
        hook.Cancelled.Should().BeTrue("the token was cancelled after the turn came, not before");
        (await channel.GetVariableAsync("V_CLOSE", ct).AsTask().WaitAsync(Limit, ct))
            .Should().Be("a)b", "a caller cancelled before it wrote sent nothing, so the channel stays in step");
        peer.Received.Should().Equal(PlayCommand, "GET VARIABLE \"V_CLOSE\"", FenceSent);
        peer.CommandsReceivedWhileOneWasUnanswered.Should().Be(0);
        await peer.StopAsync();
    }

    [Fact]
    public async Task SendCommandAsync_ShouldGiveTheNextCallerItsTurn_WhenTheCallerBeforeItThrowsForALineBreak()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(AgiExecCapture.Versions[0], ct, holds: PlayCommand);
        var channel = peer.Channel();

        var play = channel.SendCommandAsync(PlayCommand, ct).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var broken = channel.SendCommandAsync("GET VARIABLE A\nB", ct).AsTask();
        var read = channel.GetVariableAsync("V_CLOSE", ct).AsTask();
        peer.ReleaseHeldReply();

        (await play.WaitAsync(Limit, ct)).RawLine.Should().Be(StreamFileReply);
        var act = async () => await broken.WaitAsync(Limit, ct);
        await act.Should().ThrowAsync<ArgumentException>();
        (await read.WaitAsync(Limit, ct)).Should().Be("a)b");
        peer.Received.Should().Equal(PlayCommand, "GET VARIABLE \"V_CLOSE\"", FenceSent);
        await peer.StopAsync();
    }

    [Fact]
    public async Task SendCommandAsync_ShouldGiveTheNextCallerItsTurn_WhenTheCallerBeforeItThrowsForAHangup()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(
            AgiExecCapture.Versions[0], ct, holds: "CHANNEL STATUS", extra: ("CHANNEL STATUS", DeadChannelReply));
        var channel = peer.Channel();

        var status = channel.SendCommandAsync("CHANNEL STATUS", ct).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var read = channel.GetVariableAsync("V_CLOSE", ct).AsTask();
        peer.ReleaseHeldReply();

        var act = async () => await status.WaitAsync(Limit, ct);
        await act.Should().ThrowAsync<AgiHangupException>();
        (await read.WaitAsync(Limit, ct)).Should().Be("a)b");
        peer.CommandsReceivedWhileOneWasUnanswered.Should().Be(0);
        await peer.StopAsync();
    }

    [Fact]
    public async Task GetVariableAsync_ShouldThrowConnectionClosed_WhenTheConnectionClosesWhileItWaitsItsTurn()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(AgiExecCapture.Versions[0], ct, holds: PlayCommand);
        var channel = peer.Channel();

        var play = channel.SendCommandAsync(PlayCommand, ct).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var read = channel.GetVariableAsync("V_CLOSE", ct).AsTask();
        await peer.CloseAsync();

        var playing = async () => await play.WaitAsync(Limit, ct);
        await playing.Should().ThrowAsync<AgiException>().WithMessage("Connection closed while waiting for reply");
        var waiting = async () => await read.WaitAsync(Limit, ct);
        await waiting.Should().ThrowAsync<AgiException>().WithMessage("Connection closed while waiting for reply");
        await peer.StopAsync();
    }

    [Fact]
    public async Task GetVariableAsync_ShouldRefuseTheNextCallerWithoutSendingIt_WhenTheCallerBeforeItWasCancelledAwaitingItsReply()
    {
        // Cancelling a caller whose command is on the wire stops its wait, not Asterisk: the reply it is owed is still
        // coming. The value read leaves the channel out of step, so the next caller, which gets its turn at once, is
        // refused and sends nothing, instead of reading the reply owed to the cancelled command as its own.
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(AgiExecCapture.Versions[0], ct, holds: "GET VARIABLE \"V_PAREN\"");
        var channel = peer.Channel();
        using var first = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var cancelled = channel.GetVariableAsync("V_PAREN", first.Token).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var next = channel.GetVariableAsync("V_CLOSE", ct).AsTask();
        await first.CancelAsync();

        var act = async () => await cancelled.WaitAsync(Limit, ct);
        await act.Should().ThrowAsync<OperationCanceledException>();
        var refused = async () => await next.WaitAsync(Limit, ct);
        (await refused.Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain("out of step");
        peer.ReleaseHeldReply();
        peer.Received.Should().Equal(["GET VARIABLE \"V_PAREN\""], "neither the cancelled read's fence nor the next command is sent");
        await peer.StopAsync();
    }

    /// <summary>
    /// Cancels a caller's token when the channel logs that it is sending that caller's command: the channel logs it once
    /// the turn is the caller's and before the command is written.
    /// </summary>
    [Fact]
    public async Task GetVariableAsync_ShouldWaitForTheGosubToFinish_WhenAsteriskSendsTheInterimLineFirst()
    {
        // Asterisk answers GOSUB with "100 result=0 Trying..." as the subroutine starts and "200 result=0 Gosub complete"
        // once it returns (Recordings/agi-exec-reply/README.md). The turn is held until the 200: a command sent after the
        // 100 would read the 200 as its own reply.
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(
            AgiExecCapture.Versions[0], ct, holds: GosubLine, extra: (GosubLine, "100 result=0 Trying...\n200 result=0 Gosub complete"));
        var channel = peer.Channel();

        var gosub = channel.SendCommandAsync(GosubLine, ct).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var read = channel.GetVariableAsync("V_CLOSE", ct).AsTask();
        peer.ReleaseHeldReply();

        (await gosub.WaitAsync(Limit, ct)).RawLine.Should().Be("200 result=0 Gosub complete", "the reply is the line sent once the subroutine returned");
        (await read.WaitAsync(Limit, ct)).Should().Be("a)b", "the next command reads its own reply, not the GOSUB's 200");
        peer.CommandsReceivedWhileOneWasUnanswered.Should().Be(0, "nothing is sent while the subroutine runs");
        await peer.StopAsync();
    }

    [Fact]
    public async Task SendCommandAsync_ShouldRefuseTheWaitingCallersWithoutSendingThem_WhenTheReplyTheyWaitedBehindDoesNotClose()
    {
        // The reply's value holds a line feed, so it does not end on its line (Recordings/agi-exec-reply/README.md):
        // the callers that were already waiting their turn find the channel out of step and send nothing.
        var ct = TestContext.Current.CancellationToken;
        var peer = await AgiPeer.OverCapturedVariablesAsync(
            AgiExecCapture.Versions[0], ct, holds: LineFeedRead, extra: (LineFeedRead, "200 result=1 (a\nb)"));
        var channel = peer.Channel();

        var first = channel.SendCommandAsync(LineFeedRead, ct).AsTask();
        await peer.WhenReceivedAsync(1).WaitAsync(Limit, ct);
        var raw = channel.GetVariableAsync("V_CLOSE", ct).AsTask();
        var typed = channel.SendCommandAsync(new NoopCommand(), ct).AsTask();
        peer.ReleaseHeldReply();

        await first.Awaiting(t => t.WaitAsync(Limit, ct)).Should().ThrowExactlyAsync<AgiException>();
        (await raw.Awaiting(t => t.WaitAsync(Limit, ct)).Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain("out of step");
        (await typed.Awaiting(t => t.WaitAsync(Limit, ct)).Should().ThrowExactlyAsync<AgiException>()).Which.Message.Should().Contain("out of step");
        peer.Received.Should().Equal(LineFeedRead);
        await peer.StopAsync();
    }

    private sealed class CancelOnSendingLogger(string command, CancellationTokenSource caller) : ILogger
    {
        private int _cancelled;

        public bool Cancelled => Volatile.Read(ref _cancelled) == 1;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.StartsWith("[AGI_CMD] Sending:", StringComparison.Ordinal)
                && message.EndsWith("command=" + command, StringComparison.Ordinal)
                && Interlocked.Exchange(ref _cancelled, 1) == 0)
            {
                caller.Cancel();
            }
        }
    }

    /// <summary>
    /// A writer whose first flush completes on the wire at once but returns to its caller only when the gate opens, as a
    /// socket write that is slow to come back does. Every later flush returns at once.
    /// </summary>
    private sealed class FirstFlushHeldWriter(PipeWriter inner, Task gate) : PipeWriter
    {
        private int _flushes;

        public override void Advance(int bytes) => inner.Advance(bytes);

        public override void CancelPendingFlush() => inner.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);

        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);

        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            var result = await inner.FlushAsync(cancellationToken);
            if (Interlocked.Increment(ref _flushes) == 1)
                await gate.WaitAsync(cancellationToken);
            return result;
        }
    }

    /// <summary>
    /// The Asterisk end of an AGI connection, on two pipes: it reads command lines and answers each, in the order they
    /// arrived, with the reply the test gave for it. The reply to the held command is sent only once
    /// <see cref="ReleaseHeldReply"/> is called, as a <c>STREAM FILE</c> answers only when its file ends. It records each
    /// command line and counts the ones that arrived while another was still unanswered.
    /// </summary>
    private sealed class AgiPeer
    {
        private readonly Pipe _commands = new();
        private readonly Pipe _replies = new();
        private readonly IReadOnlyDictionary<string, string> _replyTo;
        private readonly string? _holds;
        private readonly Channel<string> _queue = System.Threading.Channels.Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _lock = new();
        private readonly List<string> _received = [];
        private readonly List<(int Count, bool Answered, TaskCompletionSource Done)> _waiters = [];
        private readonly FastAgiReader _reader;
        private readonly Task _readLoop;
        private readonly Task _answerLoop;
        private int _unanswered;
        private int _answered;
        private int _overlaps;
        private bool _closed;

        private AgiPeer(IReadOnlyDictionary<string, string> replyTo, string? holds)
        {
            _replyTo = replyTo;
            _holds = holds;
            _reader = new FastAgiReader(_replies.Reader);
            _readLoop = ReadLoopAsync();
            _answerLoop = AnswerLoopAsync();
        }

        /// <summary>
        /// A peer that answers <c>GET VARIABLE</c> of <c>V_CLOSE</c>, <c>V_PAREN</c>, <c>V_ZERO</c> and <c>V_UNSET</c> with
        /// the replies <paramref name="version"/> sent for a variable set to <c>a)b</c>, to <c>(x)</c>, to <c>0</c>, and
        /// never set, and <see cref="PlayCommand"/> with <see cref="StreamFileReply"/>.
        /// </summary>
        public static async Task<AgiPeer> OverCapturedVariablesAsync(
            string version, CancellationToken cancellationToken, string? holds = null, (string Command, string Reply)? extra = null)
        {
            var replyTo = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["GET VARIABLE \"V_CLOSE\""] = await CapturedReplyAsync("closing-parenthesis", version, cancellationToken),
                ["GET VARIABLE \"V_PAREN\""] = await CapturedReplyAsync("parenthesised", version, cancellationToken),
                ["GET VARIABLE \"V_ZERO\""] = await CapturedReplyAsync("zero", version, cancellationToken),
                ["GET VARIABLE \"V_UNSET\""] = await CapturedReplyAsync("unset", version, cancellationToken),
                [PlayCommand] = StreamFileReply,
            };
            if (extra is { } more)
                replyTo[more.Command] = more.Reply;

            return new AgiPeer(replyTo, holds);
        }

        private static async Task<string> CapturedReplyAsync(string kind, string version, CancellationToken cancellationToken)
        {
            var file = AgiExecCapture.GetVariablePathOf(kind, version);
            var text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file, cancellationToken));
            var headerEnd = text.IndexOf("\n\n", StringComparison.Ordinal);
            if (headerEnd < 0)
                throw new InvalidOperationException($"The capture {file} carries no AGI request header.");

            return text[(headerEnd + 2)..].TrimEnd('\n');
        }

        public PipeWriter CommandWriter => _commands.Writer;

        public AgiChannel Channel(PipeWriter? writer = null, ILogger? logger = null) =>
            new(new FastAgiWriter(writer ?? _commands.Writer), _reader, logger);

        /// <summary>The command lines received so far, in order.</summary>
        public IReadOnlyList<string> Received
        {
            get
            {
                lock (_lock)
                    return AgiExecCapture.MaskFences(_received);
            }
        }

        /// <summary>How many command lines arrived while another was still unanswered.</summary>
        public int CommandsReceivedWhileOneWasUnanswered
        {
            get
            {
                lock (_lock)
                    return _overlaps;
            }
        }

        public Task WhenReceivedAsync(int count) => WhenAsync(count, answered: false);

        public Task WhenAnsweredAsync(int count) => WhenAsync(count, answered: true);

        public void ReleaseHeldReply() => _released.TrySetResult();

        /// <summary>Closes the connection as Asterisk does when the channel goes away: no reply follows.</summary>
        public async Task CloseAsync()
        {
            lock (_lock)
                _closed = true;
            await _replies.Writer.CompleteAsync();
            _released.TrySetResult();
        }

        /// <summary>Ends both loops and rethrows what either failed with.</summary>
        public async Task StopAsync()
        {
            _released.TrySetResult();
            await _commands.Writer.CompleteAsync();
            await Task.WhenAll(_readLoop, _answerLoop).WaitAsync(Limit);
        }

        private Task WhenAsync(int count, bool answered)
        {
            lock (_lock)
            {
                if ((answered ? _answered : _received.Count) >= count)
                    return Task.CompletedTask;

                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, answered, done));
                return done.Task;
            }
        }

        private void SignalUnderLock()
        {
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                var (count, answered, done) = _waiters[i];
                if ((answered ? _answered : _received.Count) >= count)
                {
                    done.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (true)
                {
                    var read = await _commands.Reader.ReadAsync();
                    var buffer = read.Buffer;
                    while (buffer.PositionOf((byte)'\n') is { } eol)
                    {
                        var line = Encoding.UTF8.GetString(buffer.Slice(0, eol));
                        buffer = buffer.Slice(buffer.GetPosition(1, eol));
                        lock (_lock)
                        {
                            _received.Add(line);
                            if (_unanswered > 0)
                                _overlaps++;
                            _unanswered++;
                            SignalUnderLock();
                        }

                        _queue.Writer.TryWrite(line);
                    }

                    _commands.Reader.AdvanceTo(buffer.Start, read.Buffer.End);
                    if (read.IsCompleted)
                        break;
                }
            }
            finally
            {
                _queue.Writer.TryComplete();
                await _commands.Reader.CompleteAsync();
            }
        }

        private async Task AnswerLoopAsync()
        {
            await foreach (var line in _queue.Reader.ReadAllAsync())
            {
                if (line == _holds)
                    await _released.Task;

                lock (_lock)
                {
                    if (_closed)
                        continue;
                    _unanswered--;
                }

                // A value read's fence is echoed as Asterisk echoes it.
                byte[] reply = AgiExecCapture.FenceTextOf(line) is { } fence
                    ? [.. AgiExecCapture.EchoOf(fence), (byte)'\n']
                    : Encoding.UTF8.GetBytes(_replyTo[line] + "\n");
                await _replies.Writer.WriteAsync(reply);
                lock (_lock)
                {
                    _answered++;
                    SignalUnderLock();
                }
            }

            lock (_lock)
            {
                if (_closed)
                    return;
            }

            await _replies.Writer.CompleteAsync();
        }
    }
}
