namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// The AOT canary's clean publish stands for the whole package family only if the AOT compiler analyses every
/// package: this guard fails when a shipped runtime package under <c>src/</c> is not both referenced and rooted by
/// <c>tools/AotCanary/AotCanary.csproj</c>. A reference alone is not enough: before the canary rooted its
/// references, 11 of the 28 runtime packages were referenced but had no method compiled, so a trim or AOT hazard in
/// them could never surface there.
/// </summary>
public sealed class AotCanaryCoverageGuardTests
{
    // Conservative floor, below the 28 runtime packages under src/ when this guard landed: a locator that found no
    // project would otherwise pass having compared nothing.
    private const int MinimumShippedPackages = 20;

    [Fact]
    public void Canary_ShouldReferenceAndRootEveryShippedPackage_WhenReadingTheCanaryProject()
    {
        var shipped = AotCanaryCoverageScanner.ShippedRuntimePackages(SrcTreeSource.EnumerateSrcProjects());
        var rooted = AotCanaryCoverageScanner.RootedReferences(File.ReadAllText(CanaryProjectPath()));

        var missing = shipped.Except(rooted, StringComparer.Ordinal).ToList();

        missing.Should().BeEmpty(
            $"every shipped runtime package must be a ProjectReference of {AotCanaryCoverageScanner.CanaryProject} " +
            $"and rooted there (TrimmerRootAssembly Include=\"{AotCanaryCoverageScanner.RootEveryReference}\"), or " +
            "the AOT compiler never analyses it and the canary's clean publish says nothing about it. Missing: " +
            string.Join(", ", missing));
    }

    [Fact]
    public void Scanner_ShouldFindTheRuntimePackagesAndLeaveOutTheGenerator_WhenWalkingSrc()
    {
        var shipped = AotCanaryCoverageScanner.ShippedRuntimePackages(SrcTreeSource.EnumerateSrcProjects());

        shipped.Count.Should().BeGreaterThan(MinimumShippedPackages, "the src/ walk must see the package family");
        shipped.Should().Contain(["Verbara.Sdk", "Verbara.Sdk.Ami", "Verbara.Sdk.VoiceAi.Testing"]);
        shipped.Should().NotContain(
            "Verbara.Sdk.Ami.SourceGenerators",
            "the generator runs inside the compiler and never reaches an application's image");
    }

    [Fact]
    public void RootedReferences_ShouldRootEveryReference_WhenTheTransformRootsThem()
    {
        const string xml = """
            <Project>
              <ItemGroup>
                <ProjectReference Include="..\..\src\A\A.csproj" />
                <ProjectReference Include="..\..\src\B\B.csproj" />
              </ItemGroup>
              <ItemGroup>
                <TrimmerRootAssembly Include="@(ProjectReference->'%(Filename)')" />
              </ItemGroup>
            </Project>
            """;

        AotCanaryCoverageScanner.RootedReferences(xml).Should().Equal("A", "B");
    }

    [Fact]
    public void RootedReferences_ShouldLeaveOutAReference_WhenNothingRootsIt()
    {
        const string xml = """
            <Project>
              <ItemGroup>
                <ProjectReference Include="..\..\src\A\A.csproj" />
                <ProjectReference Include="..\..\src\B\B.csproj" />
                <TrimmerRootAssembly Include="A" />
              </ItemGroup>
            </Project>
            """;

        AotCanaryCoverageScanner.RootedReferences(xml).Should().Equal("A");
    }

    [Fact]
    public void RootedReferences_ShouldLeaveOutARootedName_WhenItIsNotReferenced()
    {
        // A root alone names an assembly the publish never receives, so it analyses nothing.
        const string xml = """
            <Project>
              <ItemGroup>
                <ProjectReference Include="..\..\src\A\A.csproj" />
                <TrimmerRootAssembly Include="A;B" />
              </ItemGroup>
            </Project>
            """;

        AotCanaryCoverageScanner.RootedReferences(xml).Should().Equal("A");
    }

    [Fact]
    public void RootedReferences_ShouldLeaveOutAReference_WhenItsRootIsUnderACondition()
    {
        // Condition="false" switches the root off; the reader cannot evaluate conditions, so any condition fails closed.
        const string xml = """
            <Project>
              <ItemGroup>
                <ProjectReference Include="..\..\src\A\A.csproj" />
                <ProjectReference Include="..\..\src\B\B.csproj" />
                <TrimmerRootAssembly Condition="false" Include="@(ProjectReference->'%(Filename)')" />
              </ItemGroup>
              <ItemGroup Condition="'$(Configuration)' == 'Debug'">
                <TrimmerRootAssembly Include="B" />
              </ItemGroup>
            </Project>
            """;

        AotCanaryCoverageScanner.RootedReferences(xml).Should().BeEmpty();
    }

    [Fact]
    public void DeclaresNotAotCompatible_ShouldReadTheProperty_WhenSetEitherWay()
    {
        AotCanaryCoverageScanner.DeclaresNotAotCompatible(
            "<Project><PropertyGroup><IsAotCompatible>false</IsAotCompatible></PropertyGroup></Project>").Should().BeTrue();
        AotCanaryCoverageScanner.DeclaresNotAotCompatible(
            "<Project><PropertyGroup><IsAotCompatible>true</IsAotCompatible></PropertyGroup></Project>").Should().BeFalse();
        AotCanaryCoverageScanner.DeclaresNotAotCompatible("<Project />").Should().BeFalse();
    }

    private static string CanaryProjectPath() =>
        Path.Join(Path.GetDirectoryName(SrcTreeSource.SrcRoot())!, AotCanaryCoverageScanner.CanaryProject);
}
