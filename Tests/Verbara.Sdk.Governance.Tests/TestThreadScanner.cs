using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// One place in test source that runs code on a thread of its own without the shared <c>TestThread</c> helper.
/// <see cref="Path"/> is a display path (repo-relative in the tree scan), <see cref="Line"/> is 1-based.
/// </summary>
internal sealed record TestThreadViolation(string Path, int Line, string Rule, string Code);

/// <summary>What one file holds: its violations, and the excused dispatch sites and helper threads it was seen to create.</summary>
internal sealed record TestThreadScan(IReadOnlyList<TestThreadViolation> Violations, int ExcusedDispatches, int HelperThreads);

/// <summary>
/// Pure, I/O-free detector for "a test's thread rethrows on join": under <c>Tests/</c>, a thread is created only by
/// <c>Tests/Shared/Threading/TestThread.cs</c>, whose body runs inside a catch that hands the exception to the test's join.
/// An exception that leaves a raw thread's body, a thread-pool work item's callback or a <see cref="Timer"/>'s callback is
/// unhandled and ends the whole test process, so every test still running is lost and the report names none of them.
/// </summary>
/// <remarks>
/// <para>Three rules, each decided by the type the code binds to, not by how it is spelled:</para>
/// <list type="bullet">
/// <item><c>raw-thread</c>: any creation of a <see cref="Thread"/>: <c>new Thread(…)</c>, a qualified or aliased name, or a
/// target-typed <c>new(…)</c> whose target is a <see cref="Thread"/>. Only the helper's own file may; nothing excuses it
/// elsewhere, because the helper takes every shape a test needs (a name, the thread's state, a timed join).</item>
/// <item><c>pool-work-item</c>: <see cref="ThreadPool"/>'s <c>QueueUserWorkItem</c>, <c>UnsafeQueueUserWorkItem</c>,
/// <c>RegisterWaitForSingleObject</c> and <c>UnsafeRegisterWaitForSingleObject</c>. A <see cref="Task"/> is the shape that
/// captures: <c>Task.Run</c> and <c>Task.Factory.StartNew</c>, a long-running one included, are not reported.</item>
/// <item><c>raw-timer</c>: a <see cref="Timer"/> created with a callback, and a call that binds to
/// <see cref="TimeProvider.CreateTimer"/> on a <see cref="TimeProvider"/>: <c>TimeProvider.System.CreateTimer(…)</c>, the
/// inherited <c>System.CreateTimer(…)</c> inside a provider double, or <c>base.CreateTimer(…)</c>. The system provider's
/// timer runs the callback on the pool exactly as a <see cref="Timer"/> does. A call on a provider type of the test's own
/// project does not bind in the file's compilation and is not judged.</item>
/// </list>
/// <para>
/// The last two are excused by an inline marker on the call's line or the line above:
/// <c>// thread-allow: CANNOT-THROW — reason</c> for a callback that cannot throw (it completes a task source, or catches and
/// records), or <c>// thread-allow: RUNTIME-DISPATCH — reason</c> for a test double that stands in for the runtime's own
/// dispatcher (a synchronization context, a timer provider), which does not catch either. The category list is closed and
/// the reason is required.
/// </para>
/// <para>
/// Each file is bound in a compilation of its own against the framework, with the implicit usings every test project
/// gets, so a <see cref="Thread"/> resolves however it is written. The file's own project types do not resolve there; a
/// creation whose type does not bind is judged by the name it is written with. A mention in a comment, an XML doc or a
/// string literal is not a node and never reports.
/// </para>
/// </remarks>
internal static class TestThreadScanner
{
    /// <summary>The one file under <c>Tests/</c> that creates a <see cref="Thread"/>, repo-relative.</summary>
    public const string HelperPath = "Tests/Shared/Threading/TestThread.cs";

    private static readonly Regex AllowMarker = new(
        @"//\s*thread-allow:\s*(CANNOT-THROW|RUNTIME-DISPATCH)\s*(?:—|--)\s*\S",
        RegexOptions.None);

