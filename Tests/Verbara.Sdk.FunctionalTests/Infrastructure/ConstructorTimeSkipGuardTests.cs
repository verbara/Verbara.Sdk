using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using FluentAssertions;

namespace Verbara.Sdk.FunctionalTests.Infrastructure;

/// <summary>
/// No test in this assembly may decide in its attribute's constructor that it is skipped. xunit constructs a
/// <see cref="FactAttribute"/> and reads <see cref="FactAttribute.Skip"/> at discovery, before the collection
/// fixture has started a container or published the <c>ASTERISK_*</c> and <c>TOXIPROXY_*</c> endpoints, so a
/// constructor that probes an endpoint reports a missing endpoint as a skip, and a fault test that should fail
/// passes as skipped. A skip written as a named argument in source (<c>[Fact(Skip = "...")]</c>) is a literal and
/// is left alone. No Docker and no category: it runs in the unit lane.
/// </summary>
public sealed class ConstructorTimeSkipGuardTests
{
    private static readonly string[] FixtureVariablePrefixes = ["ASTERISK_", "TOXIPROXY_"];

    [Fact]
    public void FunctionalTests_ShouldCarryNoConstructorTimeSkip_WhenFixtureEndpointsAreUnpublished()
    {
        var saved = ClearFixtureVariables();
        try
        {
            var scan = Scan(typeof(ConstructorTimeSkipGuardTests).Assembly);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{scan.Constructed} test attributes constructed, {scan.LiteralSkips} literal skips left alone");

            scan.Constructed.Should().BePositive("the scan must reach the assembly's test methods to prove anything");
            scan.Skipped.Should().BeEmpty(
                "a skip decided in an attribute constructor runs at discovery, before the fixture publishes its endpoints, " +
                "so it turns a failure into a skip ({0} attributes constructed, {1} literal skips left alone)",
                scan.Constructed, scan.LiteralSkips);
        }
        finally
        {
            foreach (var (name, value) in saved)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test code: enumerates this test assembly's own types, never trimmed here.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Test code: reads the methods of this test assembly's own types, never trimmed here.")]
    private static (int Constructed, int LiteralSkips, List<string> Skipped) Scan(Assembly assembly)
    {
        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                      BindingFlags.Static | BindingFlags.DeclaredOnly;
        var constructed = 0;
        var literalSkips = 0;
        var skipped = new List<string>();

        foreach (var type in assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(Declared))
            {
                var testAttributes = method.GetCustomAttributesData()
                    .Where(d => typeof(FactAttribute).IsAssignableFrom(d.AttributeType));
                foreach (var data in testAttributes)
                {
                    if (data.NamedArguments.Any(a => a.MemberName == nameof(FactAttribute.Skip)))
                    {
                        literalSkips++;
                        continue;
                    }

                    var attribute = (FactAttribute)data.Constructor.Invoke(data.ConstructorArguments.Select(Value).ToArray());
                    constructed++;
                    if (attribute.Skip is not null)
                        skipped.Add($"{type.FullName}.{method.Name} [{data.AttributeType.Name}]: \"{attribute.Skip}\"");
                }
            }
        }

        return (constructed, literalSkips, skipped);
    }

    private static object? Value(CustomAttributeTypedArgument argument) =>
        argument.Value is IReadOnlyCollection<CustomAttributeTypedArgument> items
            ? items.Select(i => i.Value).ToArray()
            : argument.Value;

    private static List<(string Name, string? Value)> ClearFixtureVariables()
    {
        var saved = new List<(string, string?)>();
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            if (!FixtureVariablePrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
                continue;
            saved.Add((name, (string?)entry.Value));
            Environment.SetEnvironmentVariable(name, null);
        }

        return saved;
    }
}
