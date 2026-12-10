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
        var outcome = new TaskCompletionSource<(AgiReply SetReply, string? GetFailure, string? After)>();

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                await channel.AnswerAsync();
                await channel.SetVariableAsync("VSDK_AFTER_USAGE", "ok");
                var setReply = await ((AgiChannel)channel).SendCommandAsync("SET VARIABLE VSDK_UNQUOTED a b");
                string? getFailure = null;
                try
                {
                    await channel.GetVariableAsync("VSDK NAME WITH SPACE");
                }
                catch (AgiException ex)
                {
                    getFailure = ex.Message;
                }

                var after = await channel.GetVariableAsync("VSDK_AFTER_USAGE");
                outcome.TrySetResult((setReply, getFailure, after));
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

        var (setReply, getFailure, after) = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        setReply.StatusCode.Should().Be(520, "Asterisk rejects an unquoted value holding a space with a usage block");
        setReply.RawLine.Should().StartWith("520-").And.EndWith("\n520 End of proper usage.");
        getFailure.Should().NotBeNull("a name holding a space is rejected with a usage block")
            .And.EndWith("\n520 End of proper usage.");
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
                    // GET VARIABLE sends the name as given, so a name holding a space is quoted here by hand.
                    await channel.GetVariableAsync("\"VSDK W Q\""),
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
