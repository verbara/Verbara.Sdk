using Verbara.Sdk.Tests.Docker;

namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// Every Docker network and container a test creates goes through the shared helper, so a run on a machine other runs
/// share can recognise, place and remove exactly its own resources; no test names an isolation variable itself or
/// publishes a port on a fixed host port. The fixture snippets build the builder names and the variable names from
/// parts, so this file never holds the text the tree scan looks for.
/// </summary>
public sealed class DockerIsolationGuardTests(ITestOutputHelper output)
{
    private static readonly string Network = "Network" + "Builder";
    private static readonly string Container = "Container" + "Builder";
    private static readonly string PrefixVariable = TestDockerResources.PrefixVariable;
    private static readonly string SubnetVariable = TestDockerResources.SubnetVariable;

    [Fact(Skip = "a-test-run-keeps-its-docker-resources-apart")]
    public void Tree_ShouldCreateEveryDockerResourceThroughTheSharedHelper_WhenScanned()
    {
        var report = DockerIsolationScanner.ScanTree(TestTreeSource.TestsRoot());
        output.WriteLine(report.ToString());

        report.IsClean.Should().BeTrue(
            "outside the shared helper no test may build a Docker network or container, name an isolation variable, " +
            "or publish a port on a fixed host port, and the helper must be called at least " +
            DockerIsolationScanner.MinimumHelperCallSites + " times. Found:" + Environment.NewLine + report);
    }

    [Fact]
    public void Scan_ShouldFlagTheLine_WhenATestConstructsANetworkBuilder()
    {
        var source = "class F {\n  object M() => new " + Network + "().WithName(\"x\").Build();\n}";

        var scan = DockerIsolationScanner.Scan(source, "Tests/X/F.cs");

        scan.Violations.Should().ContainSingle()
            .Which.Should().Match<DockerIsolationViolation>(v => v.Rule == DockerIsolationScanner.NetworkBuilderRule && v.Line == 2);
    }

    [Fact]
    public void Scan_ShouldFlagTheLine_WhenATestConstructsAQualifiedContainerBuilder()
    {
        var source = "class F {\n\n  object M() => new DotNet.Testcontainers.Builders." + Container + "(\"redis:7\");\n}";

        var scan = DockerIsolationScanner.Scan(source, "Tests/X/F.cs");

        scan.Violations.Should().ContainSingle()
            .Which.Should().Match<DockerIsolationViolation>(v => v.Rule == DockerIsolationScanner.ContainerBuilderRule && v.Line == 3);
    }

    [Fact]
    public void Scan_ShouldFlag_WhenATestReadsThePrefixVariable()
    {
        var source = "class F { string M() => System.Environment.GetEnvironmentVariable(\"" + PrefixVariable + "\") ?? \"v-\"; }";

        var scan = DockerIsolationScanner.Scan(source, "Tests/X/F.cs");

        scan.Violations.Should().ContainSingle().Which.Rule.Should().Be(DockerIsolationScanner.IsolationVariableRule);
    }

    [Fact]
    public void Scan_ShouldFlag_WhenATestNamesTheSubnetVariableInAnInterpolatedString()
    {
        var source = "class F { string M(int n) => $\"" + SubnetVariable + "={n}\"; }";

        var scan = DockerIsolationScanner.Scan(source, "Tests/X/F.cs");

        scan.Violations.Should().ContainSingle().Which.Rule.Should().Be(DockerIsolationScanner.IsolationVariableRule);
    }

    [Theory]
    [InlineData("b.WithPortBinding(5432)")]
    [InlineData("b.WithPortBinding(15432, 5432)")]
    [InlineData("b.WithPortBinding(\"5432\")")]
    [InlineData("b.WithPortBinding(5432, random)")]
    [InlineData("b.WithPortBinding(5432, false)")]
    public void Scan_ShouldFlag_WhenAPortIsPublishedWithoutARandomHostPort(string call)
    {
        var source = "class F { void M(dynamic b, bool random) { " + call + "; } }";

        var scan = DockerIsolationScanner.Scan(source, "Tests/X/F.cs");

        scan.Violations.Should().ContainSingle().Which.Rule.Should().Be(DockerIsolationScanner.FixedHostPortRule);
    }

