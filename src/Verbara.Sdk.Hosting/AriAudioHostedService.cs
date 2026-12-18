using Verbara.Sdk.Ari.Audio;
using Microsoft.Extensions.Hosting;

namespace Verbara.Sdk.Hosting;

/// <summary>
/// Hosted service that starts and stops ARI audio servers (AudioSocket and optional WebSocket)
/// for automatic lifecycle management with the application host.
/// </summary>
public sealed class AriAudioHostedService(
    AudioSocketServer audioSocketServer,
    WebSocketAudioServer? webSocketAudioServer = null) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await audioSocketServer.StartAsync(cancellationToken).ConfigureAwait(false);
        if (webSocketAudioServer is not null)
            await webSocketAudioServer.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (webSocketAudioServer is not null)
            await webSocketAudioServer.StopAsync(cancellationToken).ConfigureAwait(false);
        await audioSocketServer.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}
