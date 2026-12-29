using System.Diagnostics;
using FluentAssertions;
using Xunit;

namespace Verbara.Sdk.Push.Nats.IntegrationTests;

/// <summary>
/// The broker behind a running bridge goes away and comes back. What the application publishes meanwhile reaches the
/// subscribers afterwards, or the bridge says which event it could not publish; and the bridge returns by itself.
/// </summary>
/// <remarks>
/// Not claimed: the order of the events held during the outage, nor anything about one published before the bridge's client
/// noticed the cut. Core NATS delivers at most once, and such an event may be lost in the socket.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class NatsBridgeBrokerRestartTests(RestartableNats nats) : IClassFixture<RestartableNats>
{
    private static readonly TimeSpan Outage = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Bridge_ShouldPublishAgain_WhenItConnectedBeforeTheBrokerRestarted()
    {
        await using var run = await StartAsync();

        await nats.StopAsync();
        (await HoldsAsync(() => run.SawTheCutAt != 0)).Should().BeTrue("the bridge lost the connection it had");
        await BringTheBrokerBackAsync(run);
        await nats.LetBridgeInAsync();
        var published = run.Published.Count;
        await run.PublishAsync();

        (await HoldsAsync(() => run.Received.Any(e => e.Number == published))).Should().BeTrue(
            "the bridge that was connected before the stop is back at the same address");
    }

    [Fact]
    public async Task Bridge_ShouldDeliverOrNameEveryEvent_WhenPublishedWhileTheBrokerIsDown()
    {
        await using var run = await StartAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var publishing = run.PublishUntilAsync(stop.Token);

        await nats.StopAsync();
        (await HoldsAsync(() => run.SawTheCutAt != 0)).Should().BeTrue(
            "the outage starts where the bridge's client reports the cut, and without that report nothing below means anything");
        await Task.Delay(Outage, TestContext.Current.CancellationToken); // fence-allow: SIMULATED-WORK — how long the broker stays down
        await BringTheBrokerBackAsync(run);
        var back = Stopwatch.GetTimestamp();
        await nats.LetBridgeInAsync();

        (await HoldsAsync(() => ReceivedSince(back).Any())).Should().BeTrue("the bridge returns by itself within {0}", Bound);
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken); // fence-allow: SIMULATED-WORK — events that are published once the bridge is back
        await stop.CancelAsync();
        await publishing;

        var outage = run.Published.Where(e => e.At > run.SawTheCutAt && e.At < back).Select(static e => e.Number).ToArray();
        var after = run.Published.Where(e => e.At >= back).Select(static e => e.Number).ToArray();
        await HoldsAsync(() => !NotReceived(outage.Concat(after)).Except(run.Named).Any());

        outage.Should().HaveCountGreaterThan(100, "events kept being published while the broker was down");
        NotReceived(outage).Except(run.Named).Should().BeEmpty("no event of the outage is lost without the bridge naming it");
        run.Failed.Should().Be(run.Named.Count, "each failure the bridge counts is one it names");
        NotReceived(after).Should().BeEmpty("the bridge is back");
        run.Received.Select(static e => e.Number).Should().OnlyHaveUniqueItems();
        (await nats.MessagesInAsync()).Should().Be(run.Received.Count(e => e.At > back),
            "the broker took in what the observer received since the restart, and nothing else");
        (await nats.ConnectionsAsync()).Should().ContainSingle(static c => c.Name == BridgeUnderOutage.BridgeName,
            "the bridge came back on one connection");

        IEnumerable<int> ReceivedSince(long at) =>
            run.Received.Select(static e => e.Number).Intersect(run.Published.Where(e => e.At >= at).Select(static e => e.Number));

        IEnumerable<int> NotReceived(IEnumerable<int> numbers) => numbers.Except(run.Received.Select(static e => e.Number));
    }

    /// <summary>A bridge and an observer with an event already gone from one to the other.</summary>
    private async Task<BridgeUnderOutage> StartAsync()
    {
        var run = await BridgeUnderOutage.StartAsync(nats, TestContext.Current.CancellationToken);
        try
        {
            (await HoldsAsync(run.IsObserverListedAsync)).Should().BeTrue("the observer is subscribed");
            (await HoldsAsync(async () =>
            {
                await run.PublishAsync();
                return run.Received.Count > 0;
            })).Should().BeTrue("the bridge delivers before the outage");
            return run;
        }
        catch
        {
            // Left running, its bridge would come back to the broker the next test uses, under the same name.
            await run.DisposeAsync();
            throw;
        }
    }

    /// <summary>Starts the broker and lets the observer in first; returns once whatever the broker takes in reaches it.</summary>
    private async Task BringTheBrokerBackAsync(BridgeUnderOutage run)
    {
        await nats.StartAsync();
        await nats.LetObserverInAsync();
        (await HoldsAsync(run.IsObserverListedAsync)).Should().BeTrue("the observer is back before the bridge");
    }

    private static Task<bool> HoldsAsync(Func<bool> condition) => HoldsAsync(() => Task.FromResult(condition()));

    /// <summary>Whether <paramref name="condition"/> becomes true within <see cref="Bound"/>.</summary>
    private static async Task<bool> HoldsAsync(Func<Task<bool>> condition)
    {
        var end = DateTime.UtcNow + Bound;
        while (!await condition())
        {
            if (DateTime.UtcNow >= end)
                return false;
            await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken); // fence-allow: LOOP-DRIVER — paces the poll of a condition; the bound ends the loop
        }

        return true;
    }
}
