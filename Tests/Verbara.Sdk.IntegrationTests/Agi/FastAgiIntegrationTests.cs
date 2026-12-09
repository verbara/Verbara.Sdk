using Verbara.Sdk;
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