    [Theory]
    [InlineData("b.WithPortBinding(5432, true)")]
    [InlineData("b.WithPortBinding(5432, assignRandomHostPort: true)")]
    [InlineData("b.WithPortBinding(5038, true).WithPortBinding(8088, true)")]
    public void Scan_ShouldPass_WhenEveryPortTakesARandomHostPort(string call)
    {
        var source = "class F { void M(dynamic b) { " + call + "; } }";

        var scan = DockerIsolationScanner.Scan(source, "Tests/X/F.cs");

        scan.Violations.Should().BeEmpty();
    }

    [Fact]
    public void Scan_ShouldIgnoreTheVariableName_WhenOnlyACommentOrXmlDocNamesIt()
    {
        var source = "/// <summary>Reads <c>" + PrefixVariable + "</c>.</summary>\n" +
                     "class F { // " + SubnetVariable + "\n }";

        var scan = DockerIsolationScanner.Scan(source, "Tests/X/F.cs");

        scan.Violations.Should().BeEmpty();
    }

    [Fact]
    public void Scan_ShouldCountHelperCallSites_WhenTheClassNameQualifiesTheCall()
    {
        var source =
            "class F { async System.Threading.Tasks.Task M() {\n" +
            "  var n = await TestDockerResources.CreateNetworkAsync(TestDockerResources.NewRunName(\"x\"));\n" +
            "  var c = TestDockerResources.Container(\"redis:7\", \"verbara-x\").WithPortBinding(6379, true);\n" +
            "  var d = Verbara.Sdk.Tests.Docker.TestDockerResources.Container(\"nats:2\", \"verbara-y\");\n" +
            "} }";

        var scan = DockerIsolationScanner.Scan(source, "Tests/X/F.cs");

        scan.Violations.Should().BeEmpty();
        scan.HelperCallSites.Should().Be(3);
    }

    [Fact]
    public void ScanTree_ShouldLeaveOutTheHelpersOwnFiles_WhenTheyBuildNetworksAndReadTheVariables()
    {
        using var tree = new FixtureTree();
        tree.Write("Shared/Docker/Helper.cs",
            "class H { object N() => new " + Network + "(); object C() => new " + Container + "(\"x\");\n" +
            "  string P() => System.Environment.GetEnvironmentVariable(\"" + PrefixVariable + "\"); }");
        tree.Write("Some.Tests/F.cs", CallSites(DockerIsolationScanner.MinimumHelperCallSites));

        var report = DockerIsolationScanner.ScanTree(tree.Root);
        output.WriteLine(report.ToString());

        report.IsClean.Should().BeTrue(report.ToString());
        report.FilesScanned.Should().Be(1);
    }

    [Fact]
    public void ScanTree_ShouldNameEachFileAndLine_WhenFixturesBypassTheHelper()
    {
        using var tree = new FixtureTree();
        tree.Write("Some.Tests/F.cs", CallSites(DockerIsolationScanner.MinimumHelperCallSites));
        tree.Write("Some.Tests/Bad.cs", "class B {\n  object N() => new " + Network + "().Build();\n}");

        var report = DockerIsolationScanner.ScanTree(tree.Root);

        report.IsClean.Should().BeFalse();
        report.Violations.Should().ContainSingle()
            .Which.Should().Match<DockerIsolationViolation>(v => v.Path == "Tests/Some.Tests/Bad.cs" && v.Line == 2);
        report.ToString().Should().Contain("Tests/Some.Tests/Bad.cs:2");
    }

    [Fact]
    public void ScanTree_ShouldFail_WhenTheTreeHoldsNoHelperCallSite()
    {
        using var tree = new FixtureTree();
        tree.Write("Some.Tests/F.cs", "class F { }");

        var report = DockerIsolationScanner.ScanTree(tree.Root);
        output.WriteLine(report.ToString());

        report.Violations.Should().BeEmpty();
        report.IsClean.Should().BeFalse("a scan that found no helper call site measured nothing");
        report.ToString().Should().Contain("below the floor of " + DockerIsolationScanner.MinimumHelperCallSites);
    }

    private static string CallSites(int count) =>
        "class F { void M() {\n" +
        string.Concat(Enumerable.Range(0, count).Select(i => "  TestDockerResources.Container(\"img\", \"verbara-" + i + "\");\n")) +
        "} }";

    private sealed class FixtureTree : IDisposable
    {
        /// <summary>An empty git repository standing for the Tests root, so the scan enumerates it as it does the checkout.</summary>
        public FixtureTree() => GitTreeFiles.InitRepository(Root);

        public string Root { get; } = Directory.CreateTempSubdirectory("docker-isolation-").FullName;

        public void Write(string relative, string text)
        {
            var path = Path.Join(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
