using System.Security.Cryptography;
using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Images;
using DotNet.Testcontainers.Networks;

namespace Verbara.Sdk.Tests.Docker;

/// <summary>
/// The Testcontainers half of <see cref="TestDockerResources"/>: the network every fixture creates and the container
/// builder every fixture starts from, both named under the run's prefix and labelled with it.
/// </summary>
public static partial class TestDockerResources
{
    /// <summary>
    /// A container builder for <paramref name="image"/>, already named <paramref name="name"/> and carrying
    /// <see cref="PrefixLabel"/>. The caller adds ports (always random host ports), mounts, network and wait strategy.
    /// </summary>
    /// <param name="image">The image reference.</param>
    /// <param name="name">The container's name; it must start with <see cref="Prefix"/> (a run name, or one plus a role).</param>
    public static ContainerBuilder Container(string image, string name) => Own(new ContainerBuilder(image), name);

    /// <inheritdoc cref="Container(string, string)"/>
    public static ContainerBuilder Container(IImage image, string name) => Own(new ContainerBuilder(image), name);

    /// <summary>
    /// Creates the network <paramref name="runName"/>, labelled with the prefix, and returns it; the caller disposes it.
    /// With <see cref="SubnetVariable"/> set, the network takes the first free <c>/24</c> of the range, starting at a
    /// random slot; otherwise the daemon picks its subnet. A malformed variable throws before anything is created.
    /// </summary>
    public static Task<INetwork> CreateNetworkAsync(string runName, CancellationToken cancellationToken = default)
    {
        RequireOwnName(runName);
        return CreateNetworkAsync(runName, Range, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Creates the network <paramref name="runName"/> as <see cref="CreateNetworkAsync(string, CancellationToken)"/>
    /// does, but in <paramref name="range"/> instead of the configured one (<see langword="null"/>: the daemon picks the
    /// subnet). For tests of the slot walk itself, which need a range of their own whatever the run configured.
    /// </summary>
    /// <param name="runName">The network's name; it must start with <see cref="Prefix"/>.</param>
    /// <param name="range">The range to take a <c>/24</c> from, or <see langword="null"/>.</param>
    /// <param name="startSlot">The slot the walk starts at; a random one when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the walk between slots and the create in flight.</param>
    public static async Task<INetwork> CreateNetworkAsync(string runName, AddressRange? range, int? startSlot = null,
        CancellationToken cancellationToken = default)
    {
        RequireOwnName(runName);
        if (range is not { } configured)
        {
            var network = BuildNetwork(runName, subnet: null);
            await CreateOrDisposeAsync(network, cancellationToken).ConfigureAwait(false);
            return network;
        }

        return await CreateInRangeAsync(configured, startSlot ?? RandomNumberGenerator.GetInt32(configured.SlotCount),
            async (subnet, token) =>
            {
                var network = BuildNetwork(runName, subnet);
                await CreateOrDisposeAsync(network, token).ConfigureAwait(false);
                await Console.Error.WriteLineAsync($"[docker] network {runName} on {subnet} ({SubnetVariable}={configured.Text})")
                    .ConfigureAwait(false);
                return network;
            },
            IsPoolOverlap, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether <paramref name="exception"/>, or one it wraps, is the daemon's overlap refusal.</summary>
    public static bool IsPoolOverlap(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is DockerApiException api && IsPoolOverlap(api.StatusCode, api.ResponseBody))
                return true;
        }

        return false;
    }

    private static ContainerBuilder Own(ContainerBuilder builder, string name)
    {
        RequireOwnName(name);
        return builder.WithName(name).WithLabel(PrefixLabel, Prefix);
    }

    private static INetwork BuildNetwork(string name, string? subnet)
    {
        var builder = new NetworkBuilder().WithName(name).WithLabel(PrefixLabel, Prefix);
        if (subnet is not null)
        {
            builder = builder.WithCreateParameterModifier(parameters =>
                parameters.IPAM = new IPAM { Config = [new IPAMConfig { Subnet = subnet }] });
        }

        return builder.Build();
    }

    private static async Task CreateOrDisposeAsync(INetwork network, CancellationToken cancellationToken)
    {
        try
        {
            await network.CreateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await network.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void RequireOwnName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        RequireValidSettings();
        if (!name.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"'{name}' does not start with the run's prefix '{Prefix}'; build it with {nameof(NewRunName)}.", nameof(name));
        }
    }
}
