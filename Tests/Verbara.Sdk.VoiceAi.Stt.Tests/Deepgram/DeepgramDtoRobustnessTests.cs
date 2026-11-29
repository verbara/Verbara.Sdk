using System.Globalization;
using FluentAssertions;
using Verbara.Sdk.VoiceAi.Stt.Internal;
using Verbara.Sdk.VoiceAi.Stt.Tests.Internal;
using Verbara.Sdk.VoiceAi.Tests.Shared;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Deepgram;

public sealed class DeepgramDtoRobustnessTests
{
    // Hand-authored fixtures: provenance sidecars classify these reply bytes as synthetic, not captured vendor traffic.
    // Nested DTOs use the corresponding object fragment of those same bytes.
    // Null collection elements are allowed by System.Text.Json; null dictionary rows test wrong object shapes.
    public static IEnumerable<object[]> WireMutations() => ProviderWireMutationMatrix.Rows();

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenDeepgramResultMessageWireIsMutated(string mutation)
    {
        // Presence policy is fixed from the documented provider contract scope; it is never inferred from this parser.
        var expected = mutation switch
        {
            "unknown-sibling" => "preserve",
            "absent" => "default-documented",
            "explicit-null" => "reject",
            "renamed-key" => "default-documented",
            "recased-key" => "default-documented",
            "wrong-scalar-type" => "reject",
            "wrong-shape" => "reject",
            "empty-object" => "default-documented",
            "empty-array" => "reject",
            "null-collection-element" => "reject",
            "null-dictionary-value" => "reject",
            "root-null" => "root-null",
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("deepgram-stt/results-frame-final.json"),
            "type", mutation, expected, SttJsonReadOptions.For<DeepgramResultMessage>.TypeInfo,
            reply => reply.Type, string.Empty);
        assertPolicy.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenDeepgramChannelWireIsMutated(string mutation)
    {
        // Presence policy is fixed from the documented provider contract scope; it is never inferred from this parser.
        var expected = mutation switch
        {
            "unknown-sibling" => "preserve",
            "absent" => "reject",
            "explicit-null" => "explicit-null",
            "renamed-key" => "reject",
            "recased-key" => "reject",
            "wrong-scalar-type" => "reject",
            "wrong-shape" => "reject",
            "empty-object" => "reject",
            "empty-array" => "reject",
            "null-collection-element" => "null-element",
            "null-dictionary-value" => "reject",
            "root-null" => "root-null",
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("deepgram-stt/results-frame-final.json", "channel"),
            "alternatives", mutation, expected, SttJsonReadOptions.For<DeepgramChannel>.TypeInfo,
            reply => reply.Alternatives?.Length.ToString(CultureInfo.InvariantCulture), null, collection: true,
            assertNullElement: reply => reply.Alternatives!.Should().ContainSingle().Which.Should().BeNull());
        assertPolicy.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenDeepgramAlternativeWireIsMutated(string mutation)
    {
        // Presence policy is fixed from the documented provider contract scope; it is never inferred from this parser.
        var expected = mutation switch
        {
            "unknown-sibling" => "preserve",
            "absent" => "reject",
            "explicit-null" => "reject",
            "renamed-key" => "reject",
            "recased-key" => "reject",
            "wrong-scalar-type" => "reject",
            "wrong-shape" => "reject",
            "empty-object" => "reject",
            "empty-array" => "reject",
            "null-collection-element" => "reject",
            "null-dictionary-value" => "reject",
            "root-null" => "root-null",
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("deepgram-stt/results-frame-final.json", "channel", "alternatives", "0"),
            "transcript", mutation, expected, SttJsonReadOptions.For<DeepgramAlternative>.TypeInfo,
            reply => reply.Transcript, string.Empty);
        assertPolicy.Should().NotThrow();
    }
}
