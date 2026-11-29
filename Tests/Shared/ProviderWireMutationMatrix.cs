using System.Globalization;
using System.Text.Json.Nodes;

namespace Verbara.Sdk.VoiceAi.Tests.Shared;

/// <summary>
/// The common wire operations applied by provider contract theories. Expected outcomes belong to
/// each provider's member cases, independently of the parser under test.
/// </summary>
internal static class ProviderWireMutationMatrix
{
    internal static IReadOnlyList<string> Names { get; } = Array.AsReadOnly<string>(
    [
        "unknown-sibling", "absent", "explicit-null", "renamed-key", "recased-key",
        "wrong-scalar-type", "wrong-shape", "empty-object", "empty-array",
        "null-collection-element", "null-dictionary-value", "root-null"
    ]);

    internal static IEnumerable<object[]> Rows() => Names.Select(name => new object[] { name });

    /// <summary>
    /// Mutates a fresh copy of an object payload. <paramref name="memberPointer"/> is a JSON Pointer
    /// naming an existing property, including a nested property reached through array indexes.
    /// Empty-object, empty-array and root-null replace the entire root. Collection and dictionary
    /// rows replace the selected property with <c>[null]</c> or <c>{"matrix_null":null}</c>; a scalar
    /// property's cases therefore exercise rejection of those shapes rather than skipping the row.
    /// </summary>
    internal static string Apply(string payload, string mutation, string memberPointer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(mutation);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberPointer);
        if (!Names.Contains(mutation, StringComparer.Ordinal))
            throw new ArgumentOutOfRangeException(nameof(mutation), mutation, "Unknown wire mutation.");

        var root = JsonNode.Parse(payload) as JsonObject
            ?? throw new ArgumentException("A provider matrix base must be a JSON object.", nameof(payload));
        var before = root.DeepClone();
        var (parent, member) = ResolveProperty(root, memberPointer);
        if (!parent.TryGetPropertyValue(member, out var value))
            throw new ArgumentException("The member pointer must name an existing property.", nameof(memberPointer));

        JsonNode? result = root;
        switch (mutation)
        {
            case "unknown-sibling":
                if (parent.ContainsKey("matrix_unknown"))
                    throw new ArgumentException("The base already contains the future sibling.", nameof(payload));
                parent["matrix_unknown"] = new JsonObject { ["nested"] = new JsonArray(1, null) };
                break;
            case "absent":
                parent.Remove(member);
                break;
            case "explicit-null":
                parent[member] = null;
                break;
            case "renamed-key":
                MoveProperty(parent, member, member + "_renamed");
                break;
            case "recased-key":
                var recased = char.IsUpper(member[0])
                    ? char.ToLowerInvariant(member[0]) + member[1..]
                    : char.ToUpperInvariant(member[0]) + member[1..];
                MoveProperty(parent, member, recased);
                break;
            case "wrong-scalar-type":
                parent[member] = value is JsonValue scalar && scalar.TryGetValue<string>(out _)
                    ? JsonValue.Create(123)
                    : JsonValue.Create("matrix_wrong_scalar");
                break;
            case "wrong-shape":
                parent[member] = value is JsonObject ? new JsonArray() : new JsonObject();
                break;
            case "empty-object":
                result = new JsonObject();
                break;
            case "empty-array":
                result = new JsonArray();
                break;
            case "null-collection-element":
                parent[member] = new JsonArray { null };
                break;
            case "null-dictionary-value":
                parent[member] = new JsonObject { ["matrix_null"] = null };
                break;
            case "root-null":
                result = null;
                break;
        }

        if (JsonNode.DeepEquals(before, result))
            throw new InvalidOperationException("The matrix base makes this mutation a no-op.");
        return result?.ToJsonString() ?? "null";
    }

    private static void MoveProperty(JsonObject parent, string member, string replacement)
    {
        if (string.Equals(member, replacement, StringComparison.Ordinal) || parent.ContainsKey(replacement))
            throw new ArgumentException("The replacement key must be distinct and absent from the base.", nameof(replacement));
        var value = parent[member];
        parent.Remove(member);
        parent[replacement] = value;
    }

    private static (JsonObject Parent, string Member) ResolveProperty(JsonObject root, string pointer)
    {
        if (!pointer.StartsWith('/'))
            throw new ArgumentException("A member pointer must start with '/'.", nameof(pointer));
        var segments = pointer[1..].Split('/').Select(segment => segment
            .Replace("~1", "/", StringComparison.Ordinal)
            .Replace("~0", "~", StringComparison.Ordinal)).ToArray();
        JsonNode? current = root;
        foreach (var segment in segments[..^1])
        {
            current = current switch
            {
                JsonObject obj when obj.TryGetPropertyValue(segment, out var child) => child,
                JsonArray array when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    && index >= 0 && index < array.Count => array[index],
                _ => throw new ArgumentException("The member pointer does not resolve in the base.", nameof(pointer))
            };
        }

        if (current is not JsonObject parent || segments[^1].Length == 0)
            throw new ArgumentException("The member pointer must end at a named object property.", nameof(pointer));
        return (parent, segments[^1]);
    }
}
