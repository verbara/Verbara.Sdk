namespace Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;

using System.Diagnostics;
using Verbara.Sdk.TestInfrastructure.Containers;

public static class DockerControl
{
    /// <summary>
    /// The Asterisk container of the run's functional fixture, set by <c>FunctionalTestFixture.InitializeAsync</c> and
    /// cleared at its disposal. Kill, start and restart with no name act on it through Testcontainers.
    /// </summary>
    public static AsteriskContainer? Container { get; set; }

    /// <summary>
    /// The name of that container, set and cleared with <see cref="Container"/>; the <c>docker</c> CLI verbs act on it
    /// when no name is given. There is no fixed fallback: with neither set, a verb with no name throws instead of
    /// acting on a container another session may own.
    /// </summary>
    public static string? DefaultContainerName { get; set; }

    public static async Task KillContainerAsync(string? name = null)
    {
        // Prefer Testcontainers StopAsync: sends SIGTERM + SIGKILL, container remains
        // restartable. docker kill via CLI sometimes leaves containers non-restartable
        // in CI because the daemon-managed lifecycle differs from the SDK's state machine.
        if (Container is not null && name is null)
        {
            await Container.StopAsync().ConfigureAwait(false);
            return;
        }

        await RunDockerAsync($"kill {Target(name)}").ConfigureAwait(false);
    }

    public static async Task StartContainerAsync(string? name = null)
    {
        if (Container is not null && name is null)
        {
            // Testcontainers StartAsync re-applies the full wait strategy after restart
            // (fully-booted check + port check), ensuring Asterisk has loaded its modules,
            // the dialplan included, AND the AMI port listens before returning.
            await Container.StartAsync().ConfigureAwait(false);
            // Refresh env vars — mapped host ports may be reassigned after a stop/start cycle.
            Environment.SetEnvironmentVariable("ASTERISK_HOST", Container.Host);
            Environment.SetEnvironmentVariable("ASTERISK_AMI_PORT",
                Container.AmiPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Environment.SetEnvironmentVariable("ASTERISK_ARI_PORT",
                Container.AriPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return;
        }
        await RunDockerAsync($"start {Target(name)}").ConfigureAwait(false);
    }

    public static async Task RestartContainerAsync(string? name = null)
    {
        if (Container is not null && name is null)
        {
            await Container.StopAsync().ConfigureAwait(false);
            await StartContainerAsync().ConfigureAwait(false); // reuse env-var refresh logic
            return;
        }
        await RunDockerAsync($"restart {Target(name)}").ConfigureAwait(false);
    }

    public static async Task PauseContainerAsync(string? name = null)
        => await RunDockerAsync($"pause {Target(name)}").ConfigureAwait(false);

    public static async Task UnpauseContainerAsync(string? name = null)
        => await RunDockerAsync($"unpause {Target(name)}").ConfigureAwait(false);

    public static async Task WaitForHealthyAsync(string? name = null, TimeSpan? timeout = null)
    {
        // When Container is set, StartContainerAsync already invoked Container.StartAsync()
        // which re-applied the full Testcontainers wait strategy (fully booted + AMI port).
        // Both checks passed before StartAsync returned, so there is nothing more to poll.
        if (Container is not null && name is null)
            return;

        // Docker-compose / CLI mode: poll manually.
        var containerName = Target(name);
        // 60s — Asterisk may take time to fully start, especially after a restart in CI.
        timeout ??= TimeSpan.FromSeconds(60);
        var deadline = DateTime.UtcNow + timeout.Value;

        // Read mapped host/port from env vars so the TCP probe targets the correct endpoint.
        var amiHost = Environment.GetEnvironmentVariable("ASTERISK_HOST") ?? "localhost";
        var amiPort = int.TryParse(
            Environment.GetEnvironmentVariable("ASTERISK_AMI_PORT"),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var p) ? p : 5038;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                // Step 1: verify Asterisk has finished starting. "core waitfullybooted" blocks until the boot ends
                // and then prints "Asterisk has fully booted."; while the remote console is not up it prints
                // "Unable to connect". The AMI port opens before the modules load, so a dialplan Originate sent
                // between the two is refused. Uses ArgumentList so the command is passed as a single argument
                // to asterisk -rx — required by the Asterisk CLI argument parser.
                var result = await ExecInContainerAsync(containerName, "asterisk", "-rx", "core waitfullybooted")
                    .ConfigureAwait(false);
                if (!result.Contains("fully booted", StringComparison.Ordinal))
                {
                    await Task.Delay(1000).ConfigureAwait(false);
                    continue;
                }

                // Step 2: verify the AMI TCP port is accepting connections.
                // docker exec confirms the Asterisk process is up, but the AMI module
                // (manager.so) may not have started listening yet — a TCP probe here
                // prevents the next test from getting Connection refused on ConnectAsync.
                using var probe = new System.Net.Sockets.TcpClient();
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(2));
                await probe.ConnectAsync(amiHost, amiPort, cts.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException or IOException)
            {
                // Container not yet ready: the AMI port refused the probe, the probe timed out, or
                // reading the docker exec output failed. Retry until the deadline.
            }
            await Task.Delay(1000).ConfigureAwait(false);
        }

        throw new TimeoutException($"Container {containerName} did not become ready within {timeout}");
    }

    private static string Target(string? name) =>
        name ?? DefaultContainerName ?? throw new InvalidOperationException(
            "DockerControl has no Asterisk container to act on: DockerControl.Container and " +
            "DockerControl.DefaultContainerName are both unset (no functional fixture of this run is initialized) and " +
            "no container name was given. It never falls back to a fixed name, which could be another session's container.");

    private static async Task<string> ExecInContainerAsync(string containerName, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "docker",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(containerName);
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        return output;
    }

    private static async Task<string> RunDockerAsync(string args)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "docker",
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        return output;
    }
}
