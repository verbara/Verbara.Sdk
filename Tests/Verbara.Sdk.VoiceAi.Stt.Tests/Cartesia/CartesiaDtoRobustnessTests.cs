using System.Globalization;
using FluentAssertions;
using Verbara.Sdk.VoiceAi.Stt.Internal;
using Verbara.Sdk.VoiceAi.Stt.Tests.Internal;
using Verbara.Sdk.VoiceAi.Tests.Shared;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Cartesia;

public sealed class CartesiaDtoRobustnessTests
{
    // Recorded reply bytes with redacted values; provenance sidecars classify these fixtures as recorded.
    // Nested DTOs use the corresponding object fragment of those same bytes.
    // Null collection elements are allowed by System.Text.Json; null dictionary rows test wrong object shapes.
    public static IEnumerable<object[]> WireMutations() => ProviderWireMutationMatrix.Rows();

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenCartesiaSttTranscriptMessageWireIsMutated(string mutation)
    {
        // Presence policy is fixed from the documented provider contract scope; it is never inferred from this parser.
        var expected = mutation switch
        {
            "unknown-sibling" => "preserve",
            "absent" => "default-documented",
            "explicit-null" => "explicit-null",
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
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("cartesia-stt/transcript-frame-final.json"),
            "text", mutation, expected, SttJsonReadOptions.For<CartesiaSttTranscriptMessage>.TypeInfo,
            reply => reply.Text, string.Empty);
        assertPolicy.Should().NotThrow();
    }
}
