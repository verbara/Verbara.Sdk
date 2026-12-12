using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using Verbara.Sdk.TestInfrastructure.Stacks;
using Verbara.Sdk.Tests.Docker;
using FluentAssertions;

namespace Verbara.Sdk.FunctionalTests.Infrastructure;

/// <summary>
/// The shared functional fixture's network and containers carry the run's prefix and label, and land in the
/// configured address range when one is set; read from the Docker host through the CLI, not from Testcontainers.
/// </summary>
[Collection("Functional")]
[Trait("Category", "Functional")]
public sealed class DockerIsolationSharedFixtureTests(FunctionalTestFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public async Task SharedFixture_ShouldBeListedByThePrefixLabel_WhenItsNetworkAndContainersAreQueried()
    {
        var label = TestDockerResources.PrefixLabel + "=" + TestDockerResources.Prefix;
        var runName = fixture.RunName;

        var networks = await DockerCli.NetworksAsync(runName, label);
        var containers = await DockerCli.ContainersAsync(runName, label);
        var subnets = await DockerCli.SubnetsAsync(runName);
        output.WriteLine($"{runName}: networks [{string.Join(", ", networks)}], containers [{string.Join(", ", containers)}], " +
                         $"subnets [{string.Join(", ", subnets)}], range {TestDockerResources.Range?.Text ?? "(unset)"}");

        runName.Should().StartWith(TestDockerResources.Prefix);
        networks.Should().Equal([runName], "the label filter finds the fixture's network by the run's prefix");
        containers.Should().BeEquivalentTo([runName + "-postgres", runName + "-asterisk", runName + "-toxiproxy"],
            "the label filter finds every container the fixture started");
        if (TestDockerResources.Range is { } range)
        {
            subnets.Should().ContainSingle()
                .Which.Should().Match(s => DockerIsolationRangeTests.IsSlotOf(range, s),
                    $"with {TestDockerResources.SubnetVariable} set, the network takes a /24 inside {range.Text}");
        }
    }
}

