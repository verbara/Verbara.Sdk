using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Verbara.Sdk;
using Verbara.Sdk.Activities.Activities;
using FluentAssertions;
using FluentAssertions.Execution;
using NSubstitute;

namespace Verbara.Sdk.Activities.Tests.Activities;

/// <summary>
/// <see cref="ConfBridgeActivity"/> sends ConfBridge's own arguments, <c>conference[,bridge_profile[,user_profile[,menu]]]</c>:
/// trailing unset slots are cut, an inner unset slot is sent empty (ConfBridge then uses that slot's default), and there
/// is no option-letters argument, because ConfBridge has none.
/// </summary>
public sealed class ConfBridgeActivityTests
{
    private readonly IAgiChannel _channel = Substitute.For<IAgiChannel>();

    [Fact]
    public async Task ConfBridgeActivity_ShouldSendOnlyTheRoom_WhenNoProfileIsSet()
    {
        var activity = new ConfBridgeActivity(_channel) { RoomNumber = "100" };

        await activity.StartAsync(TestContext.Current.CancellationToken);

        await _channel.Received(1).ExecAsync("ConfBridge", "100", Arg.Any<CancellationToken>());
        activity.Status.Should().Be(ActivityStatus.Completed);
    }

    [Theory]
    [InlineData("b", null, null, "100,b")]
    [InlineData(null, "u", null, "100,,u")]
    [InlineData(null, null, "m", "100,,,m")]
    [InlineData("b", "u", "m", "100,b,u,m")]
    [InlineData("", "u", null, "100,,u")]
    [InlineData("b", "", "", "100,b")]
    [InlineData("", "", "", "100")]
    [InlineData("b", null, "m", "100,b,,m")]
    public async Task ConfBridgeActivity_ShouldSendEachProfileInItsSlot_WhenSet(
        string? bridgeProfile, string? userProfile, string? menu, string expected)
    {
        var activity = new ConfBridgeActivity(_channel)
        {
            RoomNumber = "100",
            BridgeProfile = bridgeProfile,
            UserProfile = userProfile,
            Menu = menu,
        };

        await activity.StartAsync(TestContext.Current.CancellationToken);

        await _channel.Received(1).ExecAsync("ConfBridge", expected, Arg.Any<CancellationToken>());
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test code: reads the public properties of a type of this assembly set, never trimmed here.")]
    public void ConfBridgeActivity_ShouldOfferNoOptionLetters_WhenRead()
    {
        var settable = typeof(ConfBridgeActivity).GetProperties()
            .Where(static p => p.SetMethod is { IsPublic: true })
            .Select(static p => p.Name);

        using var scope = new AssertionScope();
        settable.Should().BeEquivalentTo(["RoomNumber", "BridgeProfile", "UserProfile", "Menu"],
            "ConfBridge takes a conference, a bridge profile, a user profile and a menu, and no option letters");
        typeof(ConfBridgeActivity).GetProperties().Select(static p => p.Name).Should().NotContain(["Options", "UseConfBridge"]);
        typeof(ConfBridgeActivity).IsSealed.Should().BeTrue();
    }

    [Fact]
    public async Task StatusChanges_ShouldCountTheFailureUnderConfBridgeActivity_WhenASubscriberThrows()
    {
        var tags = new ConcurrentQueue<string?>();
        var thread = Environment.CurrentManagedThreadId;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "Verbara.Sdk.Activities" && instrument.Name == "activities.status.subscriber_faults")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, measurementTags, _) =>
        {
            if (Environment.CurrentManagedThreadId != thread)
                return;
            foreach (var tag in measurementTags)
            {
                if (tag.Key == "activity.type" && tag.Value as string == nameof(ConfBridgeActivity))
                    tags.Enqueue((string)tag.Value!);
            }
        });
        listener.Start();
        var activity = new ConfBridgeActivity(_channel) { RoomNumber = "100" };
        using var subscription = activity.StatusChanges.Subscribe(status =>
        {
            if (status == ActivityStatus.Completed)
                throw new InvalidOperationException("completed-handler");
        });

        var starting = await Record.ExceptionAsync(() => activity.StartAsync(TestContext.Current.CancellationToken).AsTask());

        using var scope = new AssertionScope();
        starting.Should().BeNull("a status subscriber's failure is its own");
        tags.Should().Equal(["ConfBridgeActivity"], "one count, tagged activity.type with the activity's type name");
    }
}
