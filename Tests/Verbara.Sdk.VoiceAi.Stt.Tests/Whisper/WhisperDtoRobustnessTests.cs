using System.Globalization;
using FluentAssertions;
using Verbara.Sdk.VoiceAi.Stt.Internal;
using Verbara.Sdk.VoiceAi.Stt.Tests.Internal;
using Verbara.Sdk.VoiceAi.Tests.Shared;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Whisper;

public sealed class WhisperDtoRobustnessTests
{
    // Recorded reply bytes with redacted values; provenance sidecars classify these fixtures as recorded.
    // Nested DTOs use the corresponding object fragment of those same bytes.
    // Null collection elements are allowed by System.Text.Json; null dictionary rows test wrong object shapes.
    public static IEnumerable<object[]> WireMutations() => ProviderWireMutationMatrix.Rows();

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenWhisperTranscriptionResponseWireIsMutated(string mutation)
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
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("openai-whisper/transcribe-short-es-co.json"),
            "text", mutation, expected, SttJsonReadOptions.For<WhisperTranscriptionResponse>.TypeInfo,
            reply => reply.Text, string.Empty);
        assertPolicy.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenAzureWhisperWireIsMutated(string mutation)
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
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("azure-openai-whisper/transcribe-short-es-co.json"),
            "text", mutation, expected, SttJsonReadOptions.For<WhisperTranscriptionResponse>.TypeInfo,
            reply => reply.Text, string.Empty);
        assertPolicy.Should().NotThrow();
    }
}
