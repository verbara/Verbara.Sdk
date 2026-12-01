using System.Xml.Linq;

namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// Reads which <c>src/</c> packages the AOT canary (<c>tools/AotCanary/AotCanary.csproj</c>) hands to the AOT
/// compiler as a whole. ILC checks for trim and AOT hazards only in the code it compiles, and it compiles only what it
/// reaches from a root: a package the canary references but never roots or calls is published with none of its
/// methods analysed, so "the canary publishes with no warning" would say nothing about it. Feeds
/// <see cref="AotCanaryCoverageGuardTests"/>.
/// </summary>
internal static class AotCanaryCoverageScanner
{
    /// <summary>The canary's project file, relative to the repo root.</summary>
    public const string CanaryProject = "tools/AotCanary/AotCanary.csproj";

    /// <summary>The item transform that roots every <c>ProjectReference</c> of the canary by its assembly name.</summary>
    public const string RootEveryReference = "@(ProjectReference->'%(Filename)')";

    /// <summary>
    /// Returns the base names of the <c>src/</c> packages that ship as runtime libraries, the ones an application's
    /// AOT image contains. A project that declares <c>&lt;IsAotCompatible&gt;false&lt;/IsAotCompatible&gt;</c>
    /// (the source generator, which runs inside the compiler and never reaches an image) is left out.
    /// </summary>
    public static IReadOnlyList<string> ShippedRuntimePackages(IEnumerable<string> srcProjectPaths)
    {
        ArgumentNullException.ThrowIfNull(srcProjectPaths);

        return srcProjectPaths
            .Where(projectPath => !DeclaresNotAotCompatible(File.ReadAllText(projectPath)))
            .Select(projectPath => Path.GetFileNameWithoutExtension(projectPath))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>True when the project text sets <c>IsAotCompatible</c> to <c>false</c>.</summary>
    public static bool DeclaresNotAotCompatible(string csprojXml)
    {
        ArgumentNullException.ThrowIfNull(csprojXml);

        return XDocument.Parse(csprojXml)
            .Descendants()
            .Any(element => element.Name.LocalName == "IsAotCompatible" &&
                            string.Equals(element.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns the base names of the packages the canary project both references and roots. A
    /// <c>TrimmerRootAssembly</c> whose <c>Include</c> is <see cref="RootEveryReference"/> roots every reference;
    /// any other <c>Include</c> is read as a <c>;</c>-separated list of assembly names.
    /// </summary>
    public static IReadOnlyList<string> RootedReferences(string canaryCsprojXml)
    {
        ArgumentNullException.ThrowIfNull(canaryCsprojXml);

        var references = ProjectGraph.ExtractProjectReferences(canaryCsprojXml);
        var includes = XDocument.Parse(canaryCsprojXml)
            .Descendants()
            .Where(element => element.Name.LocalName == "TrimmerRootAssembly" && !IsConditional(element))
            .Select(element => element.Attribute("Include")?.Value.Trim())
            .OfType<string>()
            .ToList();

        var rooted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var include in includes)
        {
            if (string.Equals(include, RootEveryReference, StringComparison.Ordinal))
            {
                rooted.UnionWith(references);
                continue;
            }

            rooted.UnionWith(include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        return references.Where(rooted.Contains).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    // A root under a Condition (on the item or an enclosing element) may not apply to the publish, and this reader
    // cannot evaluate it, so it counts as no root: the guard fails closed rather than trusting a root that is off.
    private static bool IsConditional(XElement element) =>
        element.AncestorsAndSelf().Any(node => node.Attribute("Condition") is not null);
}
