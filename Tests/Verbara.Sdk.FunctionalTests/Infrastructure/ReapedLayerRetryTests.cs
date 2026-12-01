using Docker.DotNet.Models;
using DotNet.Testcontainers.Images;
using FluentAssertions;
using Verbara.Sdk.TestInfrastructure.Containers;

namespace Verbara.Sdk.FunctionalTests.Infrastructure;

/// <summary>
/// The retry around the Asterisk image build. No Docker and no category: it runs in the unit lane. The failure it
/// retries is the one a functional leg met when the previous test process's resource reaper removed an identical
/// image whose cached layers the next build was reusing.
/// </summary>
public sealed class ReapedLayerRetryTests
{
    private const string Reaped = "NotFound: content digest sha256:437ef3a6b63d20af6868540e23e0c32779183f1cdaeeb974f607383eb464e52f: not found";

    [Fact]
    public async Task BuildAsync_ShouldBuildOnceMore_WhenTheFirstBuildLostALayerItReused()
    {
        var attempts = 0;

        var image = await ReapedLayerRetry.BuildAsync(_ =>
            ++attempts == 1 ? throw Failed(Reaped) : Task.FromResult("built"), TestContext.Current.CancellationToken);

        (image, attempts).Should().Be(("built", 2), "the removed image took its layers out of the cache, so the second build starts clean");
    }

    [Fact]
    public async Task BuildAsync_ShouldRethrowWithoutBuildingAgain_WhenTheBuildFailedForAnotherReason()
    {
        var attempts = 0;

        var build = () => ReapedLayerRetry.BuildAsync<string>(_ =>
        {
            attempts++;
            throw Failed("The command '/bin/sh -c apt-get update' returned a non-zero code: 100");
        });

        await build.Should().ThrowAsync<ImageBuildFailedException>().WithMessage("*returned a non-zero code: 100*");
        attempts.Should().Be(1, "a broken Dockerfile fails the same way twice, so it is reported at once");
    }

    [Fact]
    public async Task BuildAsync_ShouldRethrowTheSecondFailure_WhenTheSecondBuildLosesALayerToo()
    {
        var attempts = 0;

        var build = () => ReapedLayerRetry.BuildAsync<string>(_ =>
        {
            attempts++;
            throw Failed(Reaped);
        });

        await build.Should().ThrowAsync<ImageBuildFailedException>().WithMessage("*content digest*");
        attempts.Should().Be(2, "one more build, never a loop");
    }

    private static ImageBuildFailedException Failed(string error) =>
        new(new DockerImage("localhost/testcontainers/retry-test:latest"), [new JSONError { Message = error }]);
}