/// <summary>
/// The helper's slot walk against the real daemon: a network lands on a <c>/24</c> of its range, skips a slot another
/// network holds, fails naming the variable when every slot is held, and a malformed setting creates nothing. Each
/// test takes a range of its own in <c>10.214.0.0/16</c>, so it neither depends on nor disturbs the run's range.
/// </summary>
[Trait("Category", "Functional")]
public sealed class DockerIsolationRangeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task CreateNetworkAsync_ShouldPlaceTheNetworkOnASlashTwentyFourInsideTheRange_WhenARangeIsGiven()
    {
        var range = RandomRange(22);
        var name = TestDockerResources.NewRunName("range");

        await using var network = await TestDockerResources.CreateNetworkAsync(name, range,
            cancellationToken: TestContext.Current.CancellationToken);
        var subnets = await DockerCli.SubnetsAsync(name);
        output.WriteLine($"{name} in {range.Text}: [{string.Join(", ", subnets)}]");

        subnets.Should().ContainSingle().Which.Should().Match(s => IsSlotOf(range, s), $"the network takes a /24 of {range.Text}");
    }

    [Fact]
    public async Task CreateNetworkAsync_ShouldTakeTheNextSlot_WhenAnotherNetworkHoldsTheFirst()
    {
        var range = RandomRange(23);
        var ct = TestContext.Current.CancellationToken;
        var blockerName = TestDockerResources.NewRunName("blocker");
        await using var blocker = await TestDockerResources.CreateNetworkAsync(blockerName,
            TestDockerResources.ParseRange(range.Slot(0)), cancellationToken: ct);

        var name = TestDockerResources.NewRunName("skip");
        await using var network = await TestDockerResources.CreateNetworkAsync(name, range, startSlot: 0, cancellationToken: ct);

        var subnets = await DockerCli.SubnetsAsync(name);
        var blockerSubnets = await DockerCli.SubnetsAsync(blockerName);
        output.WriteLine($"{range.Text}: blocker {blockerName} [{string.Join(", ", blockerSubnets)}], {name} [{string.Join(", ", subnets)}]");

        subnets.Should().Equal([range.Slot(1)], "the walk started on the held slot and moved to the next one");
        blockerSubnets.Should().Equal([range.Slot(0)], "the network already holding the slot is untouched");
    }

    [Fact]
    public async Task CreateNetworkAsync_ShouldFailNamingTheVariableAndLeaveNoNetwork_WhenEverySlotIsHeld()
    {
        var range = RandomRange(24);
        var ct = TestContext.Current.CancellationToken;
        await using var blocker = await TestDockerResources.CreateNetworkAsync(TestDockerResources.NewRunName("blocker"),
            range, cancellationToken: ct);
        var name = TestDockerResources.NewRunName("full");

        var create = async () => await TestDockerResources.CreateNetworkAsync(name, range, cancellationToken: ct);

        (await create.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain(TestDockerResources.SubnetVariable).And.Contain(range.Text);
        (await DockerCli.NetworksAsync(name)).Should().BeEmpty("a refused create leaves no network of the run");
    }

    /// <summary>
    /// Runs the shared-fixture test in a child process whose setting is malformed: it fails naming the variable and
    /// the value, and the Docker host holds nothing of that child's run. The setting is read once per process, so a
    /// child is the only way to see a fixture start with it.
    /// </summary>
    [Theory]
    [InlineData(TestDockerResources.PrefixVariable, "my run-")]
    [InlineData(TestDockerResources.SubnetVariable, "10.214.0.0/26")]
    public async Task Fixture_ShouldFailNamingTheVariableAndCreateNothing_WhenASettingIsMalformed(string variable, string value)
    {
        // A prefix of its own, so whatever the child created would be found by name; the malformed prefix replaces it.
        var childPrefix = "isolation-probe-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)) + "-";
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [TestDockerResources.PrefixVariable] = childPrefix,
            [TestDockerResources.SubnetVariable] = null,
            [variable] = value,
        };

        var (exitCode, childOutput) = await RunSharedFixtureTestAsync(environment, TestContext.Current.CancellationToken);
        output.WriteLine($"child exit {exitCode}; output:\n{childOutput}");

        exitCode.Should().NotBe(0, "the fixture cannot start with a malformed setting");
        childOutput.Should().Contain($"{variable} is '{value}'", "the failure names the variable and its value");
        (await DockerCli.NetworksAsync(childPrefix)).Should().BeEmpty("nothing is created before the setting is validated");
        (await DockerCli.ContainersAsync(childPrefix)).Should().BeEmpty("nothing is created before the setting is validated");
        (await DockerCli.NetworksAsync("", TestDockerResources.PrefixLabel + "=" + value)).Should().BeEmpty();
    }

    [Fact]
    public async Task Dispose_ShouldLeaveNoNetworkOrContainerOfTheRun_WhenASharedFixtureIsDisposed()
    {
        var stack = new IntegrationFixture();
        try
        {
            await stack.InitializeAsync();
            (await DockerCli.NetworksAsync(stack.RunName)).Should().Equal([stack.RunName]);
            (await DockerCli.ContainersAsync(stack.RunName)).Should().HaveCount(2, "Postgres and Asterisk run under the run's name");
        }
        finally
        {
            await stack.DisposeAsync();
        }

        var networks = await DockerCli.NetworksAsync(stack.RunName);
        var containers = await DockerCli.ContainersAsync(stack.RunName);
        output.WriteLine($"{stack.RunName} after disposal: {networks.Count} networks, {containers.Count} containers");
        networks.Should().BeEmpty();
        containers.Should().BeEmpty();
    }

    /// <summary>Whether <paramref name="subnet"/> is one of <paramref name="range"/>'s <c>/24</c> slots.</summary>
    internal static bool IsSlotOf(TestDockerResources.AddressRange range, string subnet) =>
        Enumerable.Range(0, range.SlotCount).Any(i => string.Equals(range.Slot(i), subnet, StringComparison.Ordinal));

    /// <summary>A random range of <paramref name="prefixLength"/> (16 to 24) inside <c>10.214.0.0/16</c>.</summary>
    private static TestDockerResources.AddressRange RandomRange(int prefixLength)
    {
        var size = 1 << (24 - prefixLength);
        var third = RandomNumberGenerator.GetInt32(256 / size) * size;
        return TestDockerResources.ParseRange($"10.214.{third}.0/{prefixLength}")!.Value;
    }

    private static async Task<(int ExitCode, string Output)> RunSharedFixtureTestAsync(
        IReadOnlyDictionary<string, string?> environment, CancellationToken cancellationToken)
    {
        var method = typeof(DockerIsolationSharedFixtureTests).FullName + "."
            + nameof(DockerIsolationSharedFixtureTests.SharedFixture_ShouldBeListedByThePrefixLabel_WhenItsNetworkAndContainersAreQueried);
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { Path.Join(AppContext.BaseDirectory, typeof(DockerIsolationRangeTests).Assembly.GetName().Name + ".dll"), "-noColor", "-method", method })
            start.ArgumentList.Add(arg);
        foreach (var (key, val) in environment)
        {
            if (val is null)
                start.Environment.Remove(key);
            else
                start.Environment[key] = val;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(bound.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var text = new StringBuilder().Append(await stdout).Append(await stderr).ToString();
        return (process.ExitCode, text);
    }
}
