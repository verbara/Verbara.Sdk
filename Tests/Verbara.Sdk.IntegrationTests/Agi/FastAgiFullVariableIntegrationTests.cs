using Verbara.Sdk;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.IntegrationTests.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.IntegrationTests.Agi;

/// <summary>
/// <c>GetFullVariableAsync</c> and the second read <c>GetVariableAsync</c> makes of a 1023-byte value, against a real
/// Asterisk: an unset variable reads empty, a 4096-byte value comes back whole through both methods, the script's own
/// channel is read by name and by uniqueid, and a channel that does not exist throws.
/// </summary>
[Collection("Integration")]
[Trait("Category", "Integration")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class FastAgiFullVariableIntegrationTests : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture;
    private Verbara.Sdk.Ami.Connection.AmiConnection? _amiConnection;
    private FastAgiServer? _agiServer;
    private readonly SimpleMappingStrategy _strategy = new();

    public FastAgiFullVariableIntegrationTests(IntegrationFixture fixture) => _fixture = fixture;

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
    public async Task FullVariableReads_ShouldReturnWholeValues_WhenReadFromARealAsterisk()
    {
        var outcome = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var long4096 = HexRun(4096);
        var exactly1023 = HexRun(1023);

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                var id = Guid.NewGuid().ToString("N")[..12];
                await channel.AnswerAsync();
                await channel.SetVariableAsync("VSDK_FV_LONG", long4096);
                await channel.SetVariableAsync("VSDK_FV_1023", exactly1023);
                await channel.SetVariableAsync("VSDK_FV_EMPTY", string.Empty);

                var unset = await channel.GetFullVariableAsync("${VSDK_FV_UNSET_" + id + "}");
                var empty = await channel.GetFullVariableAsync("${VSDK_FV_EMPTY}");
                var unsetByName = await channel.GetVariableAsync("VSDK_FV_UNSET_" + id);
                var full = await channel.GetFullVariableAsync("${VSDK_FV_LONG}");
                var byGetVariable = await channel.GetVariableAsync("VSDK_FV_LONG");
                var exact = await channel.GetVariableAsync("VSDK_FV_1023");
                var byChannelName = await channel.GetFullVariableAsync("${VSDK_FV_1023}", request.Channel);
                var byUniqueId = await channel.GetFullVariableAsync("${VSDK_FV_1023}", request.UniqueId);
                Exception? missing = null;
                try
                {
                    await channel.GetFullVariableAsync("${VSDK_FV_LONG}", "PJSIP/vsdk-nosuch-00000000");
                }
                catch (AgiChannelNotFoundException ex)
                {
                    missing = ex;
                }

                await channel.SetVariableAsync("VSDK_FV_MARK", id);
                var markAfter = await channel.GetVariableAsync("VSDK_FV_MARK");

                outcome.TrySetResult(new Outcome(
                    id, unset, empty, unsetByName, full, byGetVariable, exact, byChannelName, byUniqueId, missing, markAfter));
            }
            catch (Exception ex) when (ex is AgiException or ArgumentException or IOException or OperationCanceledException)
            {
                // A reader out of step or a lost connection fails the test with its own exception instead of the
                // wait's timeout.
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

        var result = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        result.Unset.Should().BeEmpty("an unset variable expands to nothing");
        result.Empty.Should().BeEmpty("an empty variable expands to nothing, the same as an unset one");
        result.UnsetByName.Should().BeNull("GET VARIABLE tells the unset variable apart");
        result.Full.Should().Be(long4096, "GET FULL VARIABLE returns the 4096 bytes whole");
        result.ByGetVariable.Should().Be(long4096, "GET VARIABLE sent 1023 bytes, so the value was read again whole");
        result.Exact.Should().Be(exactly1023);
        result.ByChannelName.Should().Be(exactly1023, "the script's own channel is read by its name");
        result.ByUniqueId.Should().Be(exactly1023, "and by its uniqueid");
        result.Missing.Should().BeOfType<AgiChannelNotFoundException>()
            .Which.Channel.Should().Be("PJSIP/vsdk-nosuch-00000000");
        result.MarkAfter.Should().Be(result.Id, "every reply was read as its own command's");
    }

    /// <summary>The hex digits 0 to f, repeated, as the dialplan built the captured values.</summary>
    private static string HexRun(int length) =>
        string.Create(length, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = (char)(i % 16 < 10 ? '0' + (i % 16) : 'a' + (i % 16) - 10);
        });

    private sealed record Outcome(
        string Id, string Unset, string Empty, string? UnsetByName, string Full, string? ByGetVariable, string? Exact,
        string ByChannelName, string ByUniqueId, Exception? Missing, string? MarkAfter);

    private sealed class TestScript(Func<IAgiChannel, IAgiRequest, ValueTask> handler) : IAgiScript
    {
        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            await handler(channel, request);
        }
    }
}
