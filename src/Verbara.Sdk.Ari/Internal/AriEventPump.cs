using System.Threading.Channels;
using Verbara.Sdk;

namespace Verbara.Sdk.Ari.Internal;

/// <summary>
/// Decouples the WebSocket reader thread from event handler execution
/// using System.Threading.Channels for async backpressure-aware queuing.
/// </summary>
/// <remarks>
/// The buffer keeps the newest events: when it is full, a new event discards the oldest one buffered, which is
/// counted in <see cref="DroppedEvents"/> and handed to <see cref="OnEventDropped"/>. Releasing the pump with
/// <see cref="DisposeAsync"/> waits for the event whose handler is running, if any, and delivers none of the events
/// still buffered. A pump started behind an earlier one delivers nothing until that one has delivered everything, and
/// stopping or releasing it stops that one too.
/// </remarks>
public sealed class AriEventPump : IAsyncDisposable
{
    private readonly Channel<AriEvent> _channel;
    private readonly CancellationTokenSource _cts = new();
    private Task? _consumerTask;

    // The earlier pump this one delivers first, if any. Read by the consumer, which lets go of it once it has been
    // delivered: the consumer lives as long as the connection, and would otherwise hold one buffer per connection lost.
    private AriEventPump? _earlier;

    private long _droppedEvents;
    private long _processedEvents;
    private long _droppedOnDispose;

    /// <summary>Maximum events that can be buffered before backpressure is applied.</summary>
    public const int DefaultCapacity = 20_000;

    /// <summary>
    /// Number of events discarded since startup because the buffer was full: each is the oldest event buffered,
    /// discarded to make room for a new one. A write refused because the pump was already released is not counted
    /// here.
    /// </summary>
    public long DroppedEvents => Volatile.Read(ref _droppedEvents);

    /// <summary>Number of events successfully dispatched to handlers.</summary>
    public long ProcessedEvents => Volatile.Read(ref _processedEvents);

    /// <summary>Pending event count in the buffer.</summary>
    public int PendingCount => _channel.Reader.Count;

    /// <summary>
    /// Callback invoked when an event is dropped due to full buffer, with the event discarded: the oldest one
    /// buffered, which made room for the new one.
    /// </summary>
    public Action<AriEvent>? OnEventDropped { get; set; }

    /// <summary>
    /// Number of buffered events the release found undelivered — left in the buffer when the consumer stopped,
    /// including any written after it stopped — counted by <see cref="DisposeAsync"/> once the consumer has returned.
    /// Never counted in <see cref="ProcessedEvents"/> or <see cref="DroppedEvents"/>.
    /// </summary>
    internal long DroppedOnDispose => Volatile.Read(ref _droppedOnDispose);

