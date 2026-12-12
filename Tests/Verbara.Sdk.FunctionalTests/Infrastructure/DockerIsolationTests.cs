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
/// test takes a random range of its own in <c>10.214.0.0/16</c> that does not overlap the run's configured range. Another
/// run on the machine may hold a slot of it at the same moment, so a test whose setup finds a slot held starts over on
/// a fresh range instead of failing before it reaches the code under test.
/// </summary>
[Trait("Category", "Functional")]
public sealed class DockerIsolationRangeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task CreateNetworkAsync_ShouldPlaceTheNetworkOnASlashTwentyFourInsideTheRange_WhenARangeIsGiven()
    {
        var name = TestDockerResources.NewRunName("range");

        var (range, network) = await OnAFreeRangeAsync(22, async range =>
            (range, await TestDockerResources.CreateNetworkAsync(name, range, cancellationToken: TestContext.Current.CancellationToken)));
        await using var _ = network;
        var subnets = await DockerCli.SubnetsAsync(name);
        output.WriteLine($"{name} in {range.Text}: [{string.Join(", ", subnets)}]");

        subnets.Should().ContainSingle().Which.Should().Match(s => IsSlotOf(range, s), $"the network takes a /24 of {range.Text}");
    }

    [Fact]
    public async Task CreateNetworkAsync_ShouldTakeTheNextSlot_WhenAnotherNetworkHoldsTheFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var blockerName = TestDockerResources.NewRunName("blocker");
        var name = TestDockerResources.NewRunName("skip");

        // The range has two slots: the blocker takes slot 0, so the walk from slot 0 has only slot 1 to land on. When
        // another run holds either slot, setup starts over on a fresh range.
        var (range, blocker, network) = await OnAFreeRangeAsync(23, async range =>
        {
            var held = await TestDockerResources.CreateNetworkAsync(blockerName,
                TestDockerResources.ParseRange(range.Slot(0)), cancellationToken: ct);
            try
            {
                return (range, held, await TestDockerResources.CreateNetworkAsync(name, range, startSlot: 0, cancellationToken: ct));
            }
            catch
            {
                await held.DisposeAsync();
                throw;
            }
        });
        await using var _ = blocker;
        await using var __ = network;

        var subnets = await DockerCli.SubnetsAsync(name);
        var blockerSubnets = await DockerCli.SubnetsAsync(blockerName);
        output.WriteLine($"{range.Text}: blocker {blockerName} [{string.Join(", ", blockerSubnets)}], {name} [{string.Join(", ", subnets)}]");

        subnets.Should().Equal([range.Slot(1)], "the walk started on the held slot and moved to the next one");
        blockerSubnets.Should().Equal([range.Slot(0)], "the network already holding the slot is untouched");
    }

    [Fact]
    public async Task CreateNetworkAsync_ShouldFailNamingTheVariableAndLeaveNoNetwork_WhenEverySlotIsHeld()
    {
        var ct = TestContext.Current.CancellationToken;
        var blockerName = TestDockerResources.NewRunName("blocker");
        var (range, blocker) = await OnAFreeRangeAsync(24, async range =>
            (range, await TestDockerResources.CreateNetworkAsync(blockerName, range, cancellationToken: ct)));
        await using var _ = blocker;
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
        // A prefix of its own, so whatever a child with a malformed range created would be found by name. In the prefix
        // row the malformed value replaces it.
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

        // The fixture reads the setting for its run name, in its constructor; InitializeAsync, which creates the network
        // and the containers, never runs. This holds whatever prefix a lenient reading would have fallen back to, so it
        // is the check that sees a malformed prefix: no lookup by name can, since the prefix is the value refused.
        childOutput.Should().Contain(typeof(FunctionalFixture).FullName + "..ctor",
            "the setting fails the fixture's constructor, before InitializeAsync creates anything");
        if (variable == TestDockerResources.SubnetVariable)
        {
            // The child's prefix is valid here, so whatever it created would carry it.
            (await DockerCli.NetworksAsync(childPrefix)).Should().BeEmpty("nothing is created before the setting is validated");
            (await DockerCli.ContainersAsync(childPrefix)).Should().BeEmpty("nothing is created before the setting is validated");
        }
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

    /// <summary>
    /// Runs <paramref name="setup"/> on a random range of <paramref name="prefixLength"/> and returns what it returns.
    /// When the walk finds every slot of the range held, which another run on the machine can cause, it starts over on a
    /// fresh range; the last attempt's failure propagates.
    /// </summary>
    private async Task<T> OnAFreeRangeAsync<T>(int prefixLength, Func<TestDockerResources.AddressRange, Task<T>> setup)
    {
        const int attempts = 8;
        for (var attempt = 1; ; attempt++)
        {
            var range = RandomRange(prefixLength);
            try
            {
                return await setup(range);
            }
            catch (InvalidOperationException e) when (attempt < attempts && e.Message.Contains(TestDockerResources.SubnetVariable, StringComparison.Ordinal))
            {
                output.WriteLine($"attempt {attempt}: a slot of {range.Text} is held elsewhere, trying a fresh range ({e.Message})");
            }
        }
    }

    /// <summary>
    /// A random range of <paramref name="prefixLength"/> (16 to 24) inside <c>10.214.0.0/16</c>, outside the run's
    /// configured range so the probe and the run's own networks never meet.
    /// </summary>
    private static TestDockerResources.AddressRange RandomRange(int prefixLength)
    {
        var size = 1 << (24 - prefixLength);
        for (var draw = 0; draw < 256; draw++)
        {
            var third = RandomNumberGenerator.GetInt32(256 / size) * size;
            var candidate = TestDockerResources.ParseRange($"10.214.{third}.0/{prefixLength}")!.Value;
            if (TestDockerResources.Range is not { } run || !Overlap(run, candidate))
                return candidate;
        }

        throw new InvalidOperationException(
            $"{TestDockerResources.SubnetVariable} is '{TestDockerResources.Range?.Text}', which leaves no /{prefixLength} " +
            "of 10.214.0.0/16 for these tests: give the run a range outside it.");
    }

    /// <summary>Whether two ranges share an address: both lie in the shorter one's block.</summary>
    private static bool Overlap(TestDockerResources.AddressRange a, TestDockerResources.AddressRange b)
    {
        var shorter = Math.Min(a.PrefixLength, b.PrefixLength);
        var mask = shorter == 0 ? 0u : uint.MaxValue << (32 - shorter);
        return (a.Network & mask) == (b.Network & mask);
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
