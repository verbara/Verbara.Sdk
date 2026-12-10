using System.Threading.Channels;

namespace Verbara.Sdk.Tests.Shared.Timing;

/// <summary>
/// Shared manual UTC clock. Profiles preserve one-shot ordering, periodic catch-up, timer-arm
/// notifications, and whether elapsed timestamps or timers follow the manual clock.
/// </summary>
internal abstract class ManualTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<FakeTimer> _scheduled = [];
    private readonly Channel<FakeTimer> _created = Channel.CreateUnbounded<FakeTimer>();
    private readonly Channel<TimeSpan> _armed = Channel.CreateUnbounded<TimeSpan>();
    private readonly List<PeriodicTimer> _periodicTimers = [];
    private readonly bool _virtualTimestamp;
    private readonly bool _publishTimerArms;
    private readonly TimerBehavior _timerBehavior;
    private DateTimeOffset _now;

    protected enum TimerBehavior { OneShot, Periodic, System }

    protected ManualTimeProvider(DateTimeOffset? start = null, bool virtualTimestamp = false,
        bool publishTimerArms = false, TimerBehavior timerBehavior = TimerBehavior.OneShot)
    {
        _virtualTimestamp = virtualTimestamp;
        _publishTimerArms = publishTimerArms;
        _timerBehavior = timerBehavior;
        _now = start ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    /// <summary>Every timer created through this provider, in creation order.</summary>
    public ChannelReader<FakeTimer> TimersCreated => _created.Reader;

    /// <summary>Finite timer creations and changes, published after scheduling, when enabled by the profile.</summary>
    public ChannelReader<TimeSpan> TimersArmed => _armed.Reader;

    public override long TimestampFrequency => _virtualTimestamp ? TimeSpan.TicksPerSecond : base.TimestampFrequency;

    public override long GetTimestamp()
    {
        if (!_virtualTimestamp)
            return base.GetTimestamp();
        lock (_gate)
        {
            return _now.UtcTicks;
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (_timerBehavior == TimerBehavior.System)
        {
            // thread-allow: RUNTIME-DISPATCH — the System behavior is the default provider's timer, by contract
            return base.CreateTimer(callback, state, dueTime, period);
        }
        if (_timerBehavior == TimerBehavior.Periodic)
        {
            var periodic = new PeriodicTimer(this, callback, state, dueTime, period);
            lock (_gate)
            {
                _periodicTimers.Add(periodic);
            }
            return periodic;
        }

        ArgumentNullException.ThrowIfNull(callback);
        ThrowIfPeriodic(period);

        var timer = new FakeTimer(this, callback, state, dueTime);
        Schedule(timer, dueTime);
        _created.Writer.TryWrite(timer);
        return timer;
    }

    /// <summary>
    /// Moves the clock forward and fires due timers using the selected profile's ordering.
    /// </summary>
    /// <remarks>
    /// Callbacks run on the calling thread, outside the lock: a callback commonly resumes the code
    /// under test, which may create its next timer before this method returns.
    /// </remarks>
    public void Advance(TimeSpan delta)
    {
        if (_timerBehavior == TimerBehavior.Periodic)
        {
            PeriodicTimer[] snapshot;
            DateTimeOffset target;
            lock (_gate)
            {
                _now = _now.Add(delta);
                target = _now;
                snapshot = [.. _periodicTimers];
            }
            foreach (var timer in snapshot)
                timer.MaybeFire(target);
            return;
        }

        List<FakeTimer> due;
        lock (_gate)
        {
            _now = _now.Add(delta);
            due = [.. _scheduled.Where(t => t.DueAt <= _now).OrderBy(t => t.DueAt)];
            foreach (var timer in due)
            {
                _scheduled.Remove(timer);
                timer.DueAt = null;
            }
        }

        foreach (var timer in due)
            timer.Fire();
    }

    private void Schedule(FakeTimer timer, TimeSpan dueTime)
    {
        lock (_gate)
        {
            _scheduled.Remove(timer);
            timer.DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : _now.Add(dueTime);
            if (timer.DueAt is not null)
                _scheduled.Add(timer);
        }

        if (_publishTimerArms && dueTime != Timeout.InfiniteTimeSpan)
            _armed.Writer.TryWrite(dueTime);
    }

    private void Unschedule(FakeTimer timer)
    {
        lock (_gate)
        {
            _scheduled.Remove(timer);
            timer.DueAt = null;
        }
    }

    private static void ThrowIfPeriodic(TimeSpan period)
    {
        if (period != Timeout.InfiniteTimeSpan)
            throw new NotSupportedException("Only one-shot timers are faked; nothing under test asks for a period.");
    }

    /// <summary>A one-shot timer on the fake clock.</summary>
    internal sealed class FakeTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;

        internal FakeTimer(ManualTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
            DueTime = dueTime;
        }

        /// <summary>The due time the timer was created with: the delay its creator asked for.</summary>
        public TimeSpan DueTime { get; }

        /// <summary>
        /// When the timer fires on the fake clock, or <see langword="null"/> once it has fired or been
        /// disposed. Read and written under the owner's lock only.
        /// </summary>
        internal DateTimeOffset? DueAt { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            ThrowIfPeriodic(period);
            _owner.Schedule(this, dueTime);
            return true;
        }

        public void Dispose() => _owner.Unschedule(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        internal void Fire() => _callback(_state);
    }

    public void SetUtcNow(DateTimeOffset value)
    {
        PeriodicTimer[] snapshot;
        lock (_gate)
        {
            _now = value;
            snapshot = _periodicTimers.ToArray();
        }

        foreach (var timer in snapshot)
        {
            timer.MaybeFire(value);
        }
    }

    private void Remove(PeriodicTimer timer)
    {
        lock (_gate)
        {
            _periodicTimers.Remove(timer);
        }
    }

    private sealed class PeriodicTimer : ITimer
    {
        private readonly ManualTimeProvider _provider;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private DateTimeOffset _dueAt;
        private TimeSpan _period;
        private bool _disposed;

        public PeriodicTimer(ManualTimeProvider provider, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _provider = provider;
            _callback = callback;
            _state = state;
            _period = period;
            _dueAt = dueTime == Timeout.InfiniteTimeSpan
                ? DateTimeOffset.MaxValue
                : _provider.GetUtcNow() + dueTime;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (_disposed)
                return false;
            _dueAt = dueTime == Timeout.InfiniteTimeSpan
                ? DateTimeOffset.MaxValue
                : _provider.GetUtcNow() + dueTime;
            _period = period;
            return true;
        }

        public void MaybeFire(DateTimeOffset now)
        {
            // The callback may dispose this timer, so the loop re-reads _disposed on every pass.
            while (!_disposed && now >= _dueAt && _dueAt != DateTimeOffset.MaxValue)
            {
                _callback(_state);
                if (_period == Timeout.InfiniteTimeSpan || _period == TimeSpan.Zero)
                {
                    _dueAt = DateTimeOffset.MaxValue;
                    break;
                }
                _dueAt = _dueAt + _period;
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _provider.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A manual UTC clock with one-shot timers and system elapsed timestamps.</summary>
internal sealed class OneShotTimeProvider(DateTimeOffset? start = null) : ManualTimeProvider(start);

/// <summary>A one-shot clock that reports each finite timer arm.</summary>
internal sealed class ArmedTimeProvider(DateTimeOffset? start = null) : ManualTimeProvider(start, publishTimerArms: true);

/// <summary>A one-shot clock whose elapsed timestamps advance with UTC.</summary>
internal sealed class TimestampTimeProvider(DateTimeOffset? start = null) : ManualTimeProvider(start, virtualTimestamp: true);

/// <summary>A manual UTC clock whose timers and elapsed timestamps retain system behavior.</summary>
internal sealed class UtcOnlyTimeProvider(DateTimeOffset? start = null) : ManualTimeProvider(start, timerBehavior: TimerBehavior.System);

/// <summary>A manual UTC clock whose periodic timers catch up in registration order.</summary>
internal sealed class PeriodicTimeProvider(DateTimeOffset? start = null) : ManualTimeProvider(start, timerBehavior: TimerBehavior.Periodic);
