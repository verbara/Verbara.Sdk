using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Verbara.Sdk.Tests.Docker;

namespace Verbara.Sdk.Governance.Tests;

/// <summary>One place a test file creates or names a Docker resource outside the shared helper. <see cref="Line"/> is 1-based.</summary>
internal sealed record DockerIsolationViolation(string Path, int Line, string Rule, string Detail);

/// <summary>What one file holds: its violations and how many times it calls the shared helper.</summary>
internal sealed record DockerIsolationFileScan(IReadOnlyList<DockerIsolationViolation> Violations, int HelperCallSites);

/// <summary>The tree scan: every violation, the helper call sites found, and the files read.</summary>
internal sealed record DockerIsolationReport(IReadOnlyList<DockerIsolationViolation> Violations, int HelperCallSites, int FilesScanned)
{
    /// <summary>No violation, and at least <see cref="DockerIsolationScanner.MinimumHelperCallSites"/> helper call sites.</summary>
    public bool IsClean => Violations.Count == 0 && HelperCallSites >= DockerIsolationScanner.MinimumHelperCallSites;

    public override string ToString()
    {
        var sb = new StringBuilder();
        if (HelperCallSites < DockerIsolationScanner.MinimumHelperCallSites)
        {
            sb.Append("found ").Append(HelperCallSites).Append(" call site(s) of ").Append(nameof(TestDockerResources))
                .Append(" in ").Append(FilesScanned).Append(" file(s), below the floor of ")
                .Append(DockerIsolationScanner.MinimumHelperCallSites)
                .AppendLine(": either the fixtures stopped going through the helper or the scan read the wrong tree.");
        }

        sb.Append(Violations.Count).AppendLine(" Docker resource(s) created or named outside the shared helper:");
        foreach (var v in Violations.OrderBy(v => v.Path, StringComparer.Ordinal).ThenBy(v => v.Line))
            sb.Append("  ").Append(v.Path).Append(':').Append(v.Line).Append("  [").Append(v.Rule).Append("]  ").AppendLine(v.Detail);

        return sb.ToString();
    }
}

/// <summary>
/// Keeps every Docker-backed fixture on the shared contract of <see cref="TestDockerResources"/>: outside the helper's
/// own files, no test source constructs a network builder or a container builder, names either isolation variable in a
/// string, or publishes a container port on a fixed host port. Together they let two runs on one machine tell their
/// networks and containers apart, take disjoint subnets, and never ask for the same host port.
/// </summary>
/// <remarks>
/// <para>
/// Detection is syntactic (Roslyn): an object creation whose type is named <c>NetworkBuilder</c> or
/// <c>ContainerBuilder</c>, a string token holding a variable name, and a <c>WithPortBinding</c> call whose last
/// argument is not the literal <see langword="true"/> (a random host port). Comments and XML docs are trivia, never
/// read, so a doc that names a variable does not count. A target-typed <c>new()</c> is not recognised as a builder.
/// </para>
/// <para>
/// The helper's call sites are counted as invocations of <c>TestDockerResources.Container</c> and
/// <c>TestDockerResources.CreateNetworkAsync</c> written with the class name. The tree scan fails below
/// <see cref="MinimumHelperCallSites"/>, so a walk that read nothing, or a tree that stopped using the helper, cannot pass.
/// </para>
/// </remarks>
internal static class DockerIsolationScanner
{
    /// <summary>
    /// The fewest helper call sites the tree may hold: one per network the fixtures create (9) plus one per container
    /// builder (12), less one of headroom. Lowering it is an edit a reviewer sees.
    /// </summary>
    public const int MinimumHelperCallSites = 20;

    public const string NetworkBuilderRule = "NetworkBuilder";
    public const string ContainerBuilderRule = "ContainerBuilder";
    public const string IsolationVariableRule = "IsolationVariable";
    public const string FixedHostPortRule = "FixedHostPort";

    /// <summary>Paths under the Tests root the walk leaves out: the helper itself, and this project's fixtures.</summary>
    private static readonly string[] ExcludedPrefixes = ["Shared/Docker/", "Verbara.Sdk.Governance.Tests/"];

    private static readonly string[] Variables = [TestDockerResources.PrefixVariable, TestDockerResources.SubnetVariable];

