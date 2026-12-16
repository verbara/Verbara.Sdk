using Verbara.Sdk;
using Microsoft.Extensions.Hosting;

namespace Verbara.Sdk.Hosting;

/// <summary>
/// Hosted service that connects the ARI client on application start and disconnects on stop.
/// </summary>
public sealed class AriConnectionHostedService(IAriClient client) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken) =>
        await client.ConnectAsync(cancellationToken).ConfigureAwait(false);

    public async Task StopAsync(CancellationToken cancellationToken) =>
        await client.DisconnectAsync(cancellationToken).ConfigureAwait(false);
}
