using System.Globalization;
using FluentAssertions;
using Verbara.Sdk.VoiceAi.Stt.Internal;
using Verbara.Sdk.VoiceAi.Stt.Tests.Internal;
using Verbara.Sdk.VoiceAi.Tests.Shared;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Google;

public sealed class GoogleDtoRobustnessTests
{
    // Recorded reply bytes with redacted values; provenance sidecars classify these fixtures as recorded.
    // Nested DTOs use the corresponding object fragment of those same bytes.
    // Null collection elements are allowed by System.Text.Json; null dictionary rows test wrong object shapes.
    public static IEnumerable<object[]> WireMutations() => ProviderWireMutationMatrix.Rows();

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenGoogleSpeechResponseWireIsMutated(string mutation)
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
            "null-collection-element" => "null-element",
            "null-dictionary-value" => "reject",
            "root-null" => "root-null",
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("google-stt/transcribe-short-es-co.json"),
            "results", mutation, expected, SttJsonReadOptions.For<GoogleSpeechResponse>.TypeInfo,
            reply => reply.Results?.Length.ToString(CultureInfo.InvariantCulture), null, collection: true,
            assertNullElement: reply => reply.Results!.Should().ContainSingle().Which.Should().BeNull());
        assertPolicy.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenGoogleSpeechResultWireIsMutated(string mutation)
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
            "null-collection-element" => "null-element",
            "null-dictionary-value" => "reject",
            "root-null" => "root-null",
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("google-stt/transcribe-short-es-co.json", "results", "0"),
            "alternatives", mutation, expected, SttJsonReadOptions.For<GoogleSpeechResult>.TypeInfo,
            reply => reply.Alternatives?.Length.ToString(CultureInfo.InvariantCulture), null, collection: true,
            assertNullElement: reply => reply.Alternatives!.Should().ContainSingle().Which.Should().BeNull());
        assertPolicy.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenGoogleSpeechAlternativeWireIsMutated(string mutation)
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
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("google-stt/transcribe-short-es-co.json", "results", "0", "alternatives", "0"),
            "transcript", mutation, expected, SttJsonReadOptions.For<GoogleSpeechAlternative>.TypeInfo,
            reply => reply.Transcript, string.Empty);
        assertPolicy.Should().NotThrow();
    }
}
