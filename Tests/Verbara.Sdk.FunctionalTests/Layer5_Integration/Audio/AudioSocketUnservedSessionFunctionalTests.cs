namespace Verbara.Sdk.FunctionalTests.Layer5_Integration.Audio;

using System.Diagnostics;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using VoiceAiAudioSocketOptions = Verbara.Sdk.VoiceAi.AudioSocket.AudioSocketOptions;
using VoiceAiAudioSocketServer = Verbara.Sdk.VoiceAi.AudioSocket.AudioSocketServer;

/// <summary>
/// A real Asterisk dials the Voice AI AudioSocket server, whose only subscriber returns without touching the session,
/// with a caller that keeps sending audio. The server hangs the session up once its
/// <see cref="VoiceAiAudioSocketOptions.UnservedSessionTimeout"/> runs out, and <c>AudioSocket()</c> returns: the
/// dialplan goes on to the <c>UserEvent</c> extension 712 sends after it.
/// </summary>
/// <remarks>
/// Before this deadline the same call held the caller in silence for as long as the caller stayed: Asterisk's own
/// inactivity cut does not apply while the caller sends media, and the server read the connection and never answered.
/// The dialplan is half the test: <c>docker/functional/asterisk-config/extensions.conf</c> extension 712 names the UUID
/// and the port below and sends the event after <c>AudioSocket()</c>.
/// </remarks>
[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class AudioSocketUnservedSessionFunctionalTests : FunctionalTestBase
{
    /// <summary>The UUID extension 712 names. The same literal appears in the dialplan.</summary>
    private const string DialplanUuid = "9c2f4e71-3b8a-4d16-a5e0-7f1b6d2c8e93";

    /// <summary>The port extension 712 dials.</summary>
    private const int Port = 19094;

    /// <summary>The event extension 712 sends once <c>AudioSocket()</c> has returned.</summary>
    private const string ReturnedEvent = "AudioSocketUnservedReturned";

    /// <summary>The deadline under test: short, so the call is returned well inside the bound below.</summary>
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

    /// <summary>Bounds a failure only. Without the deadline the dialplan never reaches the event while the caller stays.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(45);

    public AudioSocketUnservedSessionFunctionalTests()
        : base("Verbara.Sdk.VoiceAi.AudioSocket")
    {
    }

    [Fact]
    public async Task UnservedSession_ShouldBeHungUpAndTheDialplanShouldGoOn_WhenNobodyTouchesItWithinTheDeadline()
    {
        // Arrange — one subscriber that returns at once and never reads, writes or hangs the session up
        var started = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hungUp = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new VoiceAiAudioSocketServer(
            new VoiceAiAudioSocketOptions
            {
                Port = Port,
                ConnectionTimeout = Bound,
                UnservedSessionTimeout = Deadline,
            },
            LoggerFactory.CreateLogger<VoiceAiAudioSocketServer>());
        server.OnSessionStarted += session =>
        {
            if (session.ChannelId.ToString() == DialplanUuid)
            {
                session.OnHangup += () => hungUp.TrySetResult(Stopwatch.GetTimestamp());
                started.TrySetResult(Stopwatch.GetTimestamp());
            }

            return ValueTask.CompletedTask;
        };
        await server.StartAsync(CancellationToken.None);

        await using var ami = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(20);
            opts.AutoReconnect = false;
        });
        await ami.ConnectAsync(TestContext.Current.CancellationToken);
        var returned = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = ami.Subscribe(new UserEventObserver(ReturnedEvent, () => returned.TrySetResult(Stopwatch.GetTimestamp())));

        // Act — the caller half plays Milliwatt into the call, so Asterisk's own silence cut never applies
        await ami.SendActionAsync(new OriginateAction
        {
            Channel = "Local/712@test-functional",
            Application = "Milliwatt",
            IsAsync = true,
            Timeout = 20000,
            ActionId = "voiceai-audiosocket-unserved-01",
        }, TestContext.Current.CancellationToken);

        var startedAt = await WithinAsync(started.Task, Bound);
        var hungUpAt = await WithinAsync(hungUp.Task, Bound);
        var returnedAt = await WithinAsync(returned.Task, Bound);

        // Assert
        using (new AssertionScope())
        {
            startedAt.Should().NotBeNull("a real Asterisk dialled the server and identified the call");
            hungUpAt.Should().NotBeNull("the server hangs up the session nobody touched");
            returnedAt.Should().NotBeNull(
                "after the server's hangup frame AudioSocket() returns and the dialplan goes on to the UserEvent; "
                + "without the deadline the caller stays held and the event never comes");
            if (startedAt is not null && hungUpAt is not null)
            {
                Stopwatch.GetElapsedTime(startedAt.Value, hungUpAt.Value).Should().BeGreaterThanOrEqualTo(
                    Deadline - TimeSpan.FromMilliseconds(50), "the session is hung up at the deadline, not before");
            }

            MetricsCapture.Get("audiosocket.sessions.unserved").Should().BeGreaterThanOrEqualTo(1, "the unserved session is counted");
            LogCapture.Entries.Should().Contain(
                e => e.Level == LogLevel.Warning && e.Message.Contains(DialplanUuid, StringComparison.Ordinal),
                "one Warning names the channel id");
        }
    }

    private static async Task<long?> WithinAsync(Task<long> task, TimeSpan timeout)
    {
        try
        {
            return await task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>Calls <c>onEvent</c> for each AMI <c>UserEvent</c> named <c>name</c>.</summary>
    private sealed class UserEventObserver(string name, Action onEvent) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is UserEventEvent userEvent && string.Equals(userEvent.UserEvent, name, StringComparison.Ordinal))
                onEvent();
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }
}
