using System.Globalization;
using FluentAssertions;
using Verbara.Sdk.VoiceAi.Stt.Internal;
using Verbara.Sdk.VoiceAi.Stt.Tests.Internal;
using Verbara.Sdk.VoiceAi.Tests.Shared;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Speechmatics;

public sealed class SpeechmaticsDtoRobustnessTests
{
    // Hand-authored fixtures: provenance sidecars classify these reply bytes as synthetic, not captured vendor traffic.
    // Nested DTOs use the corresponding object fragment of those same bytes.
    // Null collection elements are allowed by System.Text.Json; null dictionary rows test wrong object shapes.
    public static IEnumerable<object[]> WireMutations() => ProviderWireMutationMatrix.Rows();

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenSpeechmaticsRecognitionStartedMessageWireIsMutated(string mutation)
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
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("speechmatics-stt/recognition-started-frame.json"),
            "message", mutation, expected, SttJsonReadOptions.For<SpeechmaticsRecognitionStartedMessage>.TypeInfo,
            reply => reply.Message, string.Empty);
        assertPolicy.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenSpeechmaticsLanguagePackInfoWireIsMutated(string mutation)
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
            "null-collection-element" => "reject",
            "null-dictionary-value" => "reject",
            "root-null" => "root-null",
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("speechmatics-stt/recognition-started-frame.json", "language_pack_info"),
            "word_delimiter", mutation, expected, SttJsonReadOptions.For<SpeechmaticsLanguagePackInfo>.TypeInfo,
            reply => reply.WordDelimiter, null);
        assertPolicy.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenSpeechmaticsTranscriptMetadataWireIsMutated(string mutation)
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
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("speechmatics-stt/add-transcript-frame.json", "metadata"),
            "transcript", mutation, expected, SttJsonReadOptions.For<SpeechmaticsTranscriptMetadata>.TypeInfo,
            reply => reply.Transcript, null);
        assertPolicy.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenSpeechmaticsTranscriptMessageWireIsMutated(string mutation)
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
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("speechmatics-stt/add-transcript-frame.json"),
            "results", mutation, expected, SttJsonReadOptions.For<SpeechmaticsTranscriptMessage>.TypeInfo,
            reply => reply.Results?.Length.ToString(CultureInfo.InvariantCulture), null, collection: true,
            assertNullElement: reply => reply.Results!.Should().ContainSingle().Which.Should().BeNull());
        assertPolicy.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenSpeechmaticsResultWireIsMutated(string mutation)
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
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("speechmatics-stt/add-transcript-frame.json", "results", "0"),
            "alternatives", mutation, expected, SttJsonReadOptions.For<SpeechmaticsResult>.TypeInfo,
            reply => reply.Alternatives?.Length.ToString(CultureInfo.InvariantCulture), null, collection: true,
            assertNullElement: reply => reply.Alternatives!.Should().ContainSingle().Which.Should().BeNull());
        assertPolicy.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Deserialize_ShouldHonorContractPolicy_WhenSpeechmaticsAlternativeWireIsMutated(string mutation)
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
        Action assertPolicy = () => SttDtoMutationAssertions.Check(SttDtoMutationAssertions.Fixture("speechmatics-stt/add-transcript-frame.json", "results", "0", "alternatives", "0"),
            "content", mutation, expected, SttJsonReadOptions.For<SpeechmaticsAlternative>.TypeInfo,
            reply => reply.Content, string.Empty);
        assertPolicy.Should().NotThrow();
    }
}
