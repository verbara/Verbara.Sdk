using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Verbara.Sdk.Tests.Docker;

/// <summary>
/// The one place that decides what a Docker-backed test run owns on a machine other runs share: the name prefix of
/// every network and container it creates, the label that carries that prefix, and, when configured, the address range
/// its networks take their subnets from. Every fixture creates its networks and builds its containers through here, so
/// a run can list and remove exactly its own resources (<c>docker network ls --filter label=…</c>).
/// </summary>
/// <remarks>
/// <para>
/// This file holds the parts that need no Docker client: reading and validating the two environment variables, the
/// run-name shape, the <c>/24</c> slots of a range, the classifier that recognises the daemon's overlap refusal, and
/// the slot walk. The Testcontainers half (network creation, container builders) is a second file of the same class,
/// linked only into projects that reference Testcontainers.
/// </para>
/// <para>
/// The slot walk lets the Docker daemon arbitrate: a network create on a subnet another network holds is refused
/// (HTTP 403, <see cref="OverlapMessage"/>), and the walk moves to the next slot. Two processes racing for one slot
/// never both get it, so no lock file or shared counter is needed across test assemblies.
/// </para>
/// </remarks>
public static partial class TestDockerResources
{
    /// <summary>The variable naming the prefix of every Docker resource a run creates.</summary>
    public const string PrefixVariable = "VERBARA_FUNCTIONAL_DOCKER_PREFIX";

    /// <summary>The variable naming an IPv4 range (CIDR, <c>/24</c> or shorter) the run's networks take subnets from.</summary>
    public const string SubnetVariable = "VERBARA_FUNCTIONAL_DOCKER_SUBNET";

    /// <summary>The prefix when <see cref="PrefixVariable"/> is unset.</summary>
    public const string DefaultPrefix = "verbara-";

    /// <summary>The label key every network and container the run creates carries, with the prefix as its value.</summary>
    public const string PrefixLabel = "org.verbara.test.prefix";

    /// <summary>The text of the daemon's refusal of a subnet another network already holds.</summary>
    public const string OverlapMessage = "Pool overlaps with other one on this address space";

    private const int SlotPrefixLength = 24;

    private static readonly Lazy<string> ConfiguredPrefix =
        new(() => ParsePrefix(Environment.GetEnvironmentVariable(PrefixVariable)));

    private static readonly Lazy<AddressRange?> ConfiguredRange =
        new(() => ParseRange(Environment.GetEnvironmentVariable(SubnetVariable)));

    /// <summary>
    /// The run's prefix: <see cref="PrefixVariable"/> when set, <see cref="DefaultPrefix"/> otherwise. Read once per
    /// process; an invalid value throws <see cref="InvalidOperationException"/> naming the variable and the value.
    /// </summary>
    public static string Prefix => ConfiguredPrefix.Value;

    /// <summary>
    /// The run's address range from <see cref="SubnetVariable"/>, or <see langword="null"/> when unset (the daemon then
    /// picks each network's subnet). Read once per process; a malformed value throws.
    /// </summary>
    public static AddressRange? Range => ConfiguredRange.Value;

    /// <summary>
    /// A new run name, <c>{Prefix}{purpose}-{8 hex}</c>. It reads both settings, so a malformed value of either
    /// variable fails the fixture that asks for its run name, before that fixture creates anything, whether or not
    /// it creates a network.
    /// </summary>
    public static string NewRunName(string purpose)
    {
        RequireValidSettings();
        return NewRunName(Prefix, purpose);
    }

    /// <summary>
    /// The readiness probe of a <c>postgres</c> container, for <c>UntilCommandIsCompleted</c>: <c>pg_isready</c> over
    /// TCP. On a new data directory the image first runs a temporary server that creates the database and runs the init
    /// scripts, and that server listens on the unix socket only. <c>pg_isready</c> without <c>-h</c> asks the socket,
    /// so it reports that server as ready while every connection from the host is reset, for as long as the
    /// initialization takes. Only the final server listens on TCP, after the database exists. <c>-d</c> does not close
    /// that gap: <c>pg_isready</c> reports success for a database that does not exist.
    /// </summary>
    public static string[] PostgresReadyCommand(string user, string database) =>
        ["pg_isready", "-h", "127.0.0.1", "-U", user, "-d", database];

    /// <summary>Reads both settings, so a malformed value of either throws naming its variable.</summary>
    private static void RequireValidSettings() => _ = (Prefix, Range);

    /// <summary>
    /// Validates a prefix value: <see langword="null"/> gives <see cref="DefaultPrefix"/>; anything else must start a
    /// valid Docker name (<c>[a-zA-Z0-9][a-zA-Z0-9_.-]*</c>), so an empty value, a space, a slash or a leading
    /// <c>-</c> throws <see cref="InvalidOperationException"/> naming the variable and the value.
    /// </summary>
    public static string ParsePrefix(string? value)
    {
        if (value is null)
            return DefaultPrefix;

        if (!DockerName().IsMatch(value))
        {
            throw new InvalidOperationException(
                $"{PrefixVariable} is '{value}', which cannot start a Docker resource name: use letters, digits, " +
                "'_', '.' or '-', beginning with a letter or digit (for example 'agent7-'), or leave it unset for " +
                $"'{DefaultPrefix}'.");
        }

        return value;
    }

