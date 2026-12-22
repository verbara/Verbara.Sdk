using Verbara.Sdk;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.IntegrationTests.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.IntegrationTests.Agi;

[Collection("Integration")]
[Trait("Category", "Integration")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class FastAgiIntegrationTests : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture;
    private Verbara.Sdk.Ami.Connection.AmiConnection? _amiConnection;
    private FastAgiServer? _agiServer;
    private readonly SimpleMappingStrategy _strategy = new();

    public FastAgiIntegrationTests(IntegrationFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        _amiConnection = AsteriskFixture.CreateAmiConnection(_fixture);
        await _amiConnection.ConnectAsync();

        _agiServer = new FastAgiServer(4573, _strategy, NullLogger<FastAgiServer>.Instance);
        await _agiServer.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_agiServer is not null) await _agiServer.DisposeAsync();
        if (_amiConnection is not null) await _amiConnection.DisposeAsync();
    }

    [Fact]
    public async Task AgiServer_ShouldAcceptConnection_WhenAsteriskCallsAgi()
    {
        var scriptExecuted = new TaskCompletionSource<bool>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            await channel.AnswerAsync();
            scriptExecuted.TrySetResult(true);
        }));

        // Originate a call to extension 200 which invokes AGI
        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = "200",
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);

        var result = await scriptExecuted.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        result.Should().BeTrue();
    }

    [Fact]
    public async Task AgiScript_ShouldExecuteGetVariable()
    {
        var variableValue = new TaskCompletionSource<string?>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            await channel.AnswerAsync();
            var value = await channel.GetVariableAsync("CHANNEL");
            variableValue.TrySetResult(value);
        }));

        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = "200",
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);

        var result = await variableValue.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
    }

    [Fact]
    public async Task GetVariableAsync_ShouldReturnNullForNoValueAndTheWholeValueOtherwise_WhenAsteriskAnswersALiveCall()
    {
        var reads = new TaskCompletionSource<(string? Unset, string? Set, string? Empty)>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            await channel.AnswerAsync();
            await channel.SetVariableAsync("VSDK_WITH_PAREN", "a)b");
            await channel.SetVariableAsync("VSDK_EMPTY", "");
            var unset = await channel.GetVariableAsync("VSDK_NEVER_SET");
            var set = await channel.GetVariableAsync("VSDK_WITH_PAREN");
            var empty = await channel.GetVariableAsync("VSDK_EMPTY");
            reads.TrySetResult((unset, set, empty));
        }));

        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = "200",
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);

        var (unsetValue, setValue, emptyValue) = await reads.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        unsetValue.Should().BeNull("Asterisk reports a variable never set as having no value");
        setValue.Should().Be("a)b", "the value is returned whole, its closing parenthesis included");
        emptyValue.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task SendCommandAsync_ShouldStayInStepWithAsterisk_WhenItRepliesWithAUsageBlock()
    {
        var outcome = new TaskCompletionSource<(AgiReply SetReply, AgiReply GetReply, string? After)>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                await channel.AnswerAsync();
                await channel.SetVariableAsync("VSDK_AFTER_USAGE", "ok");
                var setReply = await ((AgiChannel)channel).SendCommandAsync("SET VARIABLE VSDK_UNQUOTED a b");
                // Sent raw: GetVariableAsync quotes the name, which Asterisk reads.
                var getReply = await ((AgiChannel)channel).SendCommandAsync("GET VARIABLE VSDK NAME WITH SPACE");

                var after = await channel.GetVariableAsync("VSDK_AFTER_USAGE");
                outcome.TrySetResult((setReply, getReply, after));
            }
            catch (AgiException ex)
            {
                // A reader out of step fails the next read with the line it took for that read's reply.
                outcome.TrySetException(ex);
            }
        }));

        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = "200",
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);

        var (setReply, getReply, after) = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        setReply.StatusCode.Should().Be(520, "Asterisk rejects an unquoted value holding a space with a usage block");
        setReply.RawLine.Should().StartWith("520-").And.EndWith("\n520 End of proper usage.");
        getReply.StatusCode.Should().Be(520, "an unquoted name holding a space is rejected with a usage block");
        getReply.RawLine.Should().EndWith("\n520 End of proper usage.");
        after.Should().Be("ok", "each usage block is one reply, so the next read gets its own reply");
    }

    [Fact]
    public async Task SetVariableAsync_ShouldStoreTheValueGiven_WhenTheValueHoldsAQuoteABackslashASpaceOrNothing()
    {
        var reads = new TaskCompletionSource<string?[]>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                await channel.AnswerAsync();
                await channel.SetVariableAsync("VSDK_DQUOTE", "a\"b");
                await channel.SetVariableAsync("VSDK_BACKSLASH", "a\\b");
                await channel.SetVariableAsync("VSDK_BOTH", "a\\\"b");
                await channel.SetVariableAsync("VSDK_SPACE", "a b");
                await channel.SetVariableAsync("VSDK_EMPTY_SET", "");
                await channel.SetVariableAsync("VSDK W Q", "v");
                reads.TrySetResult(
                [
                    await channel.GetVariableAsync("VSDK_DQUOTE"),
                    await channel.GetVariableAsync("VSDK_BACKSLASH"),
                    await channel.GetVariableAsync("VSDK_BOTH"),
                    await channel.GetVariableAsync("VSDK_SPACE"),
                    await channel.GetVariableAsync("VSDK_EMPTY_SET"),
                    await channel.GetVariableAsync("VSDK W Q"),
                ]);
            }
            catch (AgiException ex)
            {
                reads.TrySetException(ex);
            }
        }));

        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = "200",
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);

        var values = await reads.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        values.Should().Equal("a\"b", "a\\b", "a\\\"b", "a b", "", "v");
    }

    [Fact]
    public async Task GetVariableAsync_ShouldReadItsOwnReply_WhenTheCommandBeforeItWasAGosub()
    {
        var outcome = new TaskCompletionSource<(AgiReply GosubReply, string? Arg, string? Channel)>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                await channel.AnswerAsync();
                var gosubReply = await ((AgiChannel)channel).SendCommandAsync(new GosubCommand
                {
                    Context = "agi-gosub-test",
                    Extension = "s",
                    Priority = "1",
                    OptionalArg = "gosub-ran",
                });
                var arg = await channel.GetVariableAsync("VSDK_GOSUB_ARG");
                var channelName = await channel.GetVariableAsync("CHANNEL");
                outcome.TrySetResult((gosubReply, arg, channelName));
            }
            catch (AgiException ex)
            {
                // A reader out of step fails a later read with the line it took for that read's reply.
                outcome.TrySetException(ex);
            }
        }));

        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = "200",
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);

        var (gosubReply, arg, channelName) = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        gosubReply.StatusCode.Should().Be(200, "the reply is the line Asterisk sends when the subroutine returns, not the interim 100");
        gosubReply.RawLine.Should().Be("200 result=0 Gosub complete");
        arg.Should().Be("gosub-ran", "the subroutine ran before the reply, and the next command reads its own reply");
        channelName.Should().StartWith("Local/200@default", "every later command stays in step too");
    }

    [Fact]
    public async Task SendCommandAsync_ShouldReturnTheAbnormalExitReplyAndKeepTheHangupNotice_WhenTheGosubRoutineHangsUp()
    {
        var outcome = new TaskCompletionSource<(AgiReply NotFound, AgiReply HungUp, string? Value, bool Notice)>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                await channel.AnswerAsync();
                var agi = (AgiChannel)channel;
                var notFound = await agi.SendCommandAsync(new GosubCommand { Context = "agi-gosub-test", Extension = "s", Priority = "nolabel" });
                var hungUp = await agi.SendCommandAsync(new GosubCommand { Context = "agi-gosub-hang-test", Extension = "s", Priority = "1" });
                var value = await channel.GetVariableAsync("VSDK_GOSUB_HANG");
                outcome.TrySetResult((notFound, hungUp, value, agi.HangupNoticeReceived));
            }
            catch (AgiException ex)
            {
                outcome.TrySetException(ex);
            }
        }));

        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = "200",
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);

        var (notFound, hungUp, value, notice) = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        notFound.RawLine.Should().Be("200 result=-1 Gosub label not found", "a label that does not exist gets one line, with no interim line");
        hungUp.RawLine.Should().Be("200 result=0 Gosub complete (abnormal exit)", "a subroutine that hangs up never returns");
        value.Should().Be("in", "the next command reads its own reply, so the subroutine's variable reads back");
        notice.Should().BeTrue("the HANGUP notice that followed the reply is kept for the next read, not lost");
    }

    [Fact]
    public async Task StreamFileAsync_ShouldReturnNullChar_WhenTheFilePlaysToItsEndWithNoKeyPressed()
    {
        // The test image carries no sound files: one second of u-law silence is written into the container.
        await WriteSilenceAsync("/tmp/vsdk-silence-1s.ulaw", seconds: 1);
        var outcome = new TaskCompletionSource<(char Digit, AgiReply Reply)>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                await channel.AnswerAsync();
                var digit = await channel.StreamFileAsync("/tmp/vsdk-silence-1s", "0123456789#*");
                var reply = await ((AgiChannel)channel).SendCommandAsync("STREAM FILE /tmp/vsdk-silence-1s \"0123456789#*\"");
                outcome.TrySetResult((digit, reply));
            }
            catch (AgiException ex)
            {
                outcome.TrySetException(ex);
            }
        }));

        await OriginateToAgiAsync();

        var (digit, reply) = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        reply.RawLine.Should().Be("200 result=0 endpos=8000", "the file played to its end, 8000 samples, with no key pressed");
        digit.Should().Be('\0', "result=0 means no key was pressed, not the digit 0");
    }

    [Fact]
    public async Task StreamFileAsync_ShouldReturnTheKey_WhenAKeyArrivesWhileTheFilePlays()
    {
        // Both legs of the Local channel run the script: the ;1 leg plays a long file and the ;2 leg sends the key 1,
        // which Asterisk passes to the ;1 leg as a DTMF frame.
        await WriteSilenceAsync("/tmp/vsdk-silence-8s.ulaw", seconds: 8);
        var playing = new TaskCompletionSource();
        var outcome = new TaskCompletionSource<(AgiReply Reply, char Digit)>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                await channel.AnswerAsync();
                if (request.Channel?.EndsWith(";1", StringComparison.Ordinal) == true)
                {
                    playing.TrySetResult();
                    var reply = await ((AgiChannel)channel).SendCommandAsync("STREAM FILE /tmp/vsdk-silence-8s \"0123456789#*\"");
                    var digit = await channel.StreamFileAsync("/tmp/vsdk-silence-8s", "0123456789#*");
                    outcome.TrySetResult((reply, digit));
                }
                else
                {
                    await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Task.Delay(TimeSpan.FromMilliseconds(500)); // fence-allow: SETTLE — the key must reach the ;1 leg once STREAM FILE plays: res_agi discards a key that arrives between commands; the 8 s file leaves the margin
                    await channel.ExecAsync("SendDTMF", "1");
                    await Task.Delay(TimeSpan.FromMilliseconds(500)); // fence-allow: SETTLE — the same, for the second STREAM FILE, which the ;1 leg sends as soon as the first returns
                    await channel.ExecAsync("SendDTMF", "#");
                    await outcome.Task.WaitAsync(TimeSpan.FromSeconds(15));
                }
            }
            catch (Exception ex) when (ex is AgiException or TimeoutException)
            {
                outcome.TrySetException(ex);
            }
        }));

        await OriginateToAgiAsync();

        var (reply, digit) = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        reply.RawLine.Should().StartWith("200 result=49 endpos=", "Asterisk sends the key as its character code");
        reply.ResultAsChar.Should().Be('1');
        digit.Should().Be('#');
    }

    private async Task WriteSilenceAsync(string file, int seconds)
    {
        // 0xFF is u-law silence; 8000 bytes are one second at 8 kHz.
        var result = await _fixture.Asterisk.ExecAsync(
            ["sh", "-c", $"head -c {8000 * seconds} /dev/zero | tr '\\000' '\\377' > {file}"],
            TestContext.Current.CancellationToken);
        result.ExitCode.Should().Be(0, result.Stderr);
    }

    private async Task OriginateToAgiAsync()
    {
        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = "200",
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ValueReads_ShouldReturnTheValueWholeAndStayInStep_WhenTheDialplanSetTheValueWithALineFeed()
    {
        var outcome = new TaskCompletionSource<(string? Before, string? Value, string Full, string?[] Forged, string? After, AgiException? Raw, AgiException? Next)>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                await channel.AnswerAsync();
                var before = await channel.GetVariableAsync("CHANNEL");
                var value = await channel.GetVariableAsync("VSDK_LINE_FEED");
                var full = await channel.GetFullVariableAsync("${VSDK_LINE_FEED}");
                string?[] forged =
                [
                    await channel.GetVariableAsync("VSDK_FORGE"),
                    await channel.GetFullVariableAsync("${VSDK_FORGE}"),
                    await channel.DatabaseGetAsync("vsdk", "forge"),
                ];
                var after = await channel.GetVariableAsync("CHANNEL");
                // A raw read sends no fence: it reads one line, which leaves the channel out of step.
                var agi = channel as AgiChannel ?? throw new InvalidOperationException("The server hands scripts an AgiChannel.");
                var raw = await FailureOfAsync(async () => (await agi.SendCommandAsync("GET VARIABLE VSDK_LINE_FEED")).RawLine);
                var next = await FailureOfAsync(() => channel.GetVariableAsync("CHANNEL"));
                outcome.TrySetResult((before, value, full, forged, after, raw, next));
            }
            catch (Exception ex) when (ex is AgiException or IOException or OperationCanceledException or InvalidOperationException)
            {
                outcome.TrySetException(ex);
            }
        }));

        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = "200",
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);

        var (before, value, full, forged, after, raw, next) = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        before.Should().NotBeNullOrEmpty();
        value.Should().Be("a\nb", "the value read is fenced, so every line before the echo is the value");
        full.Should().Be("a\nb");
        forged.Should().AllBe("a)\n200 result=1 (x", "the line that looks like a reply is value text, for each of the three reads");
        after.Should().Be(before, "each read got its own reply");
        raw.Should().NotBeNull().And.BeOfType<AgiException>();
        raw!.Message.Should().Contain("200 result=1 (a").And.Contain("does not end on its line",
            "Asterisk sends the value a LF b as 200 result=1 (a, then b)");
        next.Should().NotBeNull().And.BeOfType<AgiException>();
        next!.Message.Should().Contain("out of step", "the rest of the value is still on the connection");
    }

    /// <summary>The <see cref="AgiException"/> <paramref name="read"/> throws, or <see langword="null"/> when it returns.</summary>
    private static async Task<AgiException?> FailureOfAsync(Func<ValueTask<string?>> read)
    {
        try
        {
            await read();
            return null;
        }
        catch (AgiException ex)
        {
            return ex;
        }
    }

    [Fact]
    public void AgiServer_ShouldBeRunning_AfterStart()
    {
        _agiServer!.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task AgiServer_ShouldStop_Cleanly()
    {
        await _agiServer!.StopAsync(TestContext.Current.CancellationToken);
        _agiServer.IsRunning.Should().BeFalse();
        _agiServer = null; // Prevent DisposeAsync from double-stopping
    }

    private sealed class TestScript(Func<IAgiChannel, IAgiRequest, ValueTask> handler) : IAgiScript
    {
        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            await handler(channel, request);
        }
    }
}
