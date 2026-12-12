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
    [Theory]
    [InlineData("kill")]
    [InlineData("start")]
    [InlineData("restart")]
    [InlineData("pause")]
    [InlineData("unpause")]
    [InlineData("wait-for-healthy")]
    public async Task Verb_ShouldThrowNamingTheMissingContainer_WhenNoContainerAndNoNameAreSet(string verb)
    {
        DockerControl.Container.Should().BeNull("no functional fixture is alive while this class runs");
        DockerControl.DefaultContainerName.Should().BeNull("no functional fixture is alive while this class runs");

        Func<Task> act = verb switch
        {
            "kill" => () => DockerControl.KillContainerAsync(),
            "start" => () => DockerControl.StartContainerAsync(),
            "restart" => () => DockerControl.RestartContainerAsync(),
            "pause" => () => DockerControl.PauseContainerAsync(),
            "unpause" => () => DockerControl.UnpauseContainerAsync(),
            "wait-for-healthy" => () => DockerControl.WaitForHealthyAsync(timeout: TimeSpan.FromSeconds(1)),
            _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, "not a DockerControl verb"),
        };

        await act.Should().ThrowAsync<InvalidOperationException>()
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
