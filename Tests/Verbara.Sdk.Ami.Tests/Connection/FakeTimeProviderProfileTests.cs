using FluentAssertions;
using Verbara.Sdk.Tests.Shared.Timing;

namespace Verbara.Sdk.Ami.Tests.Connection;

public sealed class FakeTimeProviderProfileTests
{
    [Fact]
    public void Advance_ShouldFireInDueOrder_WhenOneShotTimersWereRegisteredInTheOppositeOrder()
    {
        var clock = new OneShotTimeProvider();
        var fired = new List<string>();
        using var later = clock.CreateTimer(_ => fired.Add("later"), null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        using var earlier = clock.CreateTimer(_ => fired.Add("earlier"), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(3));

        fired.Should().Equal("earlier", "later");
    }

    [Fact]
    public void Advance_ShouldCatchUpInRegistrationOrder_WhenPeriodicTimersAreDue()
    {
        var clock = new PeriodicTimeProvider();
        var fired = new List<string>();
        using var later = clock.CreateTimer(_ => fired.Add("later"), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
        using var earlier = clock.CreateTimer(_ => fired.Add("earlier"), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        clock.Advance(TimeSpan.FromSeconds(3));

        fired.Should().Equal("later", "later", "earlier", "earlier", "earlier");
    }

    [Fact]
    public void SetUtcNow_ShouldFireTheDueTimer_WhenThePeriodicClockIsSetForward()
    {
        var clock = new PeriodicTimeProvider();
        var fired = 0;
        using var timer = clock.CreateTimer(_ => fired++, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        clock.SetUtcNow(clock.GetUtcNow() + TimeSpan.FromSeconds(1));

        fired.Should().Be(1);
    }

    [Fact]
    public void GetTimestamp_ShouldAdvanceExactlyWithUtc_WhenTheTimestampProfileMoves()
    {
        var clock = new TimestampTimeProvider();
        var before = clock.GetTimestamp();

        clock.Advance(TimeSpan.FromTicks(37));

        clock.TimestampFrequency.Should().Be(TimeSpan.TicksPerSecond);
        clock.GetTimestamp().Should().Be(before + 37);
        new OneShotTimeProvider().TimestampFrequency.Should().Be(TimeProvider.System.TimestampFrequency);
        new ArmedTimeProvider().TimestampFrequency.Should().Be(TimeProvider.System.TimestampFrequency);
        new PeriodicTimeProvider().TimestampFrequency.Should().Be(TimeProvider.System.TimestampFrequency);
        new UtcOnlyTimeProvider().TimestampFrequency.Should().Be(TimeProvider.System.TimestampFrequency);
    }

    [Fact]
    public void CreateTimer_ShouldRetainSystemTimerSupport_WhenOnlyUtcIsManual()
    {
        var clock = new UtcOnlyTimeProvider();
        var fired = 0;
        using var timer = clock.CreateTimer(_ => fired++, null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));

        clock.Advance(TimeSpan.FromDays(1));

        fired.Should().Be(0, "moving UTC does not advance system timers");
        clock.TimersCreated.TryRead(out _).Should().BeFalse("the timer belongs to the system clock");
        Action createPeriodicOneShot = () => new OneShotTimeProvider().CreateTimer(_ => { }, null,
            Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(1));
        createPeriodicOneShot.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Change_ShouldRetainEachProfilesDisposedTimerBehavior_WhenATimerWasDisposed()
    {
        var periodic = new PeriodicTimeProvider();
        using var periodicTimer = periodic.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        periodicTimer.Dispose();
        periodicTimer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan).Should().BeFalse();

        var oneShot = new OneShotTimeProvider();
        var fired = 0;
        using var oneShotTimer = oneShot.CreateTimer(_ => fired++, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        oneShotTimer.Dispose();
        oneShotTimer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan).Should().BeTrue();
        oneShot.Advance(TimeSpan.FromSeconds(1));
        fired.Should().Be(1);
    }

    [Fact]
    public void Advance_ShouldLeaveARearmedOneShotForTheNextAdvance_WhenItsCallbackRearmsIt()
    {
        var clock = new OneShotTimeProvider();
        var fired = 0;
        ITimer? timer = null;
        using (timer = clock.CreateTimer(_ =>
        {
            if (++fired == 1)
                timer!.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan))
        {
            clock.Advance(TimeSpan.Zero);

            fired.Should().Be(1);
            clock.Advance(TimeSpan.Zero);
            fired.Should().Be(2);
        }
    }
}
