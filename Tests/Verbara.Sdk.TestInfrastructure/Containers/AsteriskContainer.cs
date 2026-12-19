using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using DotNet.Testcontainers.Networks;
using Verbara.Sdk.Tests.Docker;

namespace Verbara.Sdk.TestInfrastructure.Containers;

/// <summary>
/// Wraps the unified Asterisk container running in Realtime mode
/// (PostgreSQL-backed PJSIP). Requires a shared network with PostgresContainer.
///
/// Asterisk version is controlled by the <c>ASTERISK_VERSION</c> environment variable
/// (defaults to <c>22</c>). CI matrices set this per job to validate the SDK against
/// both Asterisk 22 LTS and Asterisk 23 Standard. The image is built on the base
/// <c>docker/asterisk-base-images.txt</c> pins for that version (<see cref="AsteriskBaseImages"/>);
/// a version with no line fails before any build. <c>CODEC_OPUS_VERSION</c> defaults
/// to <c>{ASTERISK_VERSION}.0_1.3.0</c>; override only if a non-default Digium codec
/// build is required.
/// <para>
/// With <c>ASTERISK_TEST_IMAGE</c> set, <see cref="CreateImageAsync"/> builds nothing and returns that image, which must
/// already exist on the Docker host (<see cref="PrebuiltAsteriskImage"/>); the image then decides the Asterisk version,
/// so <c>ASTERISK_VERSION</c> should name the same one.
/// </para>
/// </summary>
public sealed class AsteriskContainer : IAsyncDisposable
{
    private readonly IContainer _container;

    public string Host => _container.Hostname;
    public int AmiPort => _container.GetMappedPublicPort(5038);
    public int AriPort => _container.GetMappedPublicPort(8088);
    public string ContainerName => _container.Name;

    /// <summary>
    /// The container's address on its network. On a Linux Docker host the host reaches it directly, with no published
    /// port and no userland proxy in between, so a TCP connect to it succeeds only once Asterisk itself listens.
    /// </summary>
    public string NetworkAddress => _container.IpAddress;

    /// <summary>An Asterisk container from <paramref name="image"/>, on <paramref name="network"/>.</summary>
    /// <param name="network">The network the container joins, under <paramref name="networkAlias"/>.</param>
    /// <param name="image">The image from <see cref="CreateImageAsync"/>.</param>
    /// <param name="configDirectory">
    /// The directory mounted read-only on <c>/etc/asterisk</c>; the shared functional configuration by default. A test
    /// that needs a configuration of its own writes one and mounts it here.
    /// </param>
    /// <param name="name">
    /// The container's name, which must start with the run's prefix (<see cref="TestDockerResources.Prefix"/>); a new
    /// run name of purpose <c>asterisk</c> when omitted.
    /// </param>
    /// <param name="publishPorts">
    /// Whether AMI (5038) and ARI (8088) are published on random host ports, which <see cref="AmiPort"/> and
    /// <see cref="AriPort"/> read. A test that reaches the container at <see cref="NetworkAddress"/> publishes none.
    /// </param>
    /// <param name="networkAlias">The name other containers on <paramref name="network"/> reach it by.</param>
    public AsteriskContainer(INetwork network, IImage image, string? configDirectory = null, string? name = null,
        bool publishPorts = true, string networkAlias = "asterisk")
    {
        var builder = TestDockerResources.Container(image, name ?? TestDockerResources.NewRunName("asterisk"));

        if (publishPorts)
            builder = builder.WithPortBinding(5038, true).WithPortBinding(8088, true);

        _container = builder
            // Linux Docker: route host.docker.internal → host gateway so Asterisk can reach the FastAGI test server.
            .WithExtraHost("host.docker.internal", "host-gateway")
            .WithBindMount(configDirectory ?? DockerPaths.AsteriskConfig, "/etc/asterisk", AccessMode.ReadOnly)
            .WithNetwork(network)
            .WithNetworkAliases(networkAlias)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    // Step 1: Asterisk has finished starting. `core waitfullybooted` exits 1 while the remote console
                    // is not up yet and blocks until the boot ends, then exits 0. The AMI port alone is not enough:
                    // Asterisk accepts and answers AMI logins before it has loaded its modules, and an Originate into
                    // the dialplan sent in that window is answered "Extension does not exist" because pbx_config has
                    // not loaded extensions.conf yet. This holds after a StopAsync/StartAsync restart cycle too, which
                    // re-applies this strategy, so the test that runs next to a reconnection test dials a loaded
                    // dialplan.
                    .UntilCommandIsCompleted("asterisk", "-rx", "core waitfullybooted")
                    // Step 2: AMI TCP port is accepting connections from inside the container.
                    .UntilInternalTcpPortIsAvailable(5038))
            .Build();
    }

    // Cache the image build so parallel fixture initializations (e.g. FunctionalCollection +
    // RealtimeCollection in the same test assembly) share one build instead of competing.
    // The cache is read only under _buildLock: a few fixtures per assembly call this, so a
    // lock-free fast path in front of the lock would save nothing worth an unsynchronised read.
    private static IImage? _cachedImage;
    private static readonly SemaphoreSlim _buildLock = new(1, 1);

    public static async Task<IImage> CreateImageAsync(CancellationToken ct = default)
    {
        await _buildLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cachedImage is not null) return _cachedImage;

            // An image the operator built already runs as it is: Testcontainers' build pre-pulls the Dockerfile's base
            // by tag, which fails for a base that exists only on this host (see PrebuiltAsteriskImage).
            if (PrebuiltAsteriskImage.Configured() is { } prebuilt)
            {
                _cachedImage = await PrebuiltAsteriskImage.ResolveAsync(prebuilt, ct).ConfigureAwait(false);
                return _cachedImage;
            }

            var asteriskVersion = Environment.GetEnvironmentVariable("ASTERISK_VERSION") ?? "22";
            var codecOpusVersion = Environment.GetEnvironmentVariable("CODEC_OPUS_VERSION")
                ?? $"{asteriskVersion}.0_1.3.0";
            var baseImage = AsteriskBaseImages.Resolve(asteriskVersion);

            // A fresh builder per attempt, so a second build gets an image name of its own (see ReapedLayerRetry).
            _cachedImage = await ReapedLayerRetry.BuildAsync<IImage>(async token =>
            {
                var image = new ImageFromDockerfileBuilder()
                    .WithDockerfile("Dockerfile.asterisk")
                    .WithDockerfileDirectory(DockerPaths.DockerDir)
                    .WithBuildArgument("ASTERISK_VERSION", asteriskVersion)
                    .WithBuildArgument("CODEC_OPUS_VERSION", codecOpusVersion)
                    .WithBuildArgument("ASTERISK_BASE_IMAGE", baseImage)
                    .Build();

                await image.CreateAsync(token).ConfigureAwait(false);
                return image;
            }, ct).ConfigureAwait(false);
            return _cachedImage;
        }
        finally
        {
            _buildLock.Release();
        }
    }

    public Task StartAsync(CancellationToken ct = default) => _container.StartAsync(ct);

    /// <summary>Stops the container (graceful SIGTERM + SIGKILL). Preserves the container so it can be restarted.</summary>
    public Task StopAsync(CancellationToken ct = default) => _container.StopAsync(ct);

    public Task<ExecResult> ExecAsync(IList<string> command, CancellationToken ct = default)
        => _container.ExecAsync(command, ct);

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
