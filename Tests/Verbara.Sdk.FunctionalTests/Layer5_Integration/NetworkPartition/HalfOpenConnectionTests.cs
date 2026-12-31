namespace Verbara.Sdk.FunctionalTests.Layer5_Integration.NetworkPartition;

using System.Diagnostics;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Enums;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using FluentAssertions;
using AmiConnection = Verbara.Sdk.Ami.Connection.AmiConnection;

/// <summary>
/// The connection looks open and Asterisk no longer answers: only the heartbeat can tell. It must notice within one
/// interval and one unanswered ping, and be back once the fault is gone. The other direction, where nothing arrives from
/// Asterisk at all, is <see cref="ConnectionCutTests.RestoreAfterPartition_ShouldReconnectCleanly"/>.
/// </summary>
[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class HalfOpenConnectionTests : FunctionalTestBase
{
    private const string ProxyName = ToxiproxyFixture.AmiProxyName;
    private const string ToxicName = "half-open";

    // Long enough that a test process that stalls for some seconds still sees the fault in place before the heartbeat does.
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(8);

    // One interval, plus the 2 s an action waits for its answer (shorter than HeartbeatTimeout), plus 7 s for a machine
    // that stalls. A client that needed a second unanswered ping would take 18 s.
    private static readonly TimeSpan DetectionBound = TimeSpan.FromSeconds(17);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Heartbeat_ShouldDetectAndReconnect_WhenOnlyWhatTheClientSendsIsLost()
    {
        var marker = $"half-open-{Guid.NewGuid():N}";
        await using var other = AmiConnectionFactory.Create(LoggerFactory, static opts => opts.DefaultResponseTimeout = Bound);
        await other.ConnectAsync(TestContext.Current.CancellationToken);
        await using var connection = CreateObserved();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.OnEvent += evt =>
        {
            if (evt.RawFields?.GetValueOrDefault("UserEvent") == marker)
                received.TrySetResult();
            return ValueTask.CompletedTask;
        };

        await AssertDetectedAndBackAsync(connection,
            fault: () => ToxiproxyControl.AddToxicAsync(ProxyName, ToxicName, "timeout", "upstream",
                new Dictionary<string, object> { ["timeout"] = 0 }),
            witness: async () =>
            {
                await other.SendActionAsync(new RawAction("UserEvent").Add("UserEvent", marker), TestContext.Current.CancellationToken);
                (await Eventually.CompletesAsync(received.Task, HeartbeatInterval)).Should().BeTrue(
                    "Asterisk still reaches the client: only the client's own direction is lost");
            },
            lift: () => ToxiproxyControl.RemoveToxicAsync(ProxyName, ToxicName),
            cleanUp: () => ToxiproxyControl.TryRemoveToxicAsync(ProxyName, ToxicName));
    }

    [Fact]
    public async Task Heartbeat_ShouldDetectAndReconnect_WhenAsteriskIsFrozen()
    {
        await using var connection = CreateObserved();

        await AssertDetectedAndBackAsync(connection,
            fault: () => DockerControl.PauseContainerAsync(),
            witness: async () => (await IsPausedAsync()).Should().BeTrue("the container is frozen, not stopped and not running"),
            lift: () => DockerControl.UnpauseContainerAsync(),
            cleanUp: async () =>
            {
                if (await IsPausedAsync())
                    await DockerControl.UnpauseContainerAsync();
            });
    }

    private AmiConnection CreateObserved() => AmiConnectionFactory.Create(LoggerFactory, opts =>
    {
        opts.Hostname = ToxiproxyControl.ProxyListenHost;
        opts.Port = ToxiproxyControl.ProxyAmiPort;
        opts.HeartbeatInterval = HeartbeatInterval;
        opts.HeartbeatTimeout = TimeSpan.FromSeconds(3);
        opts.ReconnectInitialDelay = TimeSpan.FromMilliseconds(500);
    });

    private async Task AssertDetectedAndBackAsync(
        AmiConnection connection, Func<Task> fault, Func<Task> witness, Func<Task> lift, Func<Task> cleanUp)
    {
        var notifications = new NotificationLog();
        await connection.ConnectAsync(TestContext.Current.CancellationToken);
        connection.State.Should().Be(AmiConnectionState.Connected);
        connection.StateChanged += notifications.Add;
        connection.Reconnected += notifications.AddReconnected;

        try
        {
            await fault();
            var since = Stopwatch.GetTimestamp();
            await witness();
            notifications.LeftConnected.IsCompleted.Should().BeFalse("the fault was seen in place before the client noticed it");

            var detected = await Eventually.CompletesAsync(notifications.LeftConnected, Bound);
            var elapsed = Stopwatch.GetElapsedTime(since);

            // Lifted as soon as it is noticed: an attempt left pending longer than ConnectionTimeout would fail, and the
            // backoff that follows is not what this test measures.
            await lift();
            detected.Should().BeTrue("the heartbeat notices a connection that no longer answers");
            elapsed.Should().BeLessThanOrEqualTo(DetectionBound);
            LogCapture.Entries.Should().ContainSingle(e => e.EventId.Name == "HeartbeatTimeout",
                "it is the heartbeat that noticed, not a closed socket");

            (await Eventually.CompletesAsync(notifications.Reconnected, Bound)).Should().BeTrue(
                "the client comes back by itself once Asterisk answers again; it announced {0}",
                string.Join(" | ", notifications.Snapshot()));
            connection.State.Should().Be(AmiConnectionState.Connected);
            var response = await connection.SendActionAsync(new PingAction(), TestContext.Current.CancellationToken);
            response.Response.Should().Be("Success");
        }
        finally
        {
            await cleanUp();
        }
    }

    private static async Task<bool> IsPausedAsync() =>
        (await DockerCli.RunAsync(["inspect", "--format", "{{.State.Paused}}", DockerControl.DefaultContainerName!])) is ["true"];
}
