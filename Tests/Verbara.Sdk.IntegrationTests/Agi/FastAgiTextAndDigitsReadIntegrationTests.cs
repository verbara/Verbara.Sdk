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
/// The reads of what the other party sends, against a real Asterisk: <c>ReceiveTextAsync</c> returns a text holding a
/// line feed whole, <c>GetDataAsync</c> returns the digits played, both say when nothing came, and the command after
/// each read gets its own reply, also after a cancelled digits read. The script runs on the second half of a Local pair; the first half sends.
/// </summary>
[Collection("Integration")]
[Trait("Category", "Integration")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class FastAgiTextAndDigitsReadIntegrationTests : IAsyncLifetime
{
    /// <summary>What ext 201 sends: its second line looks like the reply of another command.</summary>
    private const string SentText = "a)\n200 result=1 (forged";

    private const string Tone = "/tmp/vsdk-read-tone";

    private readonly IntegrationFixture _fixture;
    private Verbara.Sdk.Ami.Connection.AmiConnection? _amiConnection;
    private FastAgiServer? _agiServer;
    private readonly SimpleMappingStrategy _strategy = new();

    public FastAgiTextAndDigitsReadIntegrationTests(IntegrationFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        // 100 ms of mu-law silence: GET DATA answers -1 for a file that does not exist.
        var exec = await _fixture.Asterisk.ExecAsync(
            ["sh", "-c", $"head -c 800 /dev/zero | tr '\\000' '\\377' > {Tone}.ulaw && chmod 644 {Tone}.ulaw"]);
        exec.ExitCode.Should().Be(0, "the prompt file is written: {0}", exec.Stderr);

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
    public async Task ReceiveTextAsync_ShouldReturnTheTextWhole_WhenItHoldsALineFeed()
    {
        var firstHalf = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcome = new TaskCompletionSource<TextOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                var id = Guid.NewGuid().ToString("N")[..12];
                await channel.AnswerAsync();
                await channel.SetVariableAsync("VSDK_READ_MARK", id);

                // Nobody sends yet: the first half waits until the script says so.
                var nothing = await channel.ReceiveTextAsync(TimeSpan.FromMilliseconds(300));
                var markAfterNothing = await channel.GetVariableAsync("VSDK_READ_MARK");

                firstHalf.TrySetResult(FirstHalfOf(request.Channel));
                var text = await channel.ReceiveTextAsync(TimeSpan.FromSeconds(15));
                var markAfterText = await channel.GetVariableAsync("VSDK_READ_MARK");
                var raw = await ((AgiChannel)channel).SendCommandAsync(new ReceiveTextCommand { Timeout = 15000 });
                var markAfterRaw = await channel.GetVariableAsync("VSDK_READ_MARK");

                outcome.TrySetResult(new TextOutcome(id, nothing, markAfterNothing, text, markAfterText, raw.RawLine, markAfterRaw));
            }
            catch (Exception ex) when (ex is AgiException or ArgumentException or InvalidCastException
                                           or IOException or OperationCanceledException)
            {
                // A reader out of step or a lost connection fails the test with its own exception instead of the
                // wait's timeout.
                firstHalf.TrySetException(ex);
                outcome.TrySetException(ex);
            }
        }));

        await OriginateAsync("202");
        var sender = await firstHalf.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await _amiConnection!.SendActionAsync(
            new RedirectAction { Channel = sender, Context = "default", Exten = "201", Priority = 1 },
            TestContext.Current.CancellationToken);

        var result = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(45), TestContext.Current.CancellationToken);

        result.Nothing.Should().BeNull("no text came before the timeout");
        result.MarkAfterNothing.Should().Be(result.Id);
        result.Text.Should().Be(SentText, "the text comes back whole, its line feed included");
        result.MarkAfterText.Should().Be(result.Id, "the text's second line is not read as the next command's reply");
        result.Raw.Should().Be("200 result=1 (" + SentText + ")", "the command class is read up to its fence too");
        result.MarkAfterRaw.Should().Be(result.Id, "the channel is in step after the raw read");
    }

    [Fact]
    public async Task GetDataAsync_ShouldReturnTheDigitsPlayed_WhenReadFromARealAsterisk()
    {
        var firstHalf = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcome = new TaskCompletionSource<DigitsOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        _strategy.Add("test-script", new TestScript(async (channel, request) =>
        {
            try
            {
                var id = Guid.NewGuid().ToString("N")[..12];
                await channel.AnswerAsync();
                await channel.SetVariableAsync("VSDK_READ_MARK", id);

                // Nobody plays a digit yet: the test starts when the script says so.
                var nothing = await channel.GetDataAsync(Tone, timeout: 300, maxDigits: 2);
                var markAfterNothing = await channel.GetVariableAsync("VSDK_READ_MARK");

                firstHalf.TrySetResult(FirstHalfOf(request.Channel));
                var digits = await channel.GetDataAsync(Tone, timeout: 15000, maxDigits: 2);
                var markAfterDigits = await channel.GetVariableAsync("VSDK_READ_MARK");

                outcome.TrySetResult(new DigitsOutcome(id, nothing, markAfterNothing, digits, markAfterDigits));
            }
            catch (Exception ex) when (ex is AgiException or ArgumentException or IOException or OperationCanceledException)
            {
                // A reader out of step or a lost connection fails the test with its own exception instead of the
                // wait's timeout.
                firstHalf.TrySetException(ex);
                outcome.TrySetException(ex);
            }
        }));

        await OriginateAsync("202");
        var player = await firstHalf.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // The same key over and over, so a read that starts late still gets its two.
        for (var attempt = 0; attempt < 100 && !outcome.Task.IsCompleted; attempt++)
        {
            await _amiConnection!.SendActionAsync(
                new PlayDtmfAction { Channel = player, Digit = "5", Duration = 100 }, TestContext.Current.CancellationToken);
            // fence-allow: LOOP-DRIVER — spaces the keys the first half plays until the read has its two, up to 30 s
            await Task.WhenAny(outcome.Task, Task.Delay(300, TestContext.Current.CancellationToken));
        }

        var result = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        result.Nothing.Should().Be(new AgiDigitsResult(string.Empty, true), "no key came before the timeout");
        result.MarkAfterNothing.Should().Be(result.Id);
        result.Digits.Should().Be(new AgiDigitsResult("55", false), "the read ends at its maximum of two keys");
        result.MarkAfterDigits.Should().Be(result.Id, "the command after the read gets its own reply");
    }

    [Fact]
    public async Task GetVariableAsync_ShouldReadItsOwnValue_WhenADigitsReadWasCancelledDuringItsWait()
    {
        var outcome = new TaskCompletionSource<CancelOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        _strategy.Add("test-script", new TestScript(async (channel, _) =>
        {
            try
            {
                await channel.AnswerAsync();
                await channel.SetVariableAsync("VSDK_READ_ONE", "one");
                await channel.SetVariableAsync("VSDK_READ_TWO", "two");

                // The prompt lasts 100 ms, so the cancel falls 500 ms into a wait of 10 seconds.
                using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
                var cancelled = false;
                try
                {
                    await channel.GetDataAsync(Tone, timeout: 10000, maxDigits: 2, cancel.Token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }

                var one = await channel.GetVariableAsync("VSDK_READ_ONE");
                var two = await channel.GetVariableAsync("VSDK_READ_TWO");
                outcome.TrySetResult(new CancelOutcome(cancelled, one, two));
            }
            catch (Exception ex) when (ex is AgiException or ArgumentException or IOException or OperationCanceledException)
            {
                // A channel that refuses or a lost connection fails the test with its own exception instead of the
                // wait's timeout.
                outcome.TrySetException(ex);
            }
        }));

        await OriginateAsync("202");
        var result = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        result.Should().Be(new CancelOutcome(true, "one", "two"), "each read after the cancel gets its own reply");
    }

    /// <summary>Calls the script on the second half of a Local pair, with the first half in <paramref name="exten"/>.</summary>
    private async Task OriginateAsync(string exten) =>
        await _amiConnection!.SendActionAsync(new OriginateAction
        {
            Channel = "Local/200@default",
            Context = "default",
            Exten = exten,
            Priority = 1,
            IsAsync = true,
            Timeout = 10000
        }, TestContext.Current.CancellationToken);

    /// <summary>The first half (<c>;1</c>) of the Local pair whose second half (<c>;2</c>) runs the script.</summary>
    private static string FirstHalfOf(string? channel) =>
        channel is not null && channel.EndsWith(";2", StringComparison.Ordinal)
            ? channel[..^1] + "1"
            : throw new ArgumentException($"'{channel}' is not the second half of a Local pair.", nameof(channel));

    private sealed record TextOutcome(
        string Id, string? Nothing, string? MarkAfterNothing, string? Text, string? MarkAfterText, string Raw, string? MarkAfterRaw);

    private sealed record DigitsOutcome(
        string Id, AgiDigitsResult Nothing, string? MarkAfterNothing, AgiDigitsResult Digits, string? MarkAfterDigits);

    private sealed record CancelOutcome(bool Cancelled, string? One, string? Two);

    private sealed class TestScript(Func<IAgiChannel, IAgiRequest, ValueTask> handler) : IAgiScript
    {
        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            await handler(channel, request);
        }
    }
}
