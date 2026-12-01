namespace Verbara.Sdk.FunctionalTests.Layer5_Integration.Recording;

using System.Collections.Concurrent;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using FluentAssertions;

/// <summary>
/// Tests for MixMonitor recording lifecycle events (Start, Stop, Mute)
/// using AMI-controlled recording on ext 100 and dialplan-driven recording on ext 900.
/// </summary>
[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class MixMonitorTests : FunctionalTestBase
{
    public MixMonitorTests() : base("Verbara.Sdk.Ami")
    {
    }

    /// <summary>
    /// Starting MixMonitor on an active channel should fire MixMonitorStartEvent.
    /// </summary>
    [Fact]
    public async Task MixMonitor_ShouldFireStartEvent()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var channelTcs = new TaskCompletionSource<NewChannelEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startEvents = new ConcurrentBag<MixMonitorStartEvent>();

        using var subscription = connection.Subscribe(
            new RecordingObserver(
                onNewChannel: e =>
                {
                    if (e.Channel?.StartsWith("Local/", StringComparison.Ordinal) == true)
                        channelTcs.TrySetResult(e);
                },
                onStart: startEvents.Add));

        // Originate a channel that stays alive (Wait 10 seconds)
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/100@test-functional",
            Application = "Wait",
            Data = "10",
            IsAsync = true,
            ActionId = "mixmon-start-01"
        }, TestContext.Current.CancellationToken);

        // Wait for channel to be established
        var channelResult = await BoundedWait.WhenAnyAsync(channelTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(5), token));
        channelResult.Should().Be(channelTcs.Task, "originating Local/100@test-functional must report the originated channel within 5 s");

        var channelName = (await channelTcs.Task).Channel!;

        // Start MixMonitor on the channel
        await connection.SendActionAsync(new MixMonitorAction
        {
            Channel = channelName,
            File = "test-start-event.wav",
            ActionId = "mixmon-start-action-01"
        }, TestContext.Current.CancellationToken);

        // Allow time for the start event
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        startEvents.Should().NotBeEmpty("MixMonitor must fire a MixMonitorStartEvent when started");
    }

    /// <summary>
    /// Stopping MixMonitor on an active channel should fire MixMonitorStopEvent.
    /// </summary>
    [Fact]
    public async Task StopMixMonitor_ShouldFireStopEvent()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var channelTcs = new TaskCompletionSource<NewChannelEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEvents = new ConcurrentBag<MixMonitorStopEvent>();

        using var subscription = connection.Subscribe(
            new RecordingObserver(
                onNewChannel: e =>
                {
                    if (e.Channel?.StartsWith("Local/", StringComparison.Ordinal) == true)
                        channelTcs.TrySetResult(e);
                },
                onStop: stopEvents.Add));

        // Originate a channel that stays alive
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/100@test-functional",
            Application = "Wait",
            Data = "10",
            IsAsync = true,
            ActionId = "mixmon-stop-01"
        }, TestContext.Current.CancellationToken);

        var channelResult = await BoundedWait.WhenAnyAsync(channelTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(5), token));
        channelResult.Should().Be(channelTcs.Task, "originating Local/100@test-functional must report the originated channel within 5 s");

        var channelName = (await channelTcs.Task).Channel!;

        // Start MixMonitor
        await connection.SendActionAsync(new MixMonitorAction
        {
            Channel = channelName,
            File = "test-stop-event.wav",
            ActionId = "mixmon-stop-start-action-01"
        }, TestContext.Current.CancellationToken);

        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // Stop MixMonitor
        await connection.SendActionAsync(new StopMixMonitorAction
        {
            Channel = channelName,
            ActionId = "mixmon-stop-action-01"
        }, TestContext.Current.CancellationToken);

        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        stopEvents.Should().NotBeEmpty("StopMixMonitor must fire a MixMonitorStopEvent");
    }

    /// <summary>
    /// Muting a MixMonitor recording should fire MixMonitorMuteEvent.
    /// </summary>
    [Fact]
    public async Task MixMonitorMute_ShouldFireMuteEvent()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var channelTcs = new TaskCompletionSource<NewChannelEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var muteEvents = new ConcurrentBag<MixMonitorMuteEvent>();

        using var subscription = connection.Subscribe(
            new RecordingObserver(
                onNewChannel: e =>
                {
                    if (e.Channel?.StartsWith("Local/", StringComparison.Ordinal) == true)
                        channelTcs.TrySetResult(e);
                },
                onMute: muteEvents.Add));

        // Originate a channel that stays alive
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/100@test-functional",
            Application = "Wait",
            Data = "10",
            IsAsync = true,
            ActionId = "mixmon-mute-01"
        }, TestContext.Current.CancellationToken);

        var channelResult = await BoundedWait.WhenAnyAsync(channelTcs.Task, token => Task.Delay(TimeSpan.FromSeconds(5), token));
        channelResult.Should().Be(channelTcs.Task, "originating Local/100@test-functional must report the originated channel within 5 s");

        var channelName = (await channelTcs.Task).Channel!;

        // Start MixMonitor first
        await connection.SendActionAsync(new MixMonitorAction
        {
            Channel = channelName,
            File = "test-mute-event.wav",
            ActionId = "mixmon-mute-start-action-01"
        }, TestContext.Current.CancellationToken);

        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // Mute the recording (read direction)
        await connection.SendActionAsync(new MixMonitorMuteAction
        {
            Channel = channelName,
            Direction = "read",
            State = 1,
            ActionId = "mixmon-mute-action-01"
        }, TestContext.Current.CancellationToken);

        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        muteEvents.Should().NotBeEmpty("MixMonitorMute must fire a MixMonitorMuteEvent");
    }

    /// <summary>
    /// Dialplan-driven MixMonitor on ext 900 should fire both Start and Stop events
    /// as the dialplan executes MixMonitor then StopMixMonitor.
    /// </summary>
    [Fact]
    public async Task DialplanMixMonitor_ShouldFireStartAndStopEvents()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var startEvents = new ConcurrentBag<MixMonitorStartEvent>();
        var stopEvents = new ConcurrentBag<MixMonitorStopEvent>();

        using var subscription = connection.Subscribe(
            new RecordingObserver(onStart: startEvents.Add, onStop: stopEvents.Add));

        // Originate to ext 900 which runs MixMonitor -> Wait(5) -> StopMixMonitor -> Hangup
        // The originate leg must wait long enough for the dialplan leg to complete
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/900@test-functional",
            Application = "Wait",
            Data = "15",
            IsAsync = true,
            ActionId = "mixmon-dialplan-01"
        }, TestContext.Current.CancellationToken);

        // Wait for the full dialplan sequence: Answer + MixMonitor + Wait(5) + StopMixMonitor + Hangup
        await Task.Delay(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken);

        startEvents.Should().NotBeEmpty(
            "dialplan MixMonitor on ext 900 must fire MixMonitorStartEvent");
        stopEvents.Should().NotBeEmpty(
            "dialplan StopMixMonitor on ext 900 must fire MixMonitorStopEvent");
    }

    /// <summary>
    /// MixMonitor Start and Stop events from ext 900 should reference the same Channel,
    /// ensuring consistent event correlation.
    /// </summary>
    [Fact]
    public async Task MixMonitor_StartAndStop_ShouldHaveMatchingChannel()
    {
        await using var connection = AmiConnectionFactory.Create(LoggerFactory, opts =>
        {
            opts.DefaultResponseTimeout = TimeSpan.FromSeconds(15);
            opts.AutoReconnect = false;
        });
        await connection.ConnectAsync(TestContext.Current.CancellationToken);

        var startEvents = new ConcurrentBag<MixMonitorStartEvent>();
        var stopEvents = new ConcurrentBag<MixMonitorStopEvent>();

        using var subscription = connection.Subscribe(
            new RecordingObserver(onStart: startEvents.Add, onStop: stopEvents.Add));

        // Originate to ext 900 which runs MixMonitor -> Wait(5) -> StopMixMonitor -> Hangup
        await connection.SendActionAsync(new OriginateAction
        {
            Channel = "Local/900@test-functional",
            Application = "Wait",
            Data = "15",
            IsAsync = true,
            ActionId = "mixmon-matching-01"
        }, TestContext.Current.CancellationToken);

        // Wait for the full dialplan sequence
        await Task.Delay(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken);

        startEvents.Should().NotBeEmpty("MixMonitorStartEvent must fire");
        stopEvents.Should().NotBeEmpty("MixMonitorStopEvent must fire");

        // At least one Start and Stop event pair should reference the same channel
        var startChannels = startEvents.Select(e => e.Channel).Where(c => c is not null).ToList();
        var stopChannels = stopEvents.Select(e => e.Channel).Where(c => c is not null).ToList();

        var matchingChannels = startChannels.Intersect(stopChannels).ToList();
        matchingChannels.Should().NotBeEmpty(
            "MixMonitor Start and Stop events must reference at least one matching Channel");
    }

    /// <summary>Observer that routes MixMonitor-related events to callbacks.</summary>
    private sealed class RecordingObserver(
        Action<NewChannelEvent>? onNewChannel = null,
        Action<MixMonitorStartEvent>? onStart = null,
        Action<MixMonitorStopEvent>? onStop = null,
        Action<MixMonitorMuteEvent>? onMute = null) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            switch (value)
            {
                case NewChannelEvent e: onNewChannel?.Invoke(e); break;
                case MixMonitorStartEvent e: onStart?.Invoke(e); break;
                case MixMonitorStopEvent e: onStop?.Invoke(e); break;
                case MixMonitorMuteEvent e: onMute?.Invoke(e); break;
            }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
}
