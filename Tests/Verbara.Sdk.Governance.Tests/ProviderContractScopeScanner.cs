using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// The two syntactic inventories the provider contract scope guard cross-checks against
/// <c>contracts/message-inventory.json</c>: every text frame the VoiceAi packages send, and every value a provider
/// class compares with a reply union's discriminator.
/// </summary>
/// <remarks>
/// Syntax, not semantic binding: a send is found by its <c>WebSocketMessageType.Text</c> argument, whatever builds
/// the payload (a serializer, a <c>Utf8JsonWriter</c>, a UTF-8 literal), and a comparison is found by its shape
/// around a member access named like the discriminator property. A constant compared by name is resolved to its
/// <c>const string</c> value anywhere in the package's sources.
/// </remarks>
internal static class ProviderContractScopeScanner
{
    /// <summary>Every <c>SendAsync(…, WebSocketMessageType.Text, …)</c> call in the VoiceAi packages.</summary>
    public static IReadOnlyList<TextSendSite> TextSendSites(IReadOnlyDictionary<string, string> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var sites = new List<TextSendSite>();
        foreach (var (path, source) in sources.Where(pair => ProviderDtoCoverageScanner.IsInScope(pair.Key))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var root = CSharpSyntaxTree.ParseText(source).GetRoot();
            sites.AddRange(root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SendAsync" })
                .Select(call => call.ArgumentList.Arguments)
                .Where(arguments => arguments.Count >= 2 && arguments.Skip(1).Any(argument => IsTextMessageType(argument.Expression)))
                .Select(arguments => new TextSendSite(path, Compact(arguments[0].Expression))));
        }

        return sites;
    }

    /// <summary>
    /// Every string a file in <paramref name="files"/> compares with a member named <paramref name="member"/>: a
    /// <c>switch</c> label or arm, <c>string.Equals</c>, <c>Equals</c>, <c>==</c>, <c>!=</c>, an <c>is</c> pattern,
    /// and every <c>ValueEquals</c> literal in those files (the raw-element form of the same test).
    /// </summary>
    public static IReadOnlySet<string> DispatchValues(IReadOnlyDictionary<string, string> sources,
        IReadOnlyCollection<string> files, string member)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);

        var constants = Constants(sources);
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (!sources.TryGetValue(file, out var source))
                throw new InvalidOperationException($"Dispatch file '{file}' is not among the scanned sources.");
            var root = CSharpSyntaxTree.ParseText(source).GetRoot();

            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case SwitchStatementSyntax statement when IsMember(statement.Expression, member):
                        foreach (var label in statement.Sections.SelectMany(section => section.Labels))
                        {
                            if (label is CaseSwitchLabelSyntax caseLabel) Add(caseLabel.Value);
                            else if (label is CasePatternSwitchLabelSyntax patternLabel) AddPattern(patternLabel.Pattern);
                        }
                        break;
                    case SwitchExpressionSyntax expression when IsMember(expression.GoverningExpression, member):
                        foreach (var arm in expression.Arms) AddPattern(arm.Pattern);
                        break;
                    case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.EqualsExpression) || binary.IsKind(SyntaxKind.NotEqualsExpression):
                        if (IsMember(binary.Left, member)) Add(binary.Right);
                        else if (IsMember(binary.Right, member)) Add(binary.Left);
                        break;
                    case IsPatternExpressionSyntax isPattern when IsMember(isPattern.Expression, member):
                        AddPattern(isPattern.Pattern);
                        break;
                    case InvocationExpressionSyntax call:
                        AddInvocation(call);
                        break;
                }
            }
        }

        return values;

        void AddInvocation(InvocationExpressionSyntax call)
        {
            var arguments = call.ArgumentList.Arguments.Select(argument => argument.Expression).ToArray();
            switch (call.Expression)
            {
                case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ValueEquals" } when arguments.Length >= 1:
                    Add(arguments[0]);
                    break;
                case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Equals" } access
                    when arguments.Length >= 2 && LastName(access.Expression) is "string" or "String":
                    if (IsMember(arguments[0], member)) Add(arguments[1]);
                    else if (IsMember(arguments[1], member)) Add(arguments[0]);
                    break;
                case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Equals" } access
                    when arguments.Length >= 1 && IsMember(access.Expression, member):
                    Add(arguments[0]);
                    break;
            }
        }

        void AddPattern(PatternSyntax pattern)
        {
            foreach (var constant in pattern.DescendantNodesAndSelf().OfType<ConstantPatternSyntax>())
                Add(constant.Expression);
        }

        void Add(ExpressionSyntax expression)
        {
            if (expression is LiteralExpressionSyntax literal)
            {
                if (literal.IsKind(SyntaxKind.StringLiteralExpression)) values.Add(literal.Token.ValueText);
                return;
            }

            var key = expression is MemberAccessExpressionSyntax access
                ? LastName(access.Expression) + "." + access.Name.Identifier.ValueText
                : LastName(expression);
            if (constants.TryGetValue(key, out var value))
                values.Add(value);
            else
                throw new InvalidOperationException(
                    $"'{expression}' is compared with '{member}' but does not resolve to a const string in the package; "
                    + "the dispatch scan cannot tell which kind it names.");
        }
    }

    private static bool IsTextMessageType(ExpressionSyntax expression) =>
        expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Text" } access
        && LastName(access.Expression) == "WebSocketMessageType";

    private static bool IsMember(ExpressionSyntax expression, string member) =>
        expression is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == member
        || expression is ConditionalAccessExpressionSyntax { WhenNotNull: MemberBindingExpressionSyntax binding }
            && binding.Name.Identifier.ValueText == member;

    private static Dictionary<string, string> Constants(IReadOnlyDictionary<string, string> sources)
    {
        var constants = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        var roots = sources.Where(pair => ProviderDtoCoverageScanner.IsInScope(pair.Key))
            .Select(pair => CSharpSyntaxTree.ParseText(pair.Value).GetRoot());
        foreach (var root in roots)
        {
            foreach (var field in root.DescendantNodes().OfType<FieldDeclarationSyntax>()
                .Where(field => field.Modifiers.Any(SyntaxKind.ConstKeyword)))
            foreach (var (variable, literal) in field.Declaration.Variables
                .Select(variable => (Variable: variable, Literal: variable.Initializer?.Value as LiteralExpressionSyntax))
                .Where(pair => pair.Literal is not null && pair.Literal.IsKind(SyntaxKind.StringLiteralExpression)))
            {
                var name = variable.Identifier.ValueText;
                var value = literal!.Token.ValueText;
                if (field.Parent is TypeDeclarationSyntax owner)
                    Add(owner.Identifier.ValueText + "." + name, value);
                Add(name, value);
            }
        }

        foreach (var name in ambiguous) constants.Remove(name);
        return constants;

        // A name bound to two different values resolves to neither, so a comparison with it throws.
        void Add(string key, string value)
        {
            if (constants.TryGetValue(key, out var existing) && existing != value) ambiguous.Add(key);
            constants[key] = value;
        }
    }

    private static string Compact(SyntaxNode node) =>
        string.Concat(node.DescendantTokens().Select(token => token.Text));

    private static string LastName(SyntaxNode node) => node switch
    {
        SimpleNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        PredefinedTypeSyntax predefined => predefined.Keyword.ValueText,
        _ => "",
    };
}