    // Names, not nameof: this project links only the helper's pure half, which does not declare them.
    private static readonly HashSet<string> HelperMethods = new(StringComparer.Ordinal)
    {
        "Container",
        "CreateNetworkAsync",
    };

    /// <summary>Scans the git-visible test sources under <paramref name="testsRoot"/>, leaving out the helper and this project.</summary>
    public static DockerIsolationReport ScanTree(string testsRoot)
    {
        var violations = new List<DockerIsolationViolation>();
        var callSites = 0;
        var files = 0;
        foreach (var file in TestTreeSource.EnumerateTestSources(testsRoot))
        {
            var relative = Path.GetRelativePath(testsRoot, file).Replace(Path.DirectorySeparatorChar, '/');
            if (ExcludedPrefixes.Any(p => relative.StartsWith(p, StringComparison.Ordinal)))
                continue;

            files++;
            var scan = Scan(File.ReadAllText(file), "Tests/" + relative);
            violations.AddRange(scan.Violations);
            callSites += scan.HelperCallSites;
        }

        return new DockerIsolationReport(violations, callSites, files);
    }

    /// <summary>Scans one source text; <paramref name="path"/> is only the display path.</summary>
    public static DockerIsolationFileScan Scan(string source, string path)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(path);

        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var violations = new List<DockerIsolationViolation>();

        foreach (var creation in root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
        {
            switch (RightmostName(creation.Type))
            {
                case "NetworkBuilder":
                    violations.Add(At(path, creation, NetworkBuilderRule,
                        "creates a Docker network builder directly; create the network with TestDockerResources.CreateNetworkAsync(TestDockerResources.NewRunName(...)), which names, labels and places it for the run."));
                    break;
                case "ContainerBuilder":
                    violations.Add(At(path, creation, ContainerBuilderRule,
                        "creates a Docker container builder directly; start from TestDockerResources.Container(image, name), which names the container under the run's prefix and labels it."));
                    break;
            }
        }

        foreach (var token in root.DescendantTokens().Where(IsStringToken))
        {
            foreach (var variable in Variables.Where(v => token.ValueText.Contains(v, StringComparison.Ordinal)))
            {
                violations.Add(At(path, token.GetLocation(), IsolationVariableRule,
                    $"names {variable} outside the helper; read TestDockerResources.Prefix / Range instead, so the value is read and validated in one place."));
            }
        }

        var callSites = 0;
        var memberCalls = root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(invocation => invocation.Expression is MemberAccessExpressionSyntax)
            .Select(invocation => (Invocation: invocation, Access: (MemberAccessExpressionSyntax)invocation.Expression));
        foreach (var (invocation, access) in memberCalls)
        {
            var method = access.Name.Identifier.ValueText;
            if (method == "WithPortBinding" && !EndsInTrue(invocation.ArgumentList))
            {
                violations.Add(At(path, invocation, FixedHostPortRule,
                    "publishes a container port without a random host port; pass true as the last argument (WithPortBinding(port, true)) so two runs never ask for the same host port."));
            }

            if (HelperMethods.Contains(method) && RightmostName(access.Expression) == nameof(TestDockerResources))
                callSites++;
        }

        return new DockerIsolationFileScan(violations, callSites);
    }

    private static bool EndsInTrue(ArgumentListSyntax arguments) =>
        arguments.Arguments.Count > 0 && arguments.Arguments[^1].Expression.IsKind(SyntaxKind.TrueLiteralExpression);

    private static bool IsStringToken(SyntaxToken token) =>
        token.IsKind(SyntaxKind.StringLiteralToken)
        || token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken)
        || token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken)
        || token.IsKind(SyntaxKind.Utf8StringLiteralToken)
        || token.IsKind(SyntaxKind.Utf8SingleLineRawStringLiteralToken)
        || token.IsKind(SyntaxKind.Utf8MultiLineRawStringLiteralToken)
        || token.IsKind(SyntaxKind.InterpolatedStringTextToken);

    private static string? RightmostName(ExpressionSyntax expression) => expression switch
    {
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        _ => null,
    };

    private static DockerIsolationViolation At(string path, SyntaxNode node, string rule, string detail) =>
        At(path, node.GetLocation(), rule, detail);

    private static DockerIsolationViolation At(string path, Location location, string rule, string detail) =>
        new(path, location.GetLineSpan().StartLinePosition.Line + 1, rule, detail);
}
