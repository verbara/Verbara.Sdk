using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Verbara.Sdk.Governance.Tests;

/// <summary>A reachable reply type lacking a named matrix theory; declaration lines are 1-based.</summary>
internal sealed record ProviderDtoCoverageViolation(string Path, int Line, string Type, string Detail);

/// <summary>
/// Computes the property-type closure of registered provider deserialize roots and looks for type
/// names in matrix theories in the corresponding provider's test file. This syntactic guard proves
/// that a test names the type, not what the parser does; runtime behavior is the matrix's job.
/// </summary>
/// <remarks>
/// Roots are registered types named in a JsonSerializer.Deserialize/DeserializeAsync invocation,
/// including the shipped ReadOptions.For&lt;T&gt;.TypeInfo shape. Send-only registrations are excluded.
/// Nullable, array and generic property types participate in the closure. Method references inside
/// a theory (including its MemberData method) are followed within its test class; arbitrary prose,
/// comments and string literals cannot supply type coverage. This is syntax, not semantic binding:
/// aliases, runtime-built metadata and helpers in other files are not resolved.
/// </remarks>
internal static class ProviderDtoCoverageScanner
{
    private const string SourcePrefix = "src/Verbara.Sdk.VoiceAi";
    private const string Limit = "This guard proves a matrix test names the type, not what the parser does; runtime behavior is the matrix's job.";

    /// <summary>Whether a normalized repository path belongs to a VoiceAi product package.</summary>
    public static bool IsInScope(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.StartsWith(SourcePrefix + "/", StringComparison.Ordinal)
            || path.StartsWith(SourcePrefix + ".", StringComparison.Ordinal);
    }

    /// <summary>Reports uncovered declarations from source and test files, without doing I/O.</summary>
    public static IReadOnlyList<ProviderDtoCoverageViolation> Scan(
        IReadOnlyDictionary<string, string> sources, IReadOnlyDictionary<string, string> tests)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(tests);

        var product = sources.Where(pair => IsInScope(pair.Key))
            .Select(pair => new SourceFile(pair.Key, Parse(pair.Value))).ToArray();
        var testFiles = tests.ToDictionary(pair => pair.Key, pair => Parse(pair.Value), StringComparer.Ordinal);
        var violations = new List<ProviderDtoCoverageViolation>();

        foreach (var package in product.GroupBy(file => Package(file.Path)))
        {
            var declarations = package.SelectMany(file => file.Root.DescendantNodes()
                    .OfType<TypeDeclarationSyntax>().Select(type => (File: file, Type: type)))
                .GroupBy(item => item.Type.Identifier.ValueText, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            var registered = package.SelectMany(file => file.Root.DescendantNodes()
                    .OfType<ClassDeclarationSyntax>())
                .Where(type => type.BaseList?.Types.Any(baseType => LastName(baseType.Type) == "JsonSerializerContext") == true)
                .SelectMany(type => type.AttributeLists.SelectMany(list => list.Attributes))
                .Where(attribute => LastName(attribute.Name) is "JsonSerializable" or "JsonSerializableAttribute")
                .SelectMany(attribute => attribute.DescendantNodes().OfType<TypeOfExpressionSyntax>())
                .SelectMany(expression => Names(expression.Type)).ToHashSet(StringComparer.Ordinal);

            var needed = new HashSet<(string Type, string Provider)>();
            foreach (var file in package)
            foreach (var call in file.Root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is not MemberAccessExpressionSyntax access
                    || LastName(access.Expression) != "JsonSerializer"
                    || access.Name.Identifier.ValueText is not ("Deserialize" or "DeserializeAsync")) continue;

                var candidates = call.ArgumentList.DescendantNodes().OfType<IdentifierNameSyntax>()
                    .Select(identifier => identifier.Identifier.ValueText);
                if (access.Name is GenericNameSyntax generic)
                    candidates = candidates.Concat(generic.TypeArgumentList.Arguments.SelectMany(Names));
                var provider = Provider(file.Path);
                foreach (var root in candidates.Where(registered.Contains))
                    AddClosure(root, provider, declarations, needed);
            }

            foreach (var item in needed.OrderBy(item => item.Type, StringComparer.Ordinal).ThenBy(item => item.Provider, StringComparer.Ordinal))
            {
                var expectedFolder = "Tests/" + package.Key + ".Tests/";
                var eligible = testFiles.Where(file => package.Key.EndsWith(".OpenAiRealtime", StringComparison.Ordinal)
                    ? file.Key == expectedFolder + "Internal/RealtimeMessageSerializationTests.cs"
                    : file.Key.StartsWith(expectedFolder + item.Provider + "/", StringComparison.Ordinal)
                        && file.Key.EndsWith("DtoRobustnessTests.cs", StringComparison.Ordinal));
                if (eligible.Any(file => MatrixTypes(file.Value).Contains(item.Type))) continue;

                var declaration = declarations[item.Type][0];
                violations.Add(new ProviderDtoCoverageViolation(declaration.File.Path,
                    declaration.Type.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                    item.Type, $"No wire-mutation coverage in the {item.Provider} provider test file. {Limit}"));
            }
        }

