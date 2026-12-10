using Verbara.Sdk;
using Verbara.Sdk.Agi.Commands;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.IntegrationTests.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.IntegrationTests.Agi;

/// <summary>
/// AGI commands send a caller's text in double quotes, with every <c>\</c> written as <c>\\</c> and every <c>"</c> as
/// <c>\"</c>. Against a real Asterisk: a database entry whose family, key and value hold spaces, quotes and backslashes
/// round-trips, a variable whose name holds a space is read by name, <c>VERBOSE</c> logs the text given, and a file
/// whose name holds a space or a quote is played.
/// </summary>
[Collection("Integration")]
[Trait("Category", "Integration")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class FastAgiQuotingIntegrationTests : IAsyncLifetime
{
    private const string SpaceFile = "/tmp/vsdk tone";
    private const string QuoteFile = "/tmp/vsdk\"q";
    private const string VerboseLog = "/tmp/vsdk-quoting-verbose.log";

    private readonly IntegrationFixture _fixture;
    private Verbara.Sdk.Ami.Connection.AmiConnection? _amiConnection;
    private FastAgiServer? _agiServer;
    private readonly SimpleMappingStrategy _strategy = new();

    public FastAgiQuotingIntegrationTests(IntegrationFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        // 800 bytes of mu-law silence under a name with a space and one with a quote, and a log that takes VERBOSE.
        await ExecInAsteriskAsync(
            "sh", "-c",
            "head -c 800 /dev/zero | tr '\\000' '\\377' > '/tmp/vsdk tone.ulaw' && cp '/tmp/vsdk tone.ulaw' '/tmp/vsdk\"q.ulaw' && chmod 644 /tmp/vsdk*.ulaw");
        // The channel names its own level: Asterisk drops a VERBOSE line at the source unless the root console, a
        // connected remote console or a log channel with an explicit level asks for it, and 'core set verbose' sent
        // through -rx raises only that short-lived console. The level is recomputed when a console connects, so the
        // next -rx call is the point from which the channel receives lines.
        await ExecInAsteriskAsync("asterisk", "-rx", $"logger add channel {VerboseLog} verbose(3)");
        await ExecInAsteriskAsync("asterisk", "-rx", "core show version");

        _amiConnection = AsteriskFixture.CreateAmiConnection(_fixture);
        await _amiConnection.ConnectAsync();

        _agiServer = new FastAgiServer(4573, _strategy, NullLogger<FastAgiServer>.Instance);
        await _agiServer.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_agiServer is not null) await _agiServer.DisposeAsync();
        if (_amiConnection is not null) await _amiConnection.DisposeAsync();
        await _fixture.Asterisk.ExecAsync(["asterisk", "-rx", $"logger remove channel {VerboseLog}"]);
    }

    [Fact]
    public async Task Commands_ShouldCarryTheTextAsGiven_WhenItHoldsSpacesQuotesAndBackslashes()
    {
        var outcome = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        _strategy.Add("test-script", new TestScript(async (channel, _) =>
        {
            try
            {
                var agi = (AgiChannel)channel;
                var id = Guid.NewGuid().ToString("N")[..12];
                var family = "vsdk fam " + id;
                const string key = "k\"1\\x";
                const string value = "v a\"l\\x";
                var message = "vsdk-verbose " + id + " a\"b\\";

                await channel.AnswerAsync();

                var put = await agi.SendCommandAsync(new DatabasePutCommand { Family = family, Key = key, Value = value });
                var get = await agi.SendCommandAsync(new DatabaseGetCommand { Family = family, Key = key });
                var delTree = await agi.SendCommandAsync(new DatabaseDelTreeCommand { Family = family });
                var getAfterDelTree = await agi.SendCommandAsync(new DatabaseGetCommand { Family = family, Key = key });

                await channel.SetVariableAsync("VSDK Q SP", id);
                var byName = await channel.GetVariableAsync("VSDK Q SP");
                var byNameCommand = await agi.SendCommandAsync(new GetVariableCommand { Variable = "VSDK Q SP" });
                var full = await agi.SendCommandAsync(new GetFullVariableCommand { Variable = "${VSDK Q SP}" });

                var verbose = await agi.SendCommandAsync(new VerboseCommand { Message = message, Level = 1 });

                var streamSpace = await agi.SendCommandAsync(new StreamFileCommand { File = SpaceFile, EscapeDigits = "" });
                var streamQuote = await agi.SendCommandAsync(new StreamFileCommand { File = QuoteFile, EscapeDigits = "" });
                var streamSpaceDigit = await channel.StreamFileAsync(SpaceFile);
                var getData = await agi.SendCommandAsync(new GetDataCommand { File = QuoteFile, Timeout = 300, MaxDigits = 1 });

                var markAfter = await channel.GetVariableAsync("VSDK Q SP");

                outcome.TrySetResult(new Outcome(
                    id, message, put.RawLine, get.RawLine, delTree.RawLine, getAfterDelTree.RawLine,
                    byName, byNameCommand.RawLine, full.RawLine, verbose.RawLine,
                    streamSpace.RawLine, streamQuote.RawLine, streamSpaceDigit, getData.RawLine, markAfter));
            }
            catch (Exception ex) when (ex is AgiException or ArgumentException or InvalidCastException
                                           or IOException or OperationCanceledException)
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

        result.Put.Should().Be("200 result=1", "the family holds a space and the key a quote and a backslash");
        result.Get.Should().Be("200 result=1 (v a\"l\\x)", "the value is read back as it was given");
        result.DelTree.Should().StartWith("200 result=", "the family with a space is one argument");
        result.GetAfterDelTree.Should().Be("200 result=0", "the entry is gone with its family");

        result.ByName.Should().Be(result.Id, "a name holding a space is read by name");
        result.ByNameCommand.Should().Be("200 result=1 (" + result.Id + ")");
        result.Full.Should().Be("200 result=1 (" + result.Id + ")");

        result.Verbose.Should().Be("200 result=1");
        (await LoggedAsync(": " + result.Message)).Should().BeTrue(
            "VERBOSE logs the text given, its quote and trailing backslash included");

        result.StreamSpace.Should().Be("200 result=0 endpos=800", "the file whose name holds a space is played whole");
        result.StreamQuote.Should().Be("200 result=0 endpos=800", "the file whose name holds a quote is played whole");
        result.StreamSpaceDigit.Should().Be('\0', "no digit stopped the playback");
        result.GetData.Should().Be("200 result= (timeout)", "the prompt played and no digit came");
        result.MarkAfter.Should().Be(result.Id, "every reply was read as its own command's");
    }

    private async Task ExecInAsteriskAsync(params string[] command)
    {
        var exec = await _fixture.Asterisk.ExecAsync(command);
        exec.ExitCode.Should().Be(0, "the setup command '{0}' failed: {1}", string.Join(' ', command), exec.Stderr);
    }

    /// <summary>Whether a line of the VERBOSE log ends with <paramref name="ending"/>, polled while the logger writes.</summary>
    private async Task<bool> LoggedAsync(string ending)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var exec = await _fixture.Asterisk.ExecAsync(["cat", VerboseLog]);
            if (exec.ExitCode == 0 && exec.Stdout.Split('\n').Any(line => line.EndsWith(ending, StringComparison.Ordinal)))
                return true;
            // fence-allow: LOOP-DRIVER — polls the log file Asterisk's logger thread writes after the reply, up to 5 s
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        return false;
    }

    private sealed record Outcome(
        string Id, string Message, string Put, string Get, string DelTree, string GetAfterDelTree,
        string? ByName, string ByNameCommand, string Full, string Verbose,
        string StreamSpace, string StreamQuote, char StreamSpaceDigit, string GetData, string? MarkAfter);

    private sealed class TestScript(Func<IAgiChannel, IAgiRequest, ValueTask> handler) : IAgiScript
    {
        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            await handler(channel, request);
        }
    }
}