    public AriEventPump(int capacity = DefaultCapacity)
    {
        // DropOldest never refuses a write for a full buffer: the channel discards its oldest item instead, and
        // reports it only through this callback. Counting in TryEnqueue's refusal branch saw none of them.
        _channel = Channel.CreateBounded<AriEvent>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            },
            OnItemDropped);
    }

    private void OnItemDropped(AriEvent discarded)
    {
        Interlocked.Increment(ref _droppedEvents);
        OnEventDropped?.Invoke(discarded);
    }

    /// <summary>Ends once this pump, and every earlier one it waits for, will run no further handler.</summary>
    internal Task? Delivering => _consumerTask;

    /// <summary>Start consuming events and dispatching to the handler.</summary>
    public void Start(Func<AriEvent, ValueTask> handler)
    {
        _consumerTask = Task.Run(() => ConsumeAsync(handler));
    }

    /// <summary>
    /// Starts consuming behind what is still being delivered: first <paramref name="release"/>, an earlier pump's release
    /// still waiting for its handler, then everything <paramref name="earlier"/> has buffered, in order, and only then this
    /// pump's own events. No two handlers overlap. This pump owns <paramref name="earlier"/> from here on: it completes its
    /// buffer to new events and releases it, stops it when it is stopped itself, and counts what that left undelivered in
    /// its own <see cref="DroppedOnDispose"/>.
    /// </summary>
    internal void Start(Func<AriEvent, ValueTask> handler, AriEventPump? earlier, Task? release)
    {
        _earlier = earlier;
        earlier?._channel.Writer.TryComplete();
        // Registered here and not by the consumer, which can start late: a stop must reach the earlier pump at once.
        var stopEarlier = earlier is null
            ? default
            : _cts.Token.UnsafeRegister(static state => ((AriEventPump)state!)._cts.Cancel(), earlier);
        _consumerTask = Task.Run(() => ConsumeBehindAsync(handler, stopEarlier, release));
    }

    private async Task ConsumeBehindAsync(
        Func<AriEvent, ValueTask> handler, CancellationTokenRegistration stopEarlier, Task? release)
    {
        await using (stopEarlier.ConfigureAwait(false))
        {
            if (release is not null)
                await release.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            if (_earlier?._consumerTask is { } delivering)
                await delivering.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        // After the registration, whose disposal waits for a stop being passed on: that must not find the earlier pump released.
        ReleaseEarlier();

        await ConsumeAsync(handler).ConfigureAwait(false);
    }

    private void ReleaseEarlier()
    {
        if (_earlier is not { } earlier)
            return;

        earlier.CountUndeliveredAndRelease();
        Interlocked.Add(ref _droppedOnDispose, earlier.DroppedOnDispose);
        _earlier = null;
    }

    /// <summary>
    /// Tells the consumer to stop: the event whose handler is running completes, and no further buffered event is
    /// dispatched, of this pump or of an earlier one it waits for. Nothing is released; <see cref="DisposeAsync"/> does
    /// that, and counts what was left.
    /// </summary>
    internal Task StopAsync() => _cts.CancelAsync();

    private async Task ConsumeAsync(Func<AriEvent, ValueTask> handler)
    {
        var reader = _channel.Reader;
        try
        {
            // The stop is checked before every TryRead and after every wait. A ReadAllAsync loop reads every item
            // already buffered without looking at its token again, so a stop requested while a handler ran still
            // delivered the whole buffer after it.
            while (!_cts.IsCancellationRequested && await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (!_cts.IsCancellationRequested && reader.TryRead(out var evt))
                {
                    Interlocked.Increment(ref _processedEvents);
                    await handler(evt).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // The pump was told to stop while it waited for the next event. What is still buffered is not
            // delivered; the release counts it into DroppedOnDispose.
        }
    }

    /// <summary>
    /// Enqueue an event for async dispatch. A full buffer accepts it and discards its oldest event instead (counted
    /// in <see cref="DroppedEvents"/> and reported to <see cref="OnEventDropped"/>). Returns false only when the pump
    /// was already released, and then the event is neither buffered nor counted as a full-buffer drop.
    /// </summary>
    public bool TryEnqueue(AriEvent evt) => _channel.Writer.TryWrite(evt);

    /// <summary>
    /// Stops the pump and releases it. Completes the buffer to new events, waits for the event whose handler is
    /// running (if any) to complete, and delivers nothing after it: every event still buffered is discarded, counted
    /// in <c>DroppedOnDispose</c> and never in <see cref="ProcessedEvents"/>. A second call does nothing.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!_channel.Writer.TryComplete())
            return;

        await _cts.CancelAsync().ConfigureAwait(false);

        if (_consumerTask is not null)
        {
            await _consumerTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        CountUndeliveredAndRelease();
    }

    // Runs after the consumer has returned, so it also counts what the producer wrote after the consumer stopped and
    // before the buffer was completed.
    private void CountUndeliveredAndRelease()
    {
        long undelivered = 0;
        while (_channel.Reader.TryRead(out _))
        {
            undelivered++;
        }

        Interlocked.Add(ref _droppedOnDispose, undelivered);
        _cts.Dispose();
    }
}