        return violations;
    }

    private static void AddClosure(string name, string provider,
        Dictionary<string, (SourceFile File, TypeDeclarationSyntax Type)[]> declarations,
        HashSet<(string Type, string Provider)> needed)
    {
        if (!declarations.TryGetValue(name, out var parts) || !needed.Add((name, provider))) return;
        foreach (var part in parts)
        {
            if (part.Type.BaseList is { } bases)
                foreach (var baseType in bases.Types)
                foreach (var nested in Names(baseType.Type))
                    AddClosure(nested, provider, declarations, needed);
            foreach (var property in part.Type.Members.OfType<PropertyDeclarationSyntax>())
            foreach (var nested in Names(property.Type))
                AddClosure(nested, provider, declarations, needed);
        }
    }

    private static HashSet<string> MatrixTypes(SyntaxNode root)
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            var methods = type.Members.OfType<MethodDeclarationSyntax>()
                .GroupBy(method => method.Identifier.ValueText, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            foreach (var theory in type.Members.OfType<MethodDeclarationSyntax>().Where(method =>
                method.AttributeLists.SelectMany(list => list.Attributes).Any(attribute => LastName(attribute.Name) is "Theory" or "TheoryAttribute")))
            {
                var visited = new HashSet<MethodDeclarationSyntax>();
                Follow(theory);
                if (!visited.Any(method => method.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(call =>
                        call.Expression is MemberAccessExpressionSyntax member
                        && LastName(member.Expression) == "ProviderWireMutationMatrix"
                        && member.Name.Identifier.ValueText is "Rows" or "Apply"))) continue;

                foreach (var method in visited)
                foreach (var node in method.DescendantNodes())
                {
                    IEnumerable<string> names = node switch
                    {
                        TypeOfExpressionSyntax expression => Names(expression.Type),
                        GenericNameSyntax generic => generic.TypeArgumentList.Arguments.SelectMany(Names),
                        VariableDeclarationSyntax variable => Names(variable.Type),
                        ParameterSyntax { Type: { } parameterType } => Names(parameterType),
                        ObjectCreationExpressionSyntax creation => Names(creation.Type),
                        CastExpressionSyntax cast => Names(cast.Type),
                        _ => [],
                    };
                    covered.UnionWith(names);
                }

                void Follow(MethodDeclarationSyntax method)
                {
                    if (!visited.Add(method)) return;
                    // nameof(MemberDataMethod) and ordinary helper calls both contain identifier syntax.
                    foreach (var identifier in method.DescendantNodes().OfType<IdentifierNameSyntax>())
                        if (methods.TryGetValue(identifier.Identifier.ValueText, out var references))
                            foreach (var reference in references) Follow(reference);
                    foreach (var generic in method.DescendantNodes().OfType<GenericNameSyntax>())
                        if (methods.TryGetValue(generic.Identifier.ValueText, out var references))
                            foreach (var reference in references) Follow(reference);
                    foreach (var attribute in method.AttributeLists.SelectMany(list => list.Attributes)
                        .Where(attribute => LastName(attribute.Name) is "MemberData" or "MemberDataAttribute"))
                    {
                        if (attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax literal
                            && literal.IsKind(SyntaxKind.StringLiteralExpression)
                            && methods.TryGetValue(literal.Token.ValueText, out var references))
                            foreach (var reference in references) Follow(reference);
                    }
                }
            }
        }
        return covered;
    }

    private static SyntaxNode Parse(string source) => CSharpSyntaxTree.ParseText(source).GetRoot();
    private static IEnumerable<string> Names(TypeSyntax type) => type.DescendantNodesAndSelf()
        .OfType<SimpleNameSyntax>().Select(identifier => identifier.Identifier.ValueText);
    private static string LastName(SyntaxNode node) => node switch
    {
        SimpleNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        _ => "",
    };
    private static string Package(string path) => path.Split('/')[1];
    private static string Provider(string path)
    {
        var segments = path.Split('/');
        return segments.Length > 3 ? segments[2] : "Internal";
    }
    private sealed record SourceFile(string Path, SyntaxNode Root);
}
