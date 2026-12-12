using System.Diagnostics;
using System.Net;
using System.Text;
using Verbara.Sdk.Tests.Docker;

namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// The pure half of the shared Docker resource helper every Docker-backed fixture goes through: the run prefix and its
/// validation, the run-name shape, the address range and its <c>/24</c> slots, the classifier that tells the daemon's
/// overlap refusal from any other error, and the slot walk that lets the daemon arbitrate. The Docker-backed half
/// (labels on real networks and containers, a slot held by another network) is tested in the functional suite.
/// </summary>
public sealed class TestDockerResourcesTests
{
    // The bodies Docker Engine 29.10.2 (API 1.57) returned over its socket for an overlapping subnet and for an
    // exhausted default pool, verbatim.
    private const string OverlapBody =
        "{\"message\":\"invalid pool request: Pool overlaps with other one on this address space\"}";

    private const string PoolExhaustedBody = "{\"message\":\"all predefined address pools have been fully subnetted\"}";

    [Fact]
    public void ParsePrefix_ShouldReturnDefault_WhenVariableUnset()
    {
        TestDockerResources.ParsePrefix(null).Should().Be("verbara-");
    }

    [Theory]
    [InlineData("agent7-")]
    [InlineData("a")]
    [InlineData("Lane_2.x-")]
    public void ParsePrefix_ShouldReturnValue_WhenValueIsAValidDockerNamePrefix(string value)
    {
        TestDockerResources.ParsePrefix(value).Should().Be(value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("my run-")]
    [InlineData("-agent-")]
    [InlineData("agent/7-")]
    public void ParsePrefix_ShouldThrowNamingVariableAndValue_WhenValueIsNotADockerNamePrefix(string value)
    {
        var act = () => TestDockerResources.ParsePrefix(value);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(TestDockerResources.PrefixVariable).And.Contain("'" + value + "'");
    }

    [Fact]
    public void NewRunName_ShouldBePrefixPurposeAndEightHex_WhenCalled()
    {
        var name = TestDockerResources.NewRunName("agent7-", "functional");

        name.Should().MatchRegex("^agent7-functional-[0-9a-f]{8}$");
    }

    [Fact]
    public void NewRunName_ShouldDiffer_WhenCalledTwiceWithTheSamePrefixAndPurpose()
    {
        var names = Enumerable.Range(0, 64).Select(_ => TestDockerResources.NewRunName("verbara-", "multi")).ToList();

        names.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("-lead")]
    public void NewRunName_ShouldThrow_WhenPurposeIsNotADockerNamePart(string purpose)
    {
        var act = () => TestDockerResources.NewRunName("verbara-", purpose);

        act.Should().Throw<ArgumentException>();
    }

    /// <summary>
    /// The child process's target in <see cref="NewRunName_ShouldThrowNamingTheVariable_WhenEitherSettingIsMalformed"/>:
    /// a run name for the run's prefix. With both variables unset or valid it passes.
    /// </summary>
    [Fact]
    public void NewRunName_ShouldStartWithTheRunPrefix_WhenBothSettingsAreValid()
    {
        TestDockerResources.NewRunName("probe").Should().StartWith(TestDockerResources.Prefix);
    }

    /// <summary>
    /// Every fixture asks for its run name before it creates anything, including the package fixtures that create no
    /// network, so a malformed setting of either variable fails there. The settings are read once per process, so a
    /// child process runs <see cref="NewRunName_ShouldStartWithTheRunPrefix_WhenBothSettingsAreValid"/> with the value.
    /// </summary>
    [Theory]
    [InlineData(TestDockerResources.PrefixVariable, "my run-")]
    [InlineData(TestDockerResources.SubnetVariable, "10.213.0.0/26")]
    public async Task NewRunName_ShouldThrowNamingTheVariable_WhenEitherSettingIsMalformed(string variable, string value)
    {
        var method = typeof(TestDockerResourcesTests).FullName + "."
            + nameof(NewRunName_ShouldStartWithTheRunPrefix_WhenBothSettingsAreValid);
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Path.Join(AppContext.BaseDirectory, typeof(TestDockerResourcesTests).Assembly.GetName().Name + ".dll"));
        start.ArgumentList.Add("-noColor");
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add(method);
        start.Environment.Remove(TestDockerResources.PrefixVariable);
        start.Environment.Remove(TestDockerResources.SubnetVariable);
        start.Environment[variable] = value;

        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start");
        var ct = TestContext.Current.CancellationToken;
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(bound.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var output = new StringBuilder().Append(await stdout).Append(await stderr).ToString();
        process.ExitCode.Should().NotBe(0, $"a run name cannot be made with {variable} malformed; output:\n{output}");
        output.Should().Contain($"{variable} is '{value}'", "the failure names the variable and its value");
    }

    [Fact]
    public void ParseRange_ShouldReturnNull_WhenVariableUnset()
    {
        TestDockerResources.ParseRange(null).Should().BeNull();
    }

    [Theory]
    [InlineData("10.213.0.0/16", 256, "10.213.0.0/24", "10.213.255.0/24")]
    [InlineData("10.213.16.0/20", 16, "10.213.16.0/24", "10.213.31.0/24")]
    [InlineData("10.213.7.0/24", 1, "10.213.7.0/24", "10.213.7.0/24")]
    public void ParseRange_ShouldEnumerateItsSlash24Slots_WhenValueIsAnIpv4CidrOf24OrShorter(
        string value, int slots, string first, string last)
    {
        var range = TestDockerResources.ParseRange(value);

        range.Should().NotBeNull();
        range!.Value.SlotCount.Should().Be(slots);
        range.Value.Slot(0).Should().Be(first);
        range.Value.Slot(slots - 1).Should().Be(last);
        range.Value.Text.Should().Be(value);
    }

    [Theory]
    [InlineData("10.213.0.0/25")]
    [InlineData("10.213.0.0/26")]
    [InlineData("fd00:213::/64")]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("10.213.0.0")]
    [InlineData("10.213.0.0/")]
    [InlineData("10.213.0.0/x")]
    [InlineData("10.213.0.0/33")]
    [InlineData("10.213.0.5/16")]
    [InlineData("300.1.0.0/16")]
    [InlineData("10.0/8")]
    [InlineData("10.0.0.0/-1")]
    [InlineData("10.0.0.0/+16")]
    public void ParseRange_ShouldThrowNamingVariableAndValue_WhenValueIsNotAnIpv4CidrOf24OrShorter(string value)
    {
        var act = () => TestDockerResources.ParseRange(value);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(TestDockerResources.SubnetVariable).And.Contain("'" + value + "'");
    }

