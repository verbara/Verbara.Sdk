using System.Text.Json;
using FluentAssertions;
using Verbara.Sdk.TestInfrastructure.Http;
using Verbara.Sdk.VoiceAi.Tests.Shared;
using Verbara.Sdk.VoiceAi.Tts.Internal;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Tts.Tests.Deepgram;

/// <summary>Wire mutations of a hand-authored reply fixture, through the shipped strict read metadata.</summary>
public sealed class DeepgramDtoRobustnessTests
{
    // Hand-authored base (provenance class: synthetic): Recordings/deepgram-tts/metadata-frame.json; its sidecar records schema authority and fixture limits.
    // Nested branch fields stay absent on this union; even its discriminator has no universal presence fence.
    // This DTO has only scalar members: null collection/dictionary rows therefore assert wrong-shape rejection,
    // not collection-element non-nullability (which System.Text.Json does not enforce).
    public static IEnumerable<object[]> WireMutations()
    {
        // Expected policy is fixed here, independently of deserialization. The shared definition supplies every row.
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unknown-sibling"] = "preserve",
            ["absent"] = "default-documented",
            ["explicit-null"] = "default-documented",
            ["renamed-key"] = "default-documented",
            ["recased-key"] = "default-documented",
            ["wrong-scalar-type"] = "reject",
            ["wrong-shape"] = "reject",
            ["empty-object"] = "default-documented",
            ["empty-array"] = "reject",
            ["null-collection-element"] = "reject",
            ["null-dictionary-value"] = "reject",
            ["root-null"] = "root-null"
        };
        return ProviderWireMutationMatrix.Rows().Select(row => new object[] { row[0], expected[(string)row[0]] });
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorDocumentedPolicy_WhenFixtureDeepgramTtsServerMessageIsMutated(string mutation, string expected)
    {
        var fixture = ProviderRecordings.Locate().ReadText("deepgram-tts/metadata-frame.json");
        var mutated = ProviderWireMutationMatrix.Apply(fixture, mutation, "/type");
        var info = TtsJsonReadOptions.For<DeepgramTtsServerMessage>.TypeInfo;
        if (expected == "reject")
        {
            var act = () => JsonSerializer.Deserialize(mutated, info);
            act.Should().Throw<JsonException>();
            return;
        }

        var reply = JsonSerializer.Deserialize(mutated, info);
        if (expected == "root-null")
        {
            reply.Should().BeNull("root null is a documented serializer limitation, not a non-nullable member");
            return;
        }

        reply.Should().NotBeNull();
        if (expected == "preserve")
        {
            using var original = JsonDocument.Parse(fixture);
            reply!.Type.Should().Be(original.RootElement.GetProperty("type").GetString(),
                "unknown siblings must preserve the fixture's exact member value");
        }
        else
        {
            expected.Should().Be("default-documented");
            reply!.Type.Should().BeNull("presence is deliberately unfenced and the nullable member defaults to null");
        }
    }
}
