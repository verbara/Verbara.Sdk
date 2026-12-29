namespace Verbara.Sdk.FunctionalTests.Layer5_Integration.NetworkPartition;

using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Enums;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using FluentAssertions;

/// <summary>
/// The connection is reset while one response is still arriving: its first fields have been read and its end never comes.
/// </summary>
[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class ResetMidResponseTests : FunctionalTestBase
{
    private const string ProxyName = ToxiproxyFixture.AmiProxyName;
    private const string Slow = "slow-response";
    private const string Joint = "joint";
    private const string Reset = "reset-mid-response";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task PendingAction_ShouldFailAndLeaveNothingBehind_WhenTheConnectionIsResetMidResponse()
    {
        var sockets = new WatchedSocketFactory("\nOutput: ");
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.Hostname = ToxiproxyControl.ProxyListenHost;
            opts.Port = ToxiproxyControl.ProxyAmiPort;
            opts.ReconnectInitialDelay = TimeSpan.FromMilliseconds(500);
            // So that only the reset can end the pending action: neither its own timeout nor a heartbeat may.
            opts.DefaultResponseTimeout = TimeSpan.FromMinutes(5);
            opts.EnableHeartbeat = false;
        }, sockets);
        var notifications = new NotificationLog();
        await connection.ConnectAsync(TestContext.Current.CancellationToken);
        connection.StateChanged += notifications.Add;
        connection.Reconnected += notifications.AddReconnected;

        try
        {
            // 1 KB a second, so a response of many KB is still arriving when a test process that stalled resets it. Toxiproxy
            // flushes what a toxic holds when another is added right after it; the idle one in between takes that, and the
            // slow one keeps its pace.
            await ToxiproxyControl.AddToxicAsync(ProxyName, Slow, "bandwidth", "downstream",
                new Dictionary<string, object> { ["rate"] = 1 });
            await ToxiproxyControl.AddToxicAsync(ProxyName, Joint, "latency", "downstream",
                new Dictionary<string, object> { ["latency"] = 0 });

            var pending = connection.SendActionAsync(new CommandAction { Command = "core show help" }, TestContext.Current.CancellationToken).AsTask();
            (await Eventually.CompletesAsync(sockets.Seen, Bound)).Should().BeTrue("the first part of the response arrives");
            await ToxiproxyControl.AddToxicAsync(ProxyName, Reset, "reset_peer", "downstream",
                new Dictionary<string, object> { ["timeout"] = 0 });

            var failure = await Record.ExceptionAsync(() => pending.WaitAsync(Bound, TestContext.Current.CancellationToken));
            await ToxiproxyControl.RemoveToxicAsync(ProxyName, Reset);
            await ToxiproxyControl.RemoveToxicAsync(ProxyName, Slow);
            LogCapture.Entries.Where(e => e.EventId.Name == "FragmentDiscarded").Select(e => e.Message)
                .Should().ContainSingle("the reset cut a message in the middle")
                .Which.Should().MatchRegex("type=Response: Success fields=[1-9]");
            failure.Should().BeAssignableTo<OperationCanceledException>("the answer to that action can no longer come");

            (await Eventually.CompletesAsync(notifications.Reconnected, Bound)).Should().BeTrue(
                "the client reconnects by itself; it announced {0}", string.Join(" | ", notifications.Snapshot()));
            connection.State.Should().Be(AmiConnectionState.Connected);
            var next = await connection.SendActionAsync(new PingAction(), TestContext.Current.CancellationToken);
            next.Response.Should().Be("Success");
            next.RawFields!.Keys.Should().BeEquivalentTo(["Response", "ActionID", "Ping", "Timestamp"],
                "nothing of the response that was cut is in the next one");
        }
        finally
        {
            await ToxiproxyControl.TryRemoveToxicAsync(ProxyName, Reset);
            await ToxiproxyControl.TryRemoveToxicAsync(ProxyName, Slow);
            await ToxiproxyControl.TryRemoveToxicAsync(ProxyName, Joint);
        }
    }
}
