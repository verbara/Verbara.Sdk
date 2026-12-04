namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// The two shared tree sources every whole-tree guard reads through (<see cref="SrcTreeSource"/>,
/// <see cref="TestTreeSource"/>) skip a file git ignores and still read the same file once it is tracked. These are
/// their own negative and positive controls: the scanner tests exercise their own walks, not these two.
/// </summary>
public sealed class TreeSourceTests
{
    [Fact]
    public void EnumerateSrcSources_ShouldSkipASource_WhenGitIgnoresIt()
    {
        using var tree = new Tree();
        tree.Write(".gitignore", "probes/\n");
        tree.Write("src/Pkg/Kept.cs");
        tree.Write("src/probes/x/Probe.cs");

        SrcTreeSource.EnumerateSrcSources(tree.Path("src")).Select(tree.Relative).Should().Equal("src/Pkg/Kept.cs");
    }

    [Fact]
    public void EnumerateSrcSources_ShouldReadASource_WhenItIsTrackedUnderAnIgnoredPath()
    {
        using var tree = new Tree();
        tree.Write(".gitignore", "probes/\n");
        tree.Write("src/probes/x/Probe.cs");
        GitTreeFiles.ForceAdd(tree.Root, "src/probes/x/Probe.cs");

        SrcTreeSource.EnumerateSrcSources(tree.Path("src")).Select(tree.Relative).Should().Equal("src/probes/x/Probe.cs");
    }

    [Fact]
    public void EnumerateSrcProjects_ShouldSkipAProject_WhenGitIgnoresIt()
    {
        using var tree = new Tree();
        tree.Write(".gitignore", "probes/\n");
        tree.Write("src/Pkg/Pkg.csproj");
        tree.Write("src/probes/x/Probe.csproj");

        SrcTreeSource.EnumerateSrcProjects(tree.Path("src")).Select(tree.Relative).Should().Equal("src/Pkg/Pkg.csproj");
    }

    [Fact]
    public void EnumerateTestSources_ShouldSkipASource_WhenGitIgnoresIt()
    {
        using var tree = new Tree();
        tree.Write(".gitignore", "probes/\n");
        tree.Write("Tests/Pkg.Tests/KeptTests.cs");
        tree.Write("Tests/probes/x/ProbeTests.cs");

        TestTreeSource.EnumerateTestSources(tree.Path("Tests")).Select(tree.Relative).Should()
            .Equal("Tests/Pkg.Tests/KeptTests.cs");
    }

    [Fact]
    public void EnumerateTestSources_ShouldReadASource_WhenItIsTrackedUnderAnIgnoredPath()
    {
        using var tree = new Tree();
        tree.Write(".gitignore", "probes/\n");
        tree.Write("Tests/probes/x/ProbeTests.cs");
        GitTreeFiles.ForceAdd(tree.Root, "Tests/probes/x/ProbeTests.cs");

        TestTreeSource.EnumerateTestSources(tree.Path("Tests")).Select(tree.Relative).Should()
            .Equal("Tests/probes/x/ProbeTests.cs");
    }

    private sealed class Tree : IDisposable
    {
        public Tree() => GitTreeFiles.InitRepository(Root);

        public string Root { get; } = Directory.CreateTempSubdirectory("tree-source-").FullName;

        public string Path(string relative) => System.IO.Path.Join(Root, relative);

        public void Write(string relative, string text = "x\n")
        {
            var file = Path(relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }

        public string Relative(string file) =>
            System.IO.Path.GetRelativePath(Root, file).Replace(System.IO.Path.DirectorySeparatorChar, '/');

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
