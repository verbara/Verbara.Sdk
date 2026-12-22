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

    /// <summary>
    /// The property-type closure of every type registered in the named <c>JsonSerializerContext</c> classes of the
    /// VoiceAi packages, receive and send alike, each paired with its context. Unlike <see cref="Scan"/>, which starts
    /// from the types a decode call names, this starts from every registration, so a send-only request type and the
    /// types it nests are included.
    /// </summary>
    public static IReadOnlyList<ContractTypeRef> ContextClosure(
        IReadOnlyDictionary<string, string> sources, IReadOnlyCollection<string> contextNames)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(contextNames);

        var product = sources.Where(pair => IsInScope(pair.Key))
            .Select(pair => new SourceFile(pair.Key, Parse(pair.Value))).ToArray();
        var needed = new HashSet<(string Type, string Provider)>();
        foreach (var package in product.GroupBy(file => Package(file.Path)))
        {
            var declarations = package.SelectMany(file => file.Root.DescendantNodes()
                    .OfType<TypeDeclarationSyntax>().Select(type => (File: file, Type: type)))
                .GroupBy(item => item.Type.Identifier.ValueText, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            var contexts = package.SelectMany(file => file.Root.DescendantNodes().OfType<ClassDeclarationSyntax>())
                .Where(type => contextNames.Contains(type.Identifier.ValueText)
                    && type.BaseList?.Types.Any(baseType => LastName(baseType.Type) == "JsonSerializerContext") == true);
            foreach (var context in contexts)
            {
                var roots = context.AttributeLists.SelectMany(list => list.Attributes)
                    .Where(attribute => LastName(attribute.Name) is "JsonSerializable" or "JsonSerializableAttribute")
                    .SelectMany(attribute => attribute.DescendantNodes().OfType<TypeOfExpressionSyntax>())
                    .SelectMany(expression => Names(expression.Type));
                foreach (var root in roots)
                    AddClosure(root, context.Identifier.ValueText, declarations, needed);
            }
        }

        return needed.Select(item => new ContractTypeRef(item.Type, item.Provider))
            .OrderBy(item => item.Context, StringComparer.Ordinal).ThenBy(item => item.Type, StringComparer.Ordinal)
            .ToArray();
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
            var decodes = package
                .SelectMany(file => file.Root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Select(call => (File: file, Call: call, Access: call.Expression as MemberAccessExpressionSyntax)))
                .Where(site => site.Access is { } member
                    && LastName(member.Expression) == "JsonSerializer"
                    && member.Name.Identifier.ValueText is "Deserialize" or "DeserializeAsync")
                .Select(site => (site.File, site.Call, Access: site.Access!));
            foreach (var (file, call, access) in decodes)
            {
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

    private static IEnumerable<string> TypeNamesOf(SyntaxNode node) => node switch
    {
        TypeOfExpressionSyntax expression => Names(expression.Type),
        GenericNameSyntax generic => generic.TypeArgumentList.Arguments.SelectMany(Names),
        VariableDeclarationSyntax variable => Names(variable.Type),
        ParameterSyntax { Type: { } parameterType } => Names(parameterType),
        ObjectCreationExpressionSyntax creation => Names(creation.Type),
        CastExpressionSyntax cast => Names(cast.Type),
        _ => [],
    };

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

                covered.UnionWith(visited.SelectMany(method => method.DescendantNodes()).SelectMany(TypeNamesOf));

                void Follow(MethodDeclarationSyntax method)
                {
                    if (!visited.Add(method)) return;
                    // nameof(MemberDataMethod) and ordinary helper calls both contain identifier syntax.
                    var referenced = method.DescendantNodes().OfType<IdentifierNameSyntax>()
                        .Select(identifier => identifier.Identifier.ValueText)
                        .Concat(method.DescendantNodes().OfType<GenericNameSyntax>()
                            .Select(generic => generic.Identifier.ValueText))
                        .Concat(method.AttributeLists.SelectMany(list => list.Attributes)
                            .Where(attribute => LastName(attribute.Name) is "MemberData" or "MemberDataAttribute")
                            .Select(attribute => attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression)
                            .OfType<LiteralExpressionSyntax>()
                            .Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression))
                            .Select(literal => literal.Token.ValueText))
                        .ToArray();
                    foreach (var reference in referenced
                        .SelectMany(name => methods.TryGetValue(name, out var references) ? references : []))
                    {
                        Follow(reference);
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
