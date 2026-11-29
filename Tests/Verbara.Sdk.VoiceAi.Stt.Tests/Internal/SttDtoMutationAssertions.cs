using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using FluentAssertions;
using Verbara.Sdk.TestInfrastructure.Http;
using Verbara.Sdk.VoiceAi.Tests.Shared;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Internal;

/// <summary>Assertions for fixed provider policies; expected outcomes are supplied by each provider theory.</summary>
internal static class SttDtoMutationAssertions
{
    internal static string Fixture(string relativePath, params string[] segments)
    {
        var bytes = ProviderRecordings.Locate().ReadText(relativePath);
        if (segments.Length == 0) return bytes;
        JsonNode? node = JsonNode.Parse(bytes);
        foreach (var segment in segments)
            node = node is JsonArray array ? array[int.Parse(segment, CultureInfo.InvariantCulture)] : node![segment];
        return node!.ToJsonString();
    }

    internal static void Check<T>(string fixture, string member, string mutation, string expected,
        JsonTypeInfo<T> info, Func<T, string?> select, string? defaultValue,
        bool collection = false, Action<T>? assertNullElement = null) where T : class
    {
        var mutated = ProviderWireMutationMatrix.Apply(fixture, mutation, "/" + member);
        if (expected == "reject")
        {
            var act = () => JsonSerializer.Deserialize(mutated, info);
            act.Should().Throw<JsonException>();
            return;
        }

        var reply = JsonSerializer.Deserialize(mutated, info);
        if (expected == "root-null")
        {
            reply.Should().BeNull("root null remains a documented serializer limitation");
            return;
        }
        reply.Should().NotBeNull();
        switch (expected)
        {
            case "preserve":
                using (var original = JsonDocument.Parse(fixture))
                {
                    var value = original.RootElement.GetProperty(member);
                    var declared = collection ? value.GetArrayLength().ToString(CultureInfo.InvariantCulture) : value.GetString();
                    select(reply!).Should().Be(declared, "unknown siblings must preserve the original wire value");
                }
                break;
            case "default-documented":
                select(reply!).Should().Be(defaultValue, "unfenced absent members retain their documented decode default");
                break;
            case "explicit-null":
                select(reply!).Should().BeNull("the selected member explicitly permits null");
                break;
            case "null-element":
                if (assertNullElement is null)
                {
                    throw new ArgumentNullException(nameof(assertNullElement), "collection element nullability is not enforced by the serializer");
                }

                assertNullElement(reply!);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(expected), expected, "Unknown provider policy.");
        }
    }
}
