namespace Verbara.Sdk.Ari.Tests.TestSupport;

/// <summary>
/// The system clock, with a hook at each end of a timer's life, run once, on the thread that asks for or releases it. An ARI
/// client asks for a timer before it dials (the dial's bound), releases it as the dial ends and before the connect goes on,
/// and asks for one before it sends its close frame (the close's bound), so a test can act at each of those points.
/// </summary>
internal sealed class HookedClock : TimeProvider
{
    private Action? _onNextTimer;
    private Action? _onNextRelease;

    /// <summary>Runs when the next timer is asked for.</summary>
    public Action? OnNextTimer { set => Volatile.Write(ref _onNextTimer, value); }

    /// <summary>Runs when a timer is next released, once it has been.</summary>
    public Action? OnNextRelease { set => Volatile.Write(ref _onNextRelease, value); }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Interlocked.Exchange(ref _onNextTimer, null)?.Invoke();
        // thread-allow: RUNTIME-DISPATCH — hands the product's timer callback to the system provider, as the default clock does
        return new HookedTimer(System.CreateTimer(callback, state, dueTime, period), this);
    }

    private sealed class HookedTimer(ITimer inner, HookedClock clock) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

        public void Dispose()
        {
            inner.Dispose();
            Interlocked.Exchange(ref clock._onNextRelease, null)?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
