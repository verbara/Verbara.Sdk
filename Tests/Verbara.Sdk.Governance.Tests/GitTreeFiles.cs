using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// The files a tree-scanning guard reads: what git tracks under a directory, plus the untracked files git would
/// not ignore (<c>git ls-files --cached --others --exclude-standard</c>). A clean CI checkout holds exactly the
/// tracked set, so a guard that enumerates through here measures the same tree locally as in CI: a file the
/// repository ignores (build output, a local-only process tree, a scratch probe) can never turn it red, while a
/// new file not yet added is still read, as it will be once it is committed.
/// </summary>
/// <remarks>
/// There is no fallback to a plain directory walk. When git is missing, or the directory is not inside a git work
/// tree (a <c>git archive</c> copy, say), the enumeration throws: a guard that silently read a different tree, or
/// nothing at all, would pass on what it never measured. Run the suite from a clone or a worktree.
/// </remarks>
internal static class GitTreeFiles
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Every file git tracks or would track under <paramref name="directory"/>, as absolute paths in ordinal order.
    /// A tracked file deleted from the work tree and an untracked nested repository (listed by git as a directory)
    /// are left out, since neither is a file to read.
    /// </summary>
    public static IReadOnlyList<string> Enumerate(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"The directory '{directory}' does not exist.");

        var output = RunGit(directory, "ls-files", "-z", "--cached", "--others", "--exclude-standard");
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.EndsWith('/'))
                continue;

            var file = Path.GetFullPath(Path.Join(directory, entry.Replace('/', Path.DirectorySeparatorChar)));
            if (File.Exists(file))
                files.Add(file);
        }

        return [.. files];
    }

    /// <summary>
    /// Makes <paramref name="root"/> an empty git repository, so a fixture tree written there is enumerated the way
    /// the real checkout is: every file it writes is an untracked, unignored file until a <c>.gitignore</c> says
    /// otherwise. With <paramref name="separateGitDirectory"/>, <paramref name="root"/> holds a <c>.git</c> file that
    /// points there, the way a linked worktree does.
    /// </summary>
    public static void InitRepository(string root, string? separateGitDirectory = null)
    {
        Directory.CreateDirectory(root);
        if (separateGitDirectory is null)
            RunGit(root, "init", "--quiet");
        else
            RunGit(root, "init", "--quiet", "--separate-git-dir", separateGitDirectory);
    }

    /// <summary>Stages <paramref name="relative"/> even when an ignore rule matches it, so git tracks it.</summary>
    public static void ForceAdd(string root, string relative) => RunGit(root, "add", "--force", "--", relative);

    private static string RunGit(string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        // A git hook exports GIT_DIR, GIT_INDEX_FILE and the like; inherited, they would point this command at the
        // hook's repository instead of the directory asked about.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToList())
            start.Environment.Remove(name);

        Process process;
        try
        {
            process = Process.Start(start)
                ?? throw new InvalidOperationException("git did not start.");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                "The governance guards enumerate the tree with git, and git could not be started: " + ex.Message, ex);
        }

        using (process)
        {
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(Timeout))
            {
                process.Kill(entireProcessTree: true);
                throw new InvalidOperationException(
                    $"git {string.Join(' ', arguments)} did not finish in {Timeout.TotalSeconds} s in '{workingDirectory}'.");
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"git {string.Join(' ', arguments)} exited {process.ExitCode} in '{workingDirectory}'; the governance " +
                    "guards read the files git tracks and refuse to scan a tree git cannot list. " + error.Result.Trim());
            }

            return output;
        }
    }
}
