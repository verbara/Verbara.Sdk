using System.Net.WebSockets;
using Verbara.Sdk.VoiceAi.AudioSocket;
using Verbara.Sdk.VoiceAi.OpenAiRealtime.FunctionCalling;
using Verbara.Sdk.VoiceAi.OpenAiRealtime.Tests.Internal;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Verbara.Sdk.VoiceAi.OpenAiRealtime.Tests.Bridge;

/// <summary>
/// The setup window: everything between entering <c>HandleSessionAsync</c> and the loops starting.
/// A cancel landing there used to escape as a fault and skip the terminal block entirely, because
/// the <c>finally</c> that owns the close, the session counters, the duration histogram and the
/// end-of-session log was attached to the <em>inner</em> try. See ADR-0053.
/// </summary>
/// <remarks>
/// Both endings of that window are exercised here, and the pair is the point: widening the try so a
/// cancelled connect stops being a failure is only correct if a <em>broken</em> connect still is.
/// One test without the other proves half of ADR-0053 and would be satisfied by a `catch` that
/// swallowed everything.
/// </remarks>
public sealed class OpenAiRealtimeBridgeSetupWindowTests
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    private const string MeterName = "Verbara.Sdk.VoiceAi.OpenAiRealtime";

    [Fact]
    public async Task HandleSessionAsync_ShouldEndCleanlyAndStayAccountedFor_WhenCancelledDuringConnect()
    {
        // Arrange — the peer accepts the TCP connection and never sends the 101, so the connect can
        // only be ended by the token. Nothing here waits on a clock.
        await using var stalled = new StalledHandshakeListener();
        stalled.Start();

        var (session, audioServer, client) = await CreateAudioSessionAsync();
        var log = new RecordingLogger<OpenAiRealtimeBridge>();
        await using var bridge = CreateBridge(stalled.Port, log);
        using var metrics = new MeterCapture(MeterName);
        using var cts = new CancellationTokenSource();

        // Act — the cancelled token goes to the subject and nowhere else (ADR-0052 F3)
        var sessionTask = bridge.HandleSessionAsync(session, cts.Token).AsTask();
        await stalled.RequestReceived.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);   // the connect is demonstrably in flight
        await cts.CancelAsync();

        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert — all of it in one scope, so a pre-fix run reports the whole defect at once
        using (new AssertionScope())
        {
            fault.Should().BeNull("a cancellation the caller asked for is not a fault");
            metrics.Get("openai_realtime.sessions.started").Should().Be(1);
            metrics.Get("openai_realtime.sessions.cancelled").Should()
                .Be(1, "the terminal block must run wherever the cancel landed");
            metrics.Get("openai_realtime.sessions.completed").Should().Be(0, "a cancelled session is not completed");
            metrics.Get("openai_realtime.sessions.failed").Should().Be(0);
            metrics.GetDouble("openai_realtime.session.duration_ms").Should().BeGreaterThan(0);
            log.Entries.Should().Contain(e => e.EventId.Name == "SessionEnded");
            log.Entries.Should().NotContain(
                e => e.EventId.Name == "WebSocketConnected",
                "the handshake never completed, so no transport was ever open to close politely");
        }

        await CleanupAsync(client, audioServer);
    }

    [Fact]
    public async Task HandleSessionAsync_ShouldEndCleanlyAndStayAccountedFor_WhenCancelledBeforeConnect()
    {
        // Arrange — the entry edge: the token is already cancelled when the bridge is called.
        await using var stalled = new StalledHandshakeListener();
        stalled.Start();

        var (session, audioServer, client) = await CreateAudioSessionAsync();
        var log = new RecordingLogger<OpenAiRealtimeBridge>();
        await using var bridge = CreateBridge(stalled.Port, log);
        using var metrics = new MeterCapture(MeterName);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Act
        var fault = await Record.ExceptionAsync(
            () => bridge.HandleSessionAsync(session, cts.Token).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            fault.Should().BeNull("a cancellation the caller asked for is not a fault");
            metrics.Get("openai_realtime.sessions.cancelled").Should().Be(1, "the caller's token ended the session");
            metrics.Get("openai_realtime.sessions.completed").Should().Be(0, "a cancelled session is not completed");
            metrics.Get("openai_realtime.sessions.failed").Should().Be(0);
            log.Entries.Should().Contain(e => e.EventId.Name == "SessionEnded");
        }

        await CleanupAsync(client, audioServer);
    }

    [Fact]
    public async Task HandleSessionAsync_ShouldCountAFailureAndRethrow_WhenTheHandshakeIsRejected()
    {
        // Arrange — the peer answers the upgrade with 401 instead of 101, so ConnectAsync fails for
        // a reason no token had anything to do with: the other classification of the same window.
        await using var rejecting = new RejectingHandshakeListener();
        rejecting.Start();

        var (session, audioServer, client) = await CreateAudioSessionAsync();
        var log = new RecordingLogger<OpenAiRealtimeBridge>();
        await using var bridge = CreateBridge(rejecting.Port, log);
        using var metrics = new MeterCapture(MeterName);

        // Act — an uncancelled token, so nothing here can be mistaken for a requested shutdown
        var fault = await Record.ExceptionAsync(
            () => bridge.HandleSessionAsync(session, CancellationToken.None).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert
        using (new AssertionScope())
        {
            fault.Should().BeOfType<WebSocketException>(
                "the caller has to learn its session never started; swallowing here would leave it "
                + "holding a channel it believes is being handled");
            metrics.Get("openai_realtime.sessions.started").Should().Be(1);
            metrics.Get("openai_realtime.sessions.failed").Should()
                .Be(1, "a handshake the far end refused is exactly what this counter is for");
            metrics.Get("openai_realtime.sessions.completed").Should()
                .Be(0, "counting this as completed is the misreading ADR-0053 exists to prevent");
            metrics.GetDouble("openai_realtime.session.duration_ms").Should()
                .BeGreaterThan(0, "the terminal block runs on the failure path too");
            log.Entries.Should().Contain(e => e.EventId.Name == "SessionError");
            log.Entries.Should().Contain(e => e.EventId.Name == "SessionEnded");
        }

        await CleanupAsync(client, audioServer);
    }

    [Fact]
    public async Task HandleSessionAsync_ShouldCountAFailureAndRethrow_WhenTheUpgradeIsNeverAnswered()
    {
        // Arrange — the peer takes the connection and never answers the upgrade, and nobody cancels.
        // Without a bound on the connect this held the session past the caller's hangup and past the
        // AudioSocket server's stop, and counted it completed only when the host finally cancelled.
        // The bound runs on the bridge's clock, so the test moves it instead of waiting it out.
        await using var stalled = new StalledHandshakeListener();
        stalled.Start();

        var (session, audioServer, client) = await CreateAudioSessionAsync();
        var clock = new FakeTimeProvider();
        var log = new RecordingLogger<OpenAiRealtimeBridge>();
        await using var bridge = CreateBridge(stalled.Port, log);
        bridge.TimeProvider = clock;
        using var metrics = new MeterCapture(MeterName);

        // Act — an uncancelled token, so only the bound can end the connect
        var sessionTask = bridge.HandleSessionAsync(session, CancellationToken.None).AsTask();
        await stalled.RequestReceived.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);   // the upgrade is on the wire, unanswered
        var armedDue = await clock.TimersArmed.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        clock.Advance(armedDue);

        var fault = await Record.ExceptionAsync(() => sessionTask.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));

        // Assert — the classification of a refused upgrade, in a type no caller can read as its own
        // cancel. The exception's type goes last: a failed type check ends the scope at its `Which`.
        using (new AssertionScope())
        {
            armedDue.Should().Be(TimeSpan.FromSeconds(5), "the bridge's connect bound is five seconds");
            sessionTask.Status.Should().Be(TaskStatus.Faulted, "a failed connect faults the session, it does not cancel it");
            metrics.Get("openai_realtime.sessions.started").Should().Be(1);
            metrics.Get("openai_realtime.sessions.failed").Should()
                .Be(1, "an upgrade that never completed is a failed session");
            metrics.Get("openai_realtime.sessions.completed").Should().Be(0);
            metrics.GetDouble("openai_realtime.session.duration_ms").Should()
                .BeGreaterThan(0, "the terminal block runs on the failure path too");
            log.Entries.Should().Contain(e => e.EventId.Name == "SessionError");
            log.Entries.Should().Contain(e => e.EventId.Name == "SessionEnded");
            log.Entries.Should().NotContain(e => e.EventId.Name == "WebSocketConnected");
            fault.Should().BeOfType<WebSocketException>(
                    "an upgrade the far end never answered is a failed connect, not a cancellation the caller asked for")
                .Which.InnerException.Should().BeOfType<TimeoutException>();
        }

        await CleanupAsync(client, audioServer);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static async Task<(AudioSocketSession session, AudioSocketServer audioServer, AudioSocketClient client)>
        CreateAudioSessionAsync()
    {
        var audioServer = new AudioSocketServer(
            new AudioSocketOptions { Port = 0 },
            NullLogger<AudioSocketServer>.Instance);

        var tcs = new TaskCompletionSource<AudioSocketSession>();
        audioServer.OnSessionStarted += session =>
        {
            tcs.TrySetResult(session);
            return ValueTask.CompletedTask;
        };

        await audioServer.StartAsync(CancellationToken.None);

        var client = new AudioSocketClient("127.0.0.1", audioServer.BoundPort, Guid.NewGuid());
        await client.ConnectAsync(CancellationToken.None);

        var session = await tcs.Task.WaitAsync(SignalTimeout);
        return (session, audioServer, client);
    }

    private static OpenAiRealtimeBridge CreateBridge(int port, ILogger<OpenAiRealtimeBridge> logger)
    {
        var options = Options.Create(new OpenAiRealtimeOptions
        {
            ApiKey = "test-key",
            Model = "gpt-4o-realtime-preview",
            Voice = "alloy",
            InputFormat = Audio.AudioFormat.Slin16Mono8kHz,
        });
        var bridge = new OpenAiRealtimeBridge(
            options, new RealtimeFunctionRegistry([]), logger)
        {
            BaseUri = new Uri($"ws://127.0.0.1:{port}/"),
        };
        return bridge;
    }

    private static async Task CleanupAsync(AudioSocketClient client, AudioSocketServer audioServer)
    {
        await client.DisposeAsync();
        await audioServer.StopAsync(CancellationToken.None);
        await audioServer.DisposeAsync();
    }
}
