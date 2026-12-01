namespace Verbara.Sdk.FunctionalTests.Layer5_Integration.Bridge;

using System.Collections.Concurrent;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using Verbara.Sdk.Live.Server;
using FluentAssertions;
using Microsoft.Extensions.Logging;

/// <summary>
/// Tests for bridge lifecycle events (BridgeCreate, BridgeEnter, BridgeLeave, BridgeDestroy)
/// using ConfBridge (ext 600) to create bridges between channels.
/// </summary>
[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class BridgeLifecycleTests : FunctionalTestBase
{
    public BridgeLifecycleTests() : base("Verbara.Sdk.Ami")
    {
    }

    /// <summary>
    /// Two channels entering the same ConfBridge should produce a BridgeCreateEvent
    /// and two BridgeEnterEvents sharing the same BridgeUniqueid.
    /// </summary>
    [Fact]
    public async Task Bridge_ShouldFireCreateAndEnterEvents()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var createEvents = new ConcurrentBag<BridgeCreateEvent>();
        var enterEvents = new ConcurrentBag<BridgeEnterEvent>();

        using var subscription = connection.Subscribe(
            new BridgeEventObserver(onCreate: createEvents.Add, onEnter: enterEvents.Add));

        // Originate two channels into the same ConfBridge
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/600@test-functional/n",
            Application = "ConfBridge",
            Data = "test-bridge-01",
            IsAsync = true,
            ActionId = "bridge-create-enter-ch1"
        }, TestContext.Current.CancellationToken);

        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/600@test-functional/n",
            Application = "ConfBridge",
            Data = "test-bridge-01",
            IsAsync = true,
            ActionId = "bridge-create-enter-ch2"
        }, TestContext.Current.CancellationToken);

        try
        {
            // Allow time for bridge creation and channel entry
            await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            createEvents.Should().NotBeEmpty("ConfBridge must fire at least one BridgeCreateEvent");
            enterEvents.Should().NotBeEmpty("ConfBridge must fire at least one BridgeEnterEvent");

            // All enter events for the bridge should share the same BridgeUniqueid as the create event
            var bridgeId = createEvents.First().BridgeUniqueid;
            bridgeId.Should().NotBeNullOrEmpty("BridgeCreateEvent must carry a BridgeUniqueid");

            // BridgeNumChannels reflects the actual bridge state at event dispatch time.
            // Use it instead of counting raw events, which Asterisk may emit fewer of
            // when channels enter the bridge in rapid succession.
            var maxChannels = enterEvents
                .Where(e => e.BridgeUniqueid == bridgeId)
                .Select(e => int.TryParse(e.BridgeNumChannels, out var n) ? n : 0)
                .DefaultIfEmpty(0)
                .Max();
            maxChannels.Should().BeGreaterThanOrEqualTo(2,
                "BridgeNumChannels must reach 2 when both channels have entered the bridge");
        }
        finally
        {
            await BestEffort.SendAsync(connection, new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Hanging up a channel in a bridge should fire BridgeLeaveEvent.
    /// When all channels leave, BridgeDestroyEvent should fire.
    /// </summary>
    [Fact]
    public async Task Bridge_ShouldFireLeaveAndDestroyOnHangup()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var createEvents = new ConcurrentBag<BridgeCreateEvent>();
        var enterEvents = new ConcurrentBag<BridgeEnterEvent>();
        var leaveEvents = new ConcurrentBag<BridgeLeaveEvent>();
        var destroyEvents = new ConcurrentBag<BridgeDestroyEvent>();

        using var subscription = connection.Subscribe(new BridgeEventObserver(
            onCreate: createEvents.Add,
            onEnter: enterEvents.Add,
            onLeave: leaveEvents.Add,
            onDestroy: destroyEvents.Add));

        // Originate two channels into the same ConfBridge
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/600@test-functional/n",
            Application = "ConfBridge",
            Data = "test-bridge-02",
            IsAsync = true,
            ActionId = "bridge-leave-destroy-ch1"
        }, TestContext.Current.CancellationToken);

        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/600@test-functional/n",
            Application = "ConfBridge",
            Data = "test-bridge-02",
            IsAsync = true,
            ActionId = "bridge-leave-destroy-ch2"
        }, TestContext.Current.CancellationToken);

        // Wait for both channels to enter the bridge
        await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);

        // Hang up all entered channels
        foreach (var enter in enterEvents.Where(e => e.Channel is not null))
        {
            try
            {
                await connection.SendActionAsync(new HangupAction
                {
                    Channel = enter.Channel,
                    Cause = 16
                }, TestContext.Current.CancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Channel may already have hung up
            }
        }

        // Allow time for leave + destroy events
        await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);

        leaveEvents.Should().NotBeEmpty("hanging up bridged channels must fire BridgeLeaveEvent(s)");
        destroyEvents.Should().NotBeEmpty("bridge with no channels must fire BridgeDestroyEvent");
    }

    /// <summary>
    /// BridgeManager on VerbaraServer should track active bridges when channels enter a ConfBridge.
    /// </summary>
    [Fact]
    public async Task BridgeManager_ShouldTrackActiveBridges()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var server = new VerbaraServer(connection, LoggerFactory.CreateLogger<VerbaraServer>());
        await server.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            // Originate two channels into a ConfBridge
            await connection.SendActionAsync(new OriginateAction
            {
                Channel = "Local/600@test-functional/n",
                Application = "ConfBridge",
                Data = "test-bridge-03",
                IsAsync = true,
                ActionId = "bridge-manager-track-ch1"
            }, TestContext.Current.CancellationToken);

            await connection.SendActionAsync(new OriginateAction
            {
                Channel = "Local/600@test-functional/n",
                Application = "ConfBridge",
                Data = "test-bridge-03",
                IsAsync = true,
                ActionId = "bridge-manager-track-ch2"
            }, TestContext.Current.CancellationToken);

            // Wait for bridge lifecycle events to propagate
            await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            server.Bridges.BridgeCount.Should().BeGreaterThan(0,
                "BridgeManager must track at least one bridge after ConfBridge origination");

            var activeBridges = server.Bridges.ActiveBridges.ToList();
            activeBridges.Should().NotBeEmpty("there should be at least one active bridge");

            // Each active bridge should have channels
            var bridgeWithChannels = activeBridges.FirstOrDefault(b => b.NumChannels > 0);
            bridgeWithChannels.Should().NotBeNull(
                "at least one active bridge should contain channels");
        }
        finally
        {
            await BestEffort.SendAsync(connection, new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Two independent ConfBridges should produce separate bridges with distinct BridgeUniqueids.
    /// </summary>
    [Fact]
    public async Task MultipleBridges_ShouldBeIndependent()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var createEvents = new ConcurrentBag<BridgeCreateEvent>();

        using var subscription = connection.Subscribe(
            new BridgeEventObserver(onCreate: createEvents.Add));

        try
        {
            // First ConfBridge pair
            await connection.SendActionAsync(new OriginateAction
            {
                Channel = "Local/600@test-functional/n",
                Application = "ConfBridge",
                Data = "test-bridge-04a",
                IsAsync = true,
                ActionId = "bridge-multi-a-ch1"
            }, TestContext.Current.CancellationToken);
            await connection.SendActionAsync(new OriginateAction
            {
                Channel = "Local/600@test-functional/n",
                Application = "ConfBridge",
                Data = "test-bridge-04a",
                IsAsync = true,
                ActionId = "bridge-multi-a-ch2"
            }, TestContext.Current.CancellationToken);

            // Second ConfBridge pair (different conference name)
            await connection.SendActionAsync(new OriginateAction
            {
                Channel = "Local/600@test-functional/n",
                Application = "ConfBridge",
                Data = "test-bridge-04b",
                IsAsync = true,
                ActionId = "bridge-multi-b-ch1"
            }, TestContext.Current.CancellationToken);
            await connection.SendActionAsync(new OriginateAction
            {
                Channel = "Local/600@test-functional/n",
                Application = "ConfBridge",
                Data = "test-bridge-04b",
                IsAsync = true,
                ActionId = "bridge-multi-b-ch2"
            }, TestContext.Current.CancellationToken);

            // Allow bridges to form
            await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            createEvents.Count.Should().BeGreaterThanOrEqualTo(2,
                "two separate ConfBridges must produce at least 2 BridgeCreateEvents");

            var uniqueIds = createEvents.Select(e => e.BridgeUniqueid).Distinct().ToList();
            uniqueIds.Count.Should().BeGreaterThanOrEqualTo(2,
                "each ConfBridge must have a distinct BridgeUniqueid");
        }
        finally
        {
            await BestEffort.SendAsync(connection, new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// A ConfBridge with three channels should track all three in enter events.
    /// </summary>
    [Fact]
    public async Task BridgeWithThreeChannels_ShouldTrackAll()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        // ConfbridgeJoinEvent carries the stable Conference name regardless of any internal
        // bridge UUID transitions (e.g. native→softmix switch when 3rd participant joins).
        var joinCount = 0;
        var threeJoinedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = connection.Subscribe(new ConfbridgeJoinObserver(e =>
        {
            if (!string.Equals(e.Conference, "test-bridge-05", StringComparison.OrdinalIgnoreCase))
                return;
            if (Interlocked.Increment(ref joinCount) >= 3)
                threeJoinedTcs.TrySetResult(true);
        }));

        try
        {
            // Originate three channels into the same ConfBridge — stagger for CI
            for (var i = 1; i <= 3; i++)
            {
                await connection.SendActionAsync(new OriginateAction
                {
                    Channel = "Local/600@test-functional/n",
                    Application = "ConfBridge",
                    Data = "test-bridge-05",
                    IsAsync = true,
                    ActionId = $"bridge-three-ch{i}"
                }, TestContext.Current.CancellationToken);
                await Task.Delay(TimeSpan.FromMilliseconds(800), TestContext.Current.CancellationToken);
            }

            // Wait (event-driven) for all 3 channels to join — up to 15 s.
            // Using ConfbridgeJoinEvent instead of BridgeNumChannels avoids flakiness caused
            // by native↔softmix bridge technology switches that change BridgeUniqueid.
            var result = await BoundedWait.WhenAnyAsync(threeJoinedTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(15), token));
            result.Should().Be(threeJoinedTcs.Task,
                "3 ConfbridgeJoin events must fire for conference 'test-bridge-05' when 3 channels originate into it");
        }
        finally
        {
            await BestEffort.SendAsync(connection, new CommandAction { Command = "channel request hangup all" }, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// All bridge events (Create, Enter, Leave, Destroy) for the same bridge must share
    /// the same BridgeUniqueid, ensuring consistent correlation.
    /// </summary>
    [Fact]
    public async Task BridgeEvents_ShouldHaveCorrectBridgeId()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var createEvents = new ConcurrentBag<BridgeCreateEvent>();
        var enterEvents = new ConcurrentBag<BridgeEnterEvent>();
        var leaveEvents = new ConcurrentBag<BridgeLeaveEvent>();
        var destroyEvents = new ConcurrentBag<BridgeDestroyEvent>();

        using var subscription = connection.Subscribe(new BridgeEventObserver(
            onCreate: createEvents.Add,
            onEnter: enterEvents.Add,
            onLeave: leaveEvents.Add,
            onDestroy: destroyEvents.Add));

        // Originate two channels into ConfBridge, then hang them up
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/600@test-functional/n",
            Application = "ConfBridge",
            Data = "test-bridge-06",
            IsAsync = true,
            ActionId = "bridge-id-check-ch1"
        }, TestContext.Current.CancellationToken);
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/600@test-functional/n",
            Application = "ConfBridge",
            Data = "test-bridge-06",
            IsAsync = true,
            ActionId = "bridge-id-check-ch2"
        }, TestContext.Current.CancellationToken);

        // Wait for channels to enter
        await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);

        // Hang up all entered channels to trigger leave + destroy
        foreach (var enter in enterEvents.Where(e => e.Channel is not null))
        {
            try
            {
                await connection.SendActionAsync(new HangupAction
                {
                    Channel = enter.Channel,
                    Cause = 16
                }, TestContext.Current.CancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Channel may already have hung up
            }
        }

        // Wait for leave and destroy events
        await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);

        createEvents.Should().NotBeEmpty("BridgeCreateEvent must fire");
        var bridgeId = createEvents.First().BridgeUniqueid;
        bridgeId.Should().NotBeNullOrEmpty();

        // Every enter event for this bridge must match the create event's BridgeUniqueid
        var relatedEnters = enterEvents.Where(e => e.BridgeUniqueid == bridgeId).ToList();
        relatedEnters.Should().NotBeEmpty("at least one BridgeEnterEvent must reference the same BridgeUniqueid");

        var maxChannels = relatedEnters
            .Select(e => int.TryParse(e.BridgeNumChannels, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();
        maxChannels.Should().BeGreaterThanOrEqualTo(2,
            "BridgeNumChannels must confirm both channels entered the bridge");

        // Leave events must also reference the same BridgeUniqueid
        var relatedLeaves = leaveEvents.Where(e => e.BridgeUniqueid == bridgeId).ToList();
        relatedLeaves.Should().NotBeEmpty(
            "leave events must reference the same BridgeUniqueid");

        // Destroy event must reference the same BridgeUniqueid
        var relatedDestroys = destroyEvents.Where(e => e.BridgeUniqueid == bridgeId).ToList();
        relatedDestroys.Should().NotBeEmpty(
            "destroy event must reference the same BridgeUniqueid");
    }

    /// <summary>Observer that routes bridge-related events to callbacks.</summary>
    private sealed class BridgeEventObserver(
        Action<BridgeCreateEvent>? onCreate = null,
        Action<BridgeEnterEvent>? onEnter = null,
        Action<BridgeLeaveEvent>? onLeave = null,
        Action<BridgeDestroyEvent>? onDestroy = null) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            switch (value)
            {
                case BridgeCreateEvent e: onCreate?.Invoke(e); break;
                case BridgeEnterEvent e: onEnter?.Invoke(e); break;
                case BridgeLeaveEvent e: onLeave?.Invoke(e); break;
                case BridgeDestroyEvent e: onDestroy?.Invoke(e); break;
            }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private sealed class ConfbridgeJoinObserver(Action<ConfbridgeJoinEvent> onJoin) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is ConfbridgeJoinEvent e)
                onJoin(e);
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
}
