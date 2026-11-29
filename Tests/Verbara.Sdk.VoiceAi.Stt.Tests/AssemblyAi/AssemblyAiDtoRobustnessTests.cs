using System.Globalization;
using FluentAssertions;
using Verbara.Sdk.VoiceAi.Stt.Internal;
using Verbara.Sdk.VoiceAi.Stt.Tests.Internal;
using Verbara.Sdk.VoiceAi.Tests.Shared;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.AssemblyAi;

public sealed class AssemblyAiDtoRobustnessTests
{
    // Hand-authored fixtures: provenance sidecars classify these reply bytes as synthetic, not captured vendor traffic.
    // Nullable init members are constructor-bound with a null decode default; the recognizer coalesces absent text to empty.
    // No licensed presence/default contract is established for this provider.
    // Nested DTOs use the corresponding object fragment of those same bytes.
    // Null collection elements are allowed by System.Text.Json; null dictionary rows test wrong object shapes.
    public static IEnumerable<object[]> WireMutations() => ProviderWireMutationMatrix.Rows();

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenAssemblyAiTurnMessageWireIsMutated(string mutation)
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
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("assemblyai-stt/turn-frame-final.json"),
            "transcript", mutation, expected, SttJsonReadOptions.For<AssemblyAiTurnMessage>.TypeInfo,
            reply => reply.Transcript, null);
        assertPolicy.Should().NotThrow();
    }
}
