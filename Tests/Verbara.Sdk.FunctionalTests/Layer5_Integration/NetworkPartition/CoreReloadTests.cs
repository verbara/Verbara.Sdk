namespace Verbara.Sdk.FunctionalTests.Layer5_Integration.NetworkPartition;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Enums;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using Verbara.Sdk.Live.Server;
using FluentAssertions;
using AmiConnection = Verbara.Sdk.Ami.Connection.AmiConnection;

/// <summary>
/// An operator runs <c>core reload</c> while calls are up: the client keeps its session and the channels it knows, and
/// goes on learning new ones.
/// </summary>
[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class CoreReloadTests : FunctionalTestBase
{
    // Each Local call is two channels. Other tests may leave a call of theirs ending, so only these count.
    private const string HeldChannel = "Local/180@test-functional";
    private const int Calls = 25;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task CoreReload_ShouldKeepTheSessionAndTheChannels_WhenFiftyChannelsAreUp()
    {
        await using var control = AmiConnectionFactory.Create(LoggerFactory);
        await control.ConnectAsync(TestContext.Current.CancellationToken);
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.Hostname = ToxiproxyControl.ProxyListenHost;
            opts.Port = ToxiproxyControl.ProxyAmiPort;
        });
        var reloads = new ConcurrentQueue<string?>();
        var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.OnEvent += evt =>
        {
            if (evt is ReloadEvent reload)
            {
                reloads.Enqueue(reload.Module);
                reloaded.TrySetResult();
            }

            return ValueTask.CompletedTask;
        };
        await connection.ConnectAsync(TestContext.Current.CancellationToken);
        await using var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            for (var i = 0; i < Calls; i++)
                await CallAsync(control);
            var before = await SameChannelsAsync(server, Calls * 2);
            var notifications = new NotificationLog();
            connection.StateChanged += notifications.Add;

            // From the console, not from an action of the connection under test.
            var command = await AsteriskAsync("core reload");
            command.ExitCode.Should().Be(0, "stderr: {0}", command.Stderr);
            (await Eventually.CompletesAsync(reloaded.Task, Bound)).Should().BeTrue("Asterisk tells the client that it reloaded");

            Known(server).Should().BeEquivalentTo(before, "the reload changed no channel the client knows");
            (await AsteriskChannelsAsync()).Should().BeEquivalentTo(before, "the reload hung up no call");

            // Two lists that never change are equal on a dead connection too: a new call must reach this one.
            await CallAsync(control);
            (await SameChannelsAsync(server, (Calls + 1) * 2)).Should().Contain(before);

            reloads.Should().Equal("All");
            notifications.Snapshot().Should().BeEmpty("the session was never lost");
            connection.State.Should().Be(AmiConnectionState.Connected);
            var response = await connection.SendActionAsync(new PingAction(), TestContext.Current.CancellationToken);
            response.Response.Should().Be("Success");
        }
        finally
        {
            await AsteriskAsync("channel request hangup all");
            await Eventually.HoldsAsync(async () => (await AsteriskChannelsAsync()).Length == 0, Bound);
        }
    }

    private static async Task CallAsync(AmiConnection control)
    {
        var response = await control.SendActionAsync(new OriginateAction
        {
            Channel = HeldChannel + "/n",
            Application = "Wait",
            Data = "600",
            IsAsync = true,
        }, TestContext.Current.CancellationToken);
        response.Response.Should().Be("Success");
    }

    /// <summary>Waits until Asterisk and the client both hold <paramref name="count"/> channels, the same ones, and returns them.</summary>
    private static async Task<string[]> SameChannelsAsync(VerbaraServer server, int count)
    {
        string[] asterisk = [];
        await Eventually.HoldsAsync(async () =>
        {
            asterisk = await AsteriskChannelsAsync();
            return asterisk.Length == count && Known(server).ToHashSet(StringComparer.Ordinal).SetEquals(asterisk);
        }, Bound);
        asterisk.Should().HaveCount(count);
        Known(server).Should().BeEquivalentTo(asterisk);
        return asterisk;
    }

    private static string[] Known(VerbaraServer server) =>
        [.. server.Channels.ActiveChannels.Where(c => c.Name.StartsWith(HeldChannel, StringComparison.Ordinal)).Select(c => c.UniqueId)];

    /// <summary>The unique ids Asterisk itself lists: the last of the fields, separated by <c>!</c>, of each line.</summary>
    private static async Task<string[]> AsteriskChannelsAsync() =>
        [.. (await AsteriskAsync("core show channels concise")).Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith(HeldChannel, StringComparison.Ordinal))
            .Select(line => line[(line.LastIndexOf('!') + 1)..])];

    private static Task<DotNet.Testcontainers.Containers.ExecResult> AsteriskAsync(string command) =>
        DockerControl.Container!.ExecAsync(["asterisk", "-rx", command], TestContext.Current.CancellationToken);
}