    private static readonly ImmutableHashSet<string> PoolMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "QueueUserWorkItem",
        "UnsafeQueueUserWorkItem",
        "RegisterWaitForSingleObject",
        "UnsafeRegisterWaitForSingleObject");

    // The implicit usings of an SDK-style project with ImplicitUsings=enable, which every test project has.
    private const string ImplicitUsings =
        "global using global::System;\n" +
        "global using global::System.Collections.Generic;\n" +
        "global using global::System.IO;\n" +
        "global using global::System.Linq;\n" +
        "global using global::System.Net.Http;\n" +
        "global using global::System.Threading;\n" +
        "global using global::System.Threading.Tasks;\n";

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private static readonly SyntaxTree ImplicitUsingsTree = CSharpSyntaxTree.ParseText(ImplicitUsings, ParseOptions);

    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(FrameworkReferences);

    /// <summary>Scans one file's text; <paramref name="path"/> is repo-relative with forward slashes.</summary>
    public static TestThreadScan Scan(string source, string path)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(path);

        var tree = CSharpSyntaxTree.ParseText(source, ParseOptions, path);
        var root = tree.GetRoot();
        var candidates = root.DescendantNodes().Where(IsCandidate).ToList();
        if (candidates.Count == 0)
            return new TestThreadScan([], 0, CountHelperThreads(root));

        var compilation = CSharpCompilation.Create(
            "TestThreadScan",
            [ImplicitUsingsTree, tree],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var model = compilation.GetSemanticModel(tree);

        var markerLines = root.DescendantTrivia()
            .Where(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) && AllowMarker.IsMatch(t.ToString()))
            .Select(t => t.GetLocation().GetLineSpan().StartLinePosition.Line)
            .ToHashSet();

        var isHelper = string.Equals(path, HelperPath, StringComparison.Ordinal);
        var violations = new List<TestThreadViolation>();
        var excused = 0;
        foreach (var node in candidates)
        {
            var rule = RuleOf(node, model);
            if (rule is null)
                continue;

            if (rule == "raw-thread")
            {
                if (!isHelper)
                    violations.Add(Violation(node, path, rule));
                continue;
            }

            if (IsMarked(node, markerLines))
                excused++;
            else
                violations.Add(Violation(node, path, rule));
        }

        return new TestThreadScan(violations, excused, CountHelperThreads(root));
    }

    /// <summary>The failure text for <paramref name="violations"/>: what the rule asks for, then each site.</summary>
    public static string BuildFailureMessage(IReadOnlyList<TestThreadViolation> violations)
    {
        var sb = new StringBuilder();
        sb.AppendLine(
            "A test runs code on a thread of its own only through TestThread (Tests/Shared/Threading/TestThread.cs): an "
            + "exception that leaves a raw thread's body, a pool work item or a timer callback is unhandled and ends the whole "
            + "test process, so every running test is lost and none is named. TestThread captures it and rethrows it on join.");
        sb.AppendLine(
            "Use TestThread.Create/Start and join it (Join, Join(timeout), JoinAll). For a pool work item or a timer callback "
            + "that cannot throw, or a double that stands in for the runtime's own dispatcher, mark the line with "
            + "'// thread-allow: CANNOT-THROW — reason' or '// thread-allow: RUNTIME-DISPATCH — reason'.");
        foreach (var v in violations)
            sb.AppendLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"  {v.Path}:{v.Line} [{v.Rule}] {v.Code}"));
        return sb.ToString();
    }

    private static TestThreadViolation Violation(SyntaxNode node, string path, string rule) =>
        new(path, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, rule, FirstLine(node));

    private static string FirstLine(SyntaxNode node)
    {
        var text = node.ToString();
        var end = text.IndexOf('\n', StringComparison.Ordinal);
        return (end < 0 ? text : text[..end]).Trim();
    }

    private static bool IsMarked(SyntaxNode node, HashSet<int> markerLines)
    {
        var span = node.GetLocation().GetLineSpan();
        var start = span.StartLinePosition.Line;
        var end = span.EndLinePosition.Line;
        return markerLines.Contains(start - 1) || markerLines.Any(line => line >= start && line <= end);
    }

    private static bool IsCandidate(SyntaxNode node) => node switch
    {
        BaseObjectCreationExpressionSyntax => true,
        InvocationExpressionSyntax invocation => InvokedName(invocation) is { } name
            && (PoolMethods.Contains(name) || string.Equals(name, "CreateTimer", StringComparison.Ordinal)),
        _ => false,
    };

    private static string? RuleOf(SyntaxNode node, SemanticModel model)
    {
        switch (node)
        {
            case BaseObjectCreationExpressionSyntax creation:
                {
                    var type = model.GetTypeInfo(creation).Type;
                    if (type is null or IErrorTypeSymbol)
                    {
                        var written = creation is ObjectCreationExpressionSyntax explicitCreation ? TrailingName(explicitCreation.Type) : null;
                        return written switch
                        {
                            "Thread" => "raw-thread",
                            _ => null,
                        };
                    }

                    if (IsThreadingType(type, "Thread"))
                        return "raw-thread";
                    if (IsThreadingType(type, "Timer") && creation.ArgumentList is { Arguments.Count: > 0 })
                        return "raw-timer";
                    return null;
                }

            case InvocationExpressionSyntax invocation:
                {
                    var symbol = model.GetSymbolInfo(invocation).Symbol
                        ?? model.GetSymbolInfo(invocation).CandidateSymbols.FirstOrDefault();
                    if (symbol is IMethodSymbol method)
                    {
                        if (string.Equals(method.Name, "CreateTimer", StringComparison.Ordinal))
                            return IsTimeProvider(method.ContainingType) ? "raw-timer" : null;
                        return IsThreadingType(method.ContainingType, "ThreadPool") ? "pool-work-item" : null;
                    }

                    if (string.Equals(InvokedName(invocation), "CreateTimer", StringComparison.Ordinal))
                        return null;

                    return invocation.Expression is MemberAccessExpressionSyntax access && TrailingName(access.Expression) == "ThreadPool"
                        ? "pool-work-item"
                        : null;
                }

            default:
                return null;
        }
    }

    private static bool IsThreadingType(ITypeSymbol? type, string name) =>
        type is INamedTypeSymbol { Name: var actual, ContainingNamespace: var ns }
        && actual == name
        && ns.ToDisplayString() == "System.Threading";

    private static bool IsTimeProvider(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Name: "TimeProvider", ContainingNamespace: var ns } && ns.ToDisplayString() == "System";

    private static string? InvokedName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.Text,
        IdentifierNameSyntax id => id.Identifier.Text,
        GenericNameSyntax generic => generic.Identifier.Text,
        _ => null,
    };

    /// <summary>Counts <c>TestThread.Create(…)</c> and <c>TestThread.Start(…)</c> calls: the liveness floor's shape.</summary>
    private static int CountHelperThreads(SyntaxNode root) =>
        root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Count(invocation => invocation.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Create" or "Start" } access
                && TrailingName(access.Expression) == "TestThread");

    private static string? TrailingName(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax id => id.Identifier.Text,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.Text,
        MemberAccessExpressionSyntax inner => inner.Name.Identifier.Text,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.Text,
        GenericNameSyntax generic => generic.Identifier.Text,
        _ => null,
    };

    /// <summary>Every assembly of the running runtime's own directory: the framework, and nothing of the SDK.</summary>
    private static ImmutableArray<MetadataReference> FrameworkReferences()
    {
        var runtimeDirectory = Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory());
        var trusted = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        return
        [
            .. trusted
                .Where(p => string.Equals(Path.GetDirectoryName(p), runtimeDirectory, StringComparison.Ordinal))
                .Select(static p => MetadataReference.CreateFromFile(p)),
        ];
    }
}