    /// <summary><c>{prefix}{purpose}-{8 hex}</c>, the hex fresh on every call.</summary>
    public static string NewRunName(string prefix, string purpose)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(purpose);
        if (!DockerName().IsMatch(purpose))
            throw new ArgumentException($"'{purpose}' is not a Docker name part.", nameof(purpose));

        return prefix + purpose + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
    }

    /// <summary>
    /// Parses a range value: <see langword="null"/> gives <see langword="null"/>; anything else must be an IPv4 CIDR
    /// <c>a.b.c.d/n</c> with <c>n</c> from 0 to 24 and no host bits set, else <see cref="InvalidOperationException"/>
    /// naming the variable and the value.
    /// </summary>
    public static AddressRange? ParseRange(string? value)
    {
        if (value is null)
            return null;

        var slash = value.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0
            || !int.TryParse(value.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            || length > SlotPrefixLength
            || !IPAddress.TryParse(value.AsSpan(0, slash), out var address)
            || address.AddressFamily != AddressFamily.InterNetwork
            || value[..slash].Count(c => c == '.') != 3)
        {
            throw RangeError(value, $"it is not an IPv4 range of prefix length {SlotPrefixLength} or shorter");
        }

        var bytes = address.GetAddressBytes();
        var network = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        var mask = length == 0 ? 0u : uint.MaxValue << (32 - length);
        if ((network & ~mask) != 0)
            throw RangeError(value, "its address has host bits set (write the range's first address)");

        return new AddressRange(value, network, length);
    }

    /// <summary>
    /// Whether a daemon error is its refusal of a subnet another network holds: HTTP 403 with
    /// <see cref="OverlapMessage"/> in the body. Any other status or text is not, so the caller rethrows it.
    /// </summary>
    public static bool IsPoolOverlap(HttpStatusCode status, string? responseBody) =>
        status == HttpStatusCode.Forbidden
        && responseBody is not null
        && responseBody.Contains(OverlapMessage, StringComparison.Ordinal);

    /// <summary>
    /// Walks the <c>/24</c> slots of <paramref name="range"/> from <paramref name="startSlot"/>, wrapping, and returns
    /// what <paramref name="create"/> returns for the first slot the daemon accepts. A failure
    /// <paramref name="isOverlap"/> recognises moves to the next slot; any other failure is rethrown at once; when
    /// every slot was refused it throws <see cref="InvalidOperationException"/> naming <see cref="SubnetVariable"/>
    /// and the range.
    /// </summary>
    public static async Task<T> CreateInRangeAsync<T>(AddressRange range, int startSlot,
        Func<string, CancellationToken, Task<T>> create, Func<Exception, bool> isOverlap,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(isOverlap);

        foreach (var subnet in range.SlotsFrom(startSlot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await create(subnet, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (isOverlap(e))
            {
                // Another network holds this slot; the daemon refused it before creating anything. Try the next.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException(
            $"{SubnetVariable} is '{range.Text}', and every one of its {range.SlotCount} /24 slots is held by " +
            "another network: give this run a range no other run uses, or remove the networks left in it.");
    }

    private static InvalidOperationException RangeError(string value, string why) =>
        new($"{SubnetVariable} is '{value}', but {why}: give an IPv4 range such as '10.213.0.0/20', or leave it " +
            "unset to let Docker choose each network's subnet.");

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex DockerName();

    /// <summary>An IPv4 range of prefix length 24 or shorter, and its <c>/24</c> slots.</summary>
    /// <param name="Text">The range as configured.</param>
    /// <param name="Network">The range's first address, host order.</param>
    /// <param name="PrefixLength">The range's prefix length, 0 to 24.</param>
    public readonly record struct AddressRange(string Text, uint Network, int PrefixLength)
    {
        /// <summary>How many <c>/24</c> slots the range holds.</summary>
        public int SlotCount => 1 << (SlotPrefixLength - PrefixLength);

        /// <summary>The <paramref name="index"/>th <c>/24</c> of the range, as CIDR text.</summary>
        public string Slot(int index)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, SlotCount);
            var address = Network + ((uint)index << 8);
            return string.Create(CultureInfo.InvariantCulture,
                $"{address >> 24}.{(address >> 16) & 0xFF}.{(address >> 8) & 0xFF}.0/{SlotPrefixLength}");
        }

        /// <summary>Every slot once, starting at <paramref name="start"/> (taken modulo the count) and wrapping.</summary>
        public IEnumerable<string> SlotsFrom(int start)
        {
            var count = SlotCount;
            var first = ((start % count) + count) % count;
            for (var i = 0; i < count; i++)
                yield return Slot((first + i) % count);
        }
    }
}
