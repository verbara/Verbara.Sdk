using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Verbara.Sdk.Cluster.Primitives.InMemory;

/// <summary>
/// Reference in-memory implementation of <see cref="IClusterTransport"/> suitable for
/// tests and single-instance deployments. Publishers fan out to all active subscribers
/// via bounded channels; closing the subscription disposes its channel and removes it.
/// </summary>
/// <remarks>
/// This implementation is not durable: events published before a subscriber registers
/// are not replayed, and events buffered in a dropped subscriber's channel are lost.
/// Use a persistent transport (Redis, PostgreSQL, NATS) for production multi-node setups.
/// </remarks>
public sealed class InMemoryClusterTransport : IClusterTransport
{
    private readonly List<Channel<ClusterEvent>> _subscribers = [];
    private readonly Lock _subscribersLock = new();

    internal int SubscriberCount
    {
        get
        {
            lock (_subscribersLock) { return _subscribers.Count; }
        }
    }

    /// <inheritdoc />
    public async ValueTask PublishAsync(ClusterEvent clusterEvent, CancellationToken cancellationToken = default)
    {
        List<Channel<ClusterEvent>> snapshot;
        lock (_subscribersLock)
        {
            snapshot = [.. _subscribers];
        }

        foreach (var channel in snapshot)
        {
            await channel.Writer.WriteAsync(clusterEvent, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ClusterEvent> SubscribeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<ClusterEvent>();
        lock (_subscribersLock)
        {
            _subscribers.Add(channel);
        }

        try
        {
            await foreach (var evt in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return evt;
            }
        }
        finally
        {
            lock (_subscribersLock)
            {
                _subscribers.Remove(channel);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        List<Channel<ClusterEvent>> snapshot;
        lock (_subscribersLock)
        {
            snapshot = [.. _subscribers];
            _subscribers.Clear();
        }

        foreach (var channel in snapshot)
        {
            channel.Writer.TryComplete();
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// In-memory <see cref="IDistributedLock"/> implementation backed by a concurrent dictionary
/// with expiry-based eviction. Appropriate for tests and single-instance deployments.
/// </summary>
public sealed class InMemoryDistributedLock : IDistributedLock
{
    private readonly ConcurrentDictionary<string, Entry> _locks = new();
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance using <see cref="TimeProvider.System"/>.</summary>
    public InMemoryDistributedLock() : this(TimeProvider.System) { }

    /// <summary>Initializes a new instance using the supplied time provider.</summary>
    public InMemoryDistributedLock(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public ValueTask<bool> TryAcquireAsync(string resource, string owner, TimeSpan expiry, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var newExpiry = now + expiry;

        var result = _locks.AddOrUpdate(
            resource,
            _ => new Entry(owner, newExpiry),
            (_, existing) =>
            {
                if (existing.Owner == owner || existing.Expiry <= now)
                    return new Entry(owner, newExpiry);
                return existing;
            });

        return ValueTask.FromResult(result.Owner == owner);
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(string resource, string owner, CancellationToken cancellationToken = default)
        => await TryReleaseAsync(resource, owner, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public ValueTask<bool> TryReleaseAsync(string resource, string owner, CancellationToken cancellationToken = default)
    {
        // Compare-and-remove: TryRemove(KeyValuePair) removes only while the stored entry is still the one read, so a
        // takeover written between the read and the removal is never removed. A renewal by the same owner also writes a
        // new entry; it still names the owner, so read it again. Each failed attempt means a concurrent write landed; the
        // loop stops once the entry is removed, gone, or names another owner. The token is checked after every read and
        // before every removal, so nothing the owner acquires after cancelling this call is removed.
        while (_locks.TryGetValue(resource, out var entry) && entry.Owner == owner)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_locks.TryRemove(new KeyValuePair<string, Entry>(resource, entry)))
                return ValueTask.FromResult(true);
        }

        return ValueTask.FromResult(false);
    }

    // Compared by reference: two acquisitions with the same owner and the same expiry are still two entries.
    private sealed class Entry(string owner, DateTimeOffset expiry)
    {
        public string Owner { get; } = owner;

        public DateTimeOffset Expiry { get; } = expiry;
    }
}
