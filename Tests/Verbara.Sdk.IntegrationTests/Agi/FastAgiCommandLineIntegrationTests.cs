using Verbara.Sdk;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.IntegrationTests.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.IntegrationTests.Agi;

/// <summary>
/// Asterisk reads one AGI command per line into an 8192-byte buffer, so a line of 8191 bytes with its line feed is
/// one command, and a longer line, or one holding a NUL, is not. Against a real Asterisk: the longest line round-trips
/// whole, and the lines it cannot read as one command are refused before anything is sent, with the channel still in
/// step afterwards.
/// </summary>
[Collection("Integration")]
[Trait("Category", "Integration")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class FastAgiCommandLineIntegrationTests : IAsyncLifetime
{
    // The line is Frame + value + a closing quote: 24 + 1 bytes around the value.
    private const string Frame = "SET VARIABLE VSDK_LINE \"";

    private readonly IntegrationFixture _fixture;
    private Verbara.Sdk.Ami.Connection.AmiConnection? _amiConnection;
    private FastAgiServer? _agiServer;
    private readonly SimpleMappingStrategy _strategy = new();

    public FastAgiCommandLineIntegrationTests(IntegrationFixture fixture) => _fixture = fixture;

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
    public async Task SendCommandAsync_ShouldRoundTrip8191BytesAndRefuse8192AndNulBeforeSending_WhenAsteriskReadsTheLine()
    {
        var outcome = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        var fits = Frame + Pattern(8190 - Frame.Length - 1) + "\"";
        var tooLong = Frame + Pattern(8191 - Frame.Length - 1) + "\"";
        fits.Length.Should().Be(8190, "with its line feed the line is 8191 bytes");
        tooLong.Length.Should().Be(8191, "with its line feed the line is 8192 bytes");

        _strategy.Add("test-script", new TestScript(async (channel, _) =>
        {
            try
            {
                var agi = (AgiChannel)channel;
                await channel.AnswerAsync();
                await channel.SetVariableAsync("VSDK_MARK", "alive");

                var fitsReply = await agi.SendCommandAsync(fits);
                var stored = await agi.SendCommandAsync("GET FULL VARIABLE ${VSDK_LINE}");
                var markAfterFits = await channel.GetVariableAsync("VSDK_MARK");

                var tooLongRefused = await RefusesAsync(() => agi.SendCommandAsync(tooLong));
                var nulRefused = await RefusesAsync(() => agi.SendCommandAsync("SET VARIABLE VSDK_NUL \"a\0b\""));

                var markAfterRefusals = await channel.GetVariableAsync("VSDK_MARK");
                var storedAfterRefusals = await agi.SendCommandAsync("GET FULL VARIABLE ${VSDK_LINE}");
                var nul = await channel.GetVariableAsync("VSDK_NUL");

                outcome.TrySetResult(new Outcome(
                    fitsReply.RawLine, stored.RawLine, markAfterFits,
                    tooLongRefused, nulRefused, markAfterRefusals, storedAfterRefusals.RawLine, nul));
            }
            catch (Exception ex) when (ex is AgiException or ArgumentException or InvalidCastException
                                           or IOException or OperationCanceledException)
            {
                // A reader out of step, a refused line that should have fitted, or a lost connection fails the test
                // with its own exception instead of the wait's timeout.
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

        var result = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        var value = fits[Frame.Length..^1];
        result.FitsReply.Should().Be("200 result=1", "a line of 8191 bytes with its line feed is one command");
        result.Stored.Should().Be("200 result=1 (" + value + ")", "Asterisk stored the whole value");
        result.MarkAfterFits.Should().Be("alive", "the next command reads its own reply");

        result.TooLongRefused.Should().BeTrue("a line of 8192 bytes would be cut and its rest run as another command");
        result.NulRefused.Should().BeTrue("Asterisk would wait at the NUL and splice the next command into the value");
        result.MarkAfterRefusals.Should().Be("alive", "nothing of a refused line reached Asterisk, so the channel stays in step");
        result.StoredAfterRefusals.Should().Be("200 result=1 (" + value + ")", "the refused 8192-byte write never reached Asterisk");
        result.Nul.Should().BeNull("the refused NUL write never reached Asterisk");
    }

    private static async Task<bool> RefusesAsync(Func<ValueTask<AgiReply>> send)
    {
        try
        {
            await send();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>The first <paramref name="length"/> bytes of <c>ghijklmnopqrstuv</c> repeated (no hex digit, so no
    /// run of it can read as a captured byte sequence).</summary>
    private static string Pattern(int length)
    {
        const string unit = "ghijklmnopqrstuv";
        return string.Create(length, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = unit[i % unit.Length];
        });
    }

    private sealed record Outcome(
        string FitsReply, string Stored, string? MarkAfterFits,
        bool TooLongRefused, bool NulRefused, string? MarkAfterRefusals, string StoredAfterRefusals, string? Nul);

    private sealed class TestScript(Func<IAgiChannel, IAgiRequest, ValueTask> handler) : IAgiScript
    {
        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            await handler(channel, request);
        }
    }
}
