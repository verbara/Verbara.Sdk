using System.Diagnostics;

namespace Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;

/// <summary>Asks the Docker host what exists, through the <c>docker</c> CLI, independently of Testcontainers.</summary>
public static class DockerCli
{
    /// <summary>The names of the networks whose name contains <paramref name="name"/> and that carry <paramref name="label"/> when given.</summary>
    public static Task<IReadOnlyList<string>> NetworksAsync(string name, string? label = null) =>
        RunAsync(["network", "ls", .. Filters(name, label), "--format", "{{.Name}}"]);

    /// <summary>The names of the containers, running or not, whose name contains <paramref name="name"/> and that carry <paramref name="label"/> when given.</summary>
    public static Task<IReadOnlyList<string>> ContainersAsync(string name, string? label = null) =>
        RunAsync(["ps", "-a", .. Filters(name, label), "--format", "{{.Names}}"]);

    /// <summary>The IPv4 subnets of the network <paramref name="network"/>.</summary>
    public static Task<IReadOnlyList<string>> SubnetsAsync(string network) =>
        RunAsync(["network", "inspect", network, "--format", "{{range .IPAM.Config}}{{println .Subnet}}{{end}}"]);

    /// <summary>Runs <c>docker</c> with <paramref name="args"/> and returns its non-empty output lines; a non-zero exit throws.</summary>
    public static async Task<IReadOnlyList<string>> RunAsync(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("docker did not start");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"docker {string.Join(' ', args)} exited {process.ExitCode}: {await stderr.ConfigureAwait(false)}");
        }

        return (await stdout.ConfigureAwait(false))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string[] Filters(string name, string? label) =>
        label is null ? ["--filter", "name=" + name] : ["--filter", "name=" + name, "--filter", "label=" + label];
}
