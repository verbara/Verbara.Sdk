using DotNet.Testcontainers.Images;

namespace Verbara.Sdk.TestInfrastructure.Containers;

/// <summary>
/// Builds an image once more when the first build failed because a layer it reused was removed while it ran.
/// </summary>
/// <remarks>
/// Every test process builds the same Asterisk image, and the build reuses the cached layers of any identical image
/// on the Docker host. When the previous process ends, its resource reaper removes that process's image about ten
/// seconds later. A build that starts in that moment loses a layer it was reusing and fails with
/// "NotFound: content digest ...: not found", leaving no image. The removal took those layers out of the cache, so a
/// second build starts from scratch and does not meet the same race. Any other failure is reported at once: a broken
/// Dockerfile fails the same way twice.
/// </remarks>
public static class ReapedLayerRetry
{
    /// <summary>What Docker reports when content a build reused was removed under it.</summary>
    public const string RemovedContent = "content digest";

    /// <summary>Runs <paramref name="build"/>, and runs it once more if it lost a layer it reused.</summary>
    public static async Task<T> BuildAsync<T>(Func<CancellationToken, Task<T>> build, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(build);
        try
        {
            return await build(ct).ConfigureAwait(false);
        }
        catch (ImageBuildFailedException ex) when (ex.Message.Contains(RemovedContent, StringComparison.Ordinal))
        {
            return await build(ct).ConfigureAwait(false);
        }
    }
}
