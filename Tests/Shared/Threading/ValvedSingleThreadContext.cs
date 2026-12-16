using System.Collections.Concurrent;

namespace Verbara.Sdk.Tests.Shared.Threading;

/// <summary>
/// A <see cref="SynchronizationContext"/> with one thread of its own, as a UI thread has: everything posted to it runs
/// on that thread, in order. It records a callback posted while the thread is still running an earlier one, and it
/// has a valve: once opened, what is queued and what is posted afterwards runs on the thread pool instead, so a test
/// can release a thread that is blocked on work that waits for it.
/// </summary>
internal sealed class ValvedSingleThreadContext : SynchronizationContext, IDisposable
{
    /// <summary>How long a stop waits for the thread to leave its queue; only a thread still blocked reaches it.</summary>
    private static readonly TimeSpan StopBound = TimeSpan.FromSeconds(10);

    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly TaskCompletionSource _postedWhileBusy = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TestThread _thread;
    // Post and OpenValve under one lock, so nothing is queued after the valve has drained the queue.
    private readonly Lock _gate = new();
    private int _busy;
    private int _stopped;
    private bool _valveOpen;

    public ValvedSingleThreadContext()
    {
        _thread = TestThread.Create(Run, "Single-threaded context");
        _thread.Start();
    }

    /// <summary>Completes when a callback is posted while the thread is running an earlier one.</summary>
    public Task PostedWhileBusy => _postedWhileBusy.Task;

    public override void Post(SendOrPostCallback d, object? state)
    {
        lock (_gate)
        {
            if (_valveOpen)
            {
                // thread-allow: RUNTIME-DISPATCH — a posted continuation, run as the default context runs it
                ThreadPool.QueueUserWorkItem(_ => d(state));
                return;
            }

            if (Volatile.Read(ref _busy) == 1)
                _postedWhileBusy.TrySetResult();

            if (!_queue.IsAddingCompleted)
                _queue.TryAdd((d, state));
        }
    }

    public override void Send(SendOrPostCallback d, object? state) =>
        throw new NotSupportedException("Nothing under test sends synchronously to this context.");

    /// <summary>Runs what is queued, and everything posted from now on, on the thread pool.</summary>
    public void OpenValve()
    {
        lock (_gate)
        {
            _valveOpen = true;
            while (_queue.TryTake(out var item))
            {
                var (callback, state) = item;
                // thread-allow: RUNTIME-DISPATCH — a posted continuation, run as the default context runs it
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
        }
    }

    /// <summary>
    /// Stops the thread as <see cref="Dispose"/> does, then rethrows what the thread's own body threw. The test calls it
    /// on its success path; <see cref="Dispose"/> never throws, so it cannot replace a failure already in flight.
    /// </summary>
    public void Close()
    {
        Stop();
        _thread.ThrowIfFaulted();
    }

    /// <summary>
    /// Stops the thread once what is queued has run, waiting at most <see cref="StopBound"/>. The queue is disposed once the
    /// thread has left it, whether or not its body threw; a thread still blocked is a background thread and is left to
    /// the process. Never throws: the thread's fault is <see cref="Close"/>'s to rethrow.
    /// </summary>
    public void Dispose() => Stop();

    private void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;

        OpenValve();
        _queue.CompleteAdding();
        if (_thread.Wait(StopBound))
            _queue.Dispose();
    }

    private void Run()
    {
        SetSynchronizationContext(this);
        foreach (var (callback, state) in _queue.GetConsumingEnumerable())
        {
            Volatile.Write(ref _busy, 1);
            try
            {
                callback(state);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A callback's failure is its own; an unhandled exception here would end the test process.
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }
    }
}
