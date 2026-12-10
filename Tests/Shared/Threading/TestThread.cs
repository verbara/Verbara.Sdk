using System.Runtime.ExceptionServices;

namespace Verbara.Sdk.Tests.Shared.Threading;

/// <summary>
/// A dedicated thread for a test, whose body's exception is captured and rethrown in the test when it joins the thread.
/// Every thread a test starts goes through this type; a governance guard fails the build on a <see cref="System.Threading.Thread"/>
/// created anywhere else under <c>Tests/</c>.
/// </summary>
/// <remarks>
/// <para>
/// An exception that leaves a raw thread's body is unhandled: the runtime ends the whole test process, so every test still
/// running is lost and the report names none of them. Under mutation testing that is most of what a mutant in concurrent
/// code produces: a host crash instead of a failing test. Here the body runs inside a catch that records the exception,
/// and <see cref="Join()"/>, <see cref="Join(TimeSpan)"/>, <see cref="ThrowIfFaulted"/> and <see cref="JoinAll"/> rethrow it,
/// with its original stack, on the test's own thread, where the runner reports it as that test's failure.
/// </para>
/// <para>
/// The thread is a background thread, so one left blocked by a failing test never keeps the process alive. It is created
/// when this object is and started by <see cref="Start"/>, which captures the caller's execution context exactly as
/// <see cref="System.Threading.Thread.Start()"/> does (suppress the flow around <see cref="Start"/> to start it empty).
/// </para>
/// </remarks>
internal sealed class TestThread
{
    private readonly Thread _thread;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ExceptionDispatchInfo? _fault;

    private TestThread(Action body, string? name)
    {
        ArgumentNullException.ThrowIfNull(body);

        _thread = new Thread(() => Run(body)) { IsBackground = true, Name = name };

        // Completion faults with the body's exception; observing it here keeps a test that only joins from
        // leaving an unobserved task exception behind.
        _ = _completion.Task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    /// <summary>The underlying thread, for what a test reads of it (its state, its identity); never start or join it directly.</summary>
    public Thread Thread => _thread;

    /// <summary>The thread's managed id.</summary>
    public int ManagedThreadId => _thread.ManagedThreadId;

    /// <summary>The thread's state.</summary>
    public ThreadState ThreadState => _thread.ThreadState;

    /// <summary>Whether the thread has started and not yet finished.</summary>
    public bool IsAlive => _thread.IsAlive;

    /// <summary>Completes when the body returns, and faults with the body's exception when it throws.</summary>
    public Task Completion => _completion.Task;

    /// <summary>Creates the thread without starting it.</summary>
    public static TestThread Create(Action body, string? name = null) => new(body, name);

    /// <summary>Creates the thread and starts it.</summary>
    public static TestThread Start(Action body, string? name = null)
    {
        var thread = new TestThread(body, name);
        thread.Start();
        return thread;
    }

    /// <summary>Starts the thread.</summary>
    public void Start() => _thread.Start();

    /// <summary>Waits for the thread to finish, then rethrows the body's exception, if it threw one.</summary>
    public void Join()
    {
        _thread.Join();
        ThrowIfFaulted();
    }

    /// <summary>
    /// Waits for the thread to finish for at most <paramref name="timeout"/>, and rethrows the body's exception when it
    /// finished by throwing one.
    /// </summary>
    /// <returns>Whether the thread finished within <paramref name="timeout"/>.</returns>
    public bool Join(TimeSpan timeout)
    {
        if (!_thread.Join(timeout))
            return false;

        ThrowIfFaulted();
        return true;
    }

    /// <summary>
    /// Waits for the thread to finish for at most <paramref name="timeout"/> without rethrowing what the body threw: for a
    /// path that may run while the test's own failure is in flight (a <c>finally</c>, a <c>Dispose</c>), where a throw would
    /// replace it. The fault stays for <see cref="ThrowIfFaulted"/> or <see cref="ThrowIfAnyFaulted"/>.
    /// </summary>
    /// <returns>Whether the thread finished within <paramref name="timeout"/>.</returns>
    public bool Wait(TimeSpan timeout) => _thread.Join(timeout);

    /// <summary>Rethrows the body's exception, with its original stack, if it has thrown one.</summary>
    public void ThrowIfFaulted() => Volatile.Read(ref _fault)?.Throw();

    /// <summary>
    /// Rethrows what the bodies of <paramref name="threads"/> have thrown so far, without waiting for any of them: the
    /// exception itself when one did, an <see cref="AggregateException"/> of them all when several did.
    /// </summary>
    public static void ThrowIfAnyFaulted(IEnumerable<TestThread> threads)
    {
        ArgumentNullException.ThrowIfNull(threads);

        var faults = Faults(threads);
        if (faults.Count == 1)
            faults[0].Throw();
        if (faults.Count > 1)
            throw new AggregateException(faults.Select(fault => fault.SourceException));
    }

    /// <summary>
    /// Joins every thread, then rethrows what their bodies threw: the exception itself when one did, an
    /// <see cref="AggregateException"/> of them all when several did. Every thread is joined before anything is thrown,
    /// so a fault in one never leaves another running past the test.
    /// </summary>
    public static void JoinAll(IEnumerable<TestThread> threads)
    {
        ArgumentNullException.ThrowIfNull(threads);

        var all = threads.ToList();
        foreach (var thread in all)
            thread._thread.Join();

        ThrowIfAnyFaulted(all);
    }

    /// <summary>
    /// Joins every thread while <paramref name="failure"/>, the test's own exception, is in flight, and returns what to
    /// throw so that neither hides the other: <see langword="null"/> when no thread faulted (rethrow
    /// <paramref name="failure"/> with <c>throw;</c>, keeping its stack), or an <see cref="AggregateException"/> whose first
    /// inner exception is <paramref name="failure"/>, followed by each thread's fault.
    /// </summary>
    public static AggregateException? JoinAllBehind(Exception failure, IEnumerable<TestThread> threads)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentNullException.ThrowIfNull(threads);

        var all = threads.ToList();
        foreach (var thread in all)
            thread._thread.Join();

        var faults = Faults(all);
        return faults.Count == 0
            ? null
            : new AggregateException([failure, .. faults.Select(fault => fault.SourceException)]);
    }

    private static List<ExceptionDispatchInfo> Faults(IEnumerable<TestThread> threads) =>
        threads.Select(thread => Volatile.Read(ref thread._fault)).OfType<ExceptionDispatchInfo>().ToList();

    private void Run(Action body)
    {
        try
        {
            body();
        }
        // Captured for the test's thread, which rethrows it on join: left unhandled here, it would end the test process.
        // An out-of-memory condition is left to the runtime, as everywhere else in these tests.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Volatile.Write(ref _fault, ExceptionDispatchInfo.Capture(ex));
            _completion.TrySetException(ex);
            return;
        }

        _completion.TrySetResult();
    }
}
