namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// The enumeration every tree-scanning guard reads through lists the files a clean checkout holds plus new files not
/// yet added, never a file the repository ignores unless it is tracked anyway, and refuses a tree git cannot list.
/// </summary>
public sealed class GitTreeFilesTests
{
    [Fact]
    public void Enumerate_ShouldListTrackedAndNewFiles_WhenNoneIsIgnored()
    {
        using var tree = new Tree();
        tree.Write("a/Tracked.cs");
        GitTreeFiles.ForceAdd(tree.Root, "a/Tracked.cs");
        tree.Write("b/New.cs");

        GitTreeFiles.Enumerate(tree.Root).Select(tree.Relative).Should().Equal("a/Tracked.cs", "b/New.cs");
    }

    [Fact]
    public void Enumerate_ShouldSkipAFile_WhenGitIgnoresIt()
    {
        using var tree = new Tree();
        tree.Write(".gitignore", "openspec/\n*.log\n");
        tree.Write("openspec/changes/x/Probe.csproj");
        tree.Write("run.log");
        tree.Write("Kept.csproj");

        GitTreeFiles.Enumerate(tree.Root).Select(tree.Relative).Should().Equal(".gitignore", "Kept.csproj");
    }

    [Fact]
    public void Enumerate_ShouldListAFile_WhenItIsTrackedUnderAnIgnoredPath()
    {
        using var tree = new Tree();
        tree.Write(".gitignore", "openspec/\n");
        tree.Write("openspec/changes/x/Probe.csproj");
        GitTreeFiles.ForceAdd(tree.Root, "openspec/changes/x/Probe.csproj");

        GitTreeFiles.Enumerate(tree.Root).Select(tree.Relative).Should()
            .Equal(".gitignore", "openspec/changes/x/Probe.csproj");
    }

    [Fact]
    public void Enumerate_ShouldListOnlyTheSubdirectory_WhenAskedForOne()
    {
        using var tree = new Tree();
        tree.Write("src/A.cs");
        tree.Write("Tests/B.cs");

        var files = GitTreeFiles.Enumerate(Path.Join(tree.Root, "src"));

        files.Should().Equal(Path.Join(tree.Root, "src", "A.cs"));
    }

    [Fact]
    public void Enumerate_ShouldSkipANestedRepositoryAndADeletedTrackedFile_WhenListing()
    {
        using var tree = new Tree();
        tree.Write("Gone.cs");
        GitTreeFiles.ForceAdd(tree.Root, "Gone.cs");
        File.Delete(Path.Join(tree.Root, "Gone.cs"));
        GitTreeFiles.InitRepository(Path.Join(tree.Root, "vendor", "clone"));
        tree.Write("vendor/clone/Copy.cs");
        tree.Write("Kept.cs");

        GitTreeFiles.Enumerate(tree.Root).Select(tree.Relative).Should().Equal("Kept.cs");
    }

    [Fact]
    public void Enumerate_ShouldThrow_WhenTheDirectoryIsNotInAGitWorkTree()
    {
        // A copy without git metadata (a git archive export, say) must fail the guard, never pass it on nothing.
        var root = Directory.CreateTempSubdirectory("git-tree-files-bare-").FullName;
        try
        {
            File.WriteAllText(Path.Join(root, "A.cs"), "class A { }\n");

            var act = () => GitTreeFiles.Enumerate(root);

            act.Should().Throw<InvalidOperationException>().WithMessage("*git ls-files*refuse to scan a tree git cannot list*");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Enumerate_ShouldThrow_WhenTheDirectoryDoesNotExist()
    {
        var act = () => GitTreeFiles.Enumerate(Path.Join(Path.GetTempPath(), "git-tree-files-" + Guid.NewGuid().ToString("N")));

        act.Should().Throw<DirectoryNotFoundException>();
    }

    private sealed class Tree : IDisposable
    {
        public Tree() => GitTreeFiles.InitRepository(Root);

        public string Root { get; } = Directory.CreateTempSubdirectory("git-tree-files-").FullName;

        public void Write(string relative, string text = "x\n")
        {
            var file = Path.Join(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }

        public string Relative(string file) => Path.GetRelativePath(Root, file).Replace(Path.DirectorySeparatorChar, '/');

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