    [Fact]
    public void SlotsFrom_ShouldVisitEverySlotOnceWrappingAround_WhenStartIsInsideTheRange()
    {
        var range = TestDockerResources.ParseRange("10.213.0.0/22")!.Value;

        range.SlotsFrom(2).Should().Equal("10.213.2.0/24", "10.213.3.0/24", "10.213.0.0/24", "10.213.1.0/24");
    }

    [Fact]
    public void SlotsFrom_ShouldReduceStartModuloSlotCount_WhenStartIsPastTheRange()
    {
        var range = TestDockerResources.ParseRange("10.213.0.0/22")!.Value;

        range.SlotsFrom(5).First().Should().Be("10.213.1.0/24");
        range.SlotsFrom(-1).First().Should().Be("10.213.3.0/24");
    }

    [Fact]
    public void IsPoolOverlap_ShouldBeTrue_WhenGivenTheDaemonsRecordedOverlapRefusal()
    {
        TestDockerResources.IsPoolOverlap(HttpStatusCode.Forbidden, OverlapBody).Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, PoolExhaustedBody)]
    [InlineData(HttpStatusCode.Conflict, "{\"message\":\"network with name x already exists\"}")]
    [InlineData(HttpStatusCode.InternalServerError, OverlapBody)]
    [InlineData(HttpStatusCode.Forbidden, "{\"message\":\"operation not permitted\"}")]
    [InlineData(HttpStatusCode.Forbidden, null)]
    public void IsPoolOverlap_ShouldBeFalse_WhenTheErrorIsNotTheOverlapRefusal(HttpStatusCode status, string? body)
    {
        TestDockerResources.IsPoolOverlap(status, body).Should().BeFalse();
    }

    [Fact]
    public async Task CreateInRangeAsync_ShouldTakeTheStartSlot_WhenTheDaemonAcceptsIt()
    {
        var range = TestDockerResources.ParseRange("10.213.0.0/22")!.Value;
        var tried = new List<string>();

        var created = await TestDockerResources.CreateInRangeAsync(range, 1, (subnet, _) =>
        {
            tried.Add(subnet);
            return Task.FromResult(subnet);
        }, IsOverlap, CancellationToken.None);

        created.Should().Be("10.213.1.0/24");
        tried.Should().Equal("10.213.1.0/24");
    }

    [Fact]
    public async Task CreateInRangeAsync_ShouldMoveToTheNextSlot_WhenTheDaemonRefusesAnOverlap()
    {
        var range = TestDockerResources.ParseRange("10.213.0.0/22")!.Value;
        var held = new HashSet<string>(StringComparer.Ordinal) { "10.213.3.0/24", "10.213.0.0/24" };
        var tried = new List<string>();

        var created = await TestDockerResources.CreateInRangeAsync(range, 3, (subnet, _) =>
        {
            tried.Add(subnet);
            return held.Contains(subnet) ? throw new OverlapRefusal() : Task.FromResult(subnet);
        }, IsOverlap, CancellationToken.None);

        created.Should().Be("10.213.1.0/24");
        tried.Should().Equal("10.213.3.0/24", "10.213.0.0/24", "10.213.1.0/24");
    }

    [Fact]
    public async Task CreateInRangeAsync_ShouldRethrowWithoutTryingAnotherSlot_WhenTheErrorIsNotAnOverlap()
    {
        var range = TestDockerResources.ParseRange("10.213.0.0/22")!.Value;
        var tried = new List<string>();

        var act = () => TestDockerResources.CreateInRangeAsync<string>(range, 0, (subnet, _) =>
        {
            tried.Add(subnet);
            throw new TimeoutException("daemon did not answer");
        }, IsOverlap, CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
        tried.Should().Equal("10.213.0.0/24");
    }

    [Fact]
    public async Task CreateInRangeAsync_ShouldThrowNamingVariableAndRange_WhenEverySlotIsRefused()
    {
        var range = TestDockerResources.ParseRange("10.213.0.0/22")!.Value;
        var tried = new List<string>();

        var act = () => TestDockerResources.CreateInRangeAsync<string>(range, 2, (subnet, _) =>
        {
            tried.Add(subnet);
            throw new OverlapRefusal();
        }, IsOverlap, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain(TestDockerResources.SubnetVariable).And.Contain("10.213.0.0/22");
        tried.Should().HaveCount(4).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task CreateInRangeAsync_ShouldStopBeforeTheNextSlot_WhenCancelled()
    {
        var range = TestDockerResources.ParseRange("10.213.0.0/22")!.Value;
        using var cts = new CancellationTokenSource();
        var tried = new List<string>();

        var act = () => TestDockerResources.CreateInRangeAsync<string>(range, 0, (subnet, _) =>
        {
            tried.Add(subnet);
            cts.Cancel();
            throw new OverlapRefusal();
        }, IsOverlap, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        tried.Should().Equal("10.213.0.0/24");
    }

    private static bool IsOverlap(Exception e) => e is OverlapRefusal;

    private sealed class OverlapRefusal : Exception
    {
        public OverlapRefusal()
            : base(OverlapBody)
        {
        }
    }
}
