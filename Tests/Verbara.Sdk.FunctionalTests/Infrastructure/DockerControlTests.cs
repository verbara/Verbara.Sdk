using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using FluentAssertions;

namespace Verbara.Sdk.FunctionalTests.Infrastructure;

/// <summary>
/// <see cref="DockerControl"/> acts only on the container a fixture of this run set: with none set it refuses, instead
/// of running a <c>docker</c> verb on a fixed name another session's container may carry. No container is needed.
/// </summary>
/// <remarks>
/// <see cref="DockerControl"/> is static and the functional fixture sets it, so this class runs alone, after the
/// parallel collections and their fixtures are gone.
/// </remarks>
[Collection(DockerControlTestsDefinition.Name)]
[Trait("Category", "Functional")]
public sealed class DockerControlTests
{
    [Fact]
    public async Task KillContainerAsync_ShouldThrowNamingTheMissingContainer_WhenNoContainerAndNoNameAreSet()
    {
        DockerControl.Container.Should().BeNull("no functional fixture is alive while this class runs");

        var kill = () => DockerControl.KillContainerAsync();

        await kill.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no Asterisk container*DockerControl.Container*DockerControl.DefaultContainerName*");
    }
}

/// <summary>Runs <see cref="DockerControlTests"/> with no other collection in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DockerControlTestsDefinition
{
    /// <summary>The collection's name.</summary>
    public const string Name = "DockerControl";
}
