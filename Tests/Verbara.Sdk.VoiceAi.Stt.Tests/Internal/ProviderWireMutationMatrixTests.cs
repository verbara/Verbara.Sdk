using System.Text.Json.Nodes;
using FluentAssertions;
using Verbara.Sdk.VoiceAi.Tests.Shared;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Internal;

public sealed class ProviderWireMutationMatrixTests
{
    [Fact]
    public void Rows_ShouldContainAllTwelveNamedMutations_WhenEnumerated()
    {
        string[] expected =
        [
            "unknown-sibling", "absent", "explicit-null", "renamed-key", "recased-key",
            "wrong-scalar-type", "wrong-shape", "empty-object", "empty-array",
            "null-collection-element", "null-dictionary-value", "root-null"
        ];

        ProviderWireMutationMatrix.Names.Should().Equal(expected);
        ProviderWireMutationMatrix.Rows().Select(row => row.Single()).Should().Equal(expected);
    }

    public static IEnumerable<object[]> WireMutations()
    {
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unknown-sibling"] = "{\"text\":\"hello\",\"keep\":true,\"matrix_unknown\":{\"nested\":[1,null]}}",
            ["absent"] = "{\"keep\":true}",
            ["explicit-null"] = "{\"text\":null,\"keep\":true}",
            ["renamed-key"] = "{\"text_renamed\":\"hello\",\"keep\":true}",
            ["recased-key"] = "{\"Text\":\"hello\",\"keep\":true}",
            ["wrong-scalar-type"] = "{\"text\":123,\"keep\":true}",
            ["wrong-shape"] = "{\"text\":{},\"keep\":true}",
            ["empty-object"] = "{}",
            ["empty-array"] = "[]",
            ["null-collection-element"] = "{\"text\":[null],\"keep\":true}",
            ["null-dictionary-value"] = "{\"text\":{\"matrix_null\":null},\"keep\":true}",
            ["root-null"] = "null",
        };
        return ProviderWireMutationMatrix.Rows().Select(row => new object[] { row[0], expected[(string)row[0]] });
    }

    [Theory]
    [MemberData(nameof(WireMutations))]
    public void Apply_ShouldPerformTheNamedWireChange_WhenGivenAnObjectMember(string mutation, string expected)
    {
        const string payload = "{\"text\":\"hello\",\"keep\":true}";

        var mutated = ProviderWireMutationMatrix.Apply(payload, mutation, "/text");

        JsonNode.DeepEquals(JsonNode.Parse(mutated), JsonNode.Parse(expected)).Should().BeTrue();
        JsonNode.DeepEquals(JsonNode.Parse(mutated), JsonNode.Parse(payload)).Should().BeFalse();
    }

    [Fact]
    public void Apply_ShouldResolveNestedArrayMembers_WhenPointerNamesOne()
    {
        var mutated = ProviderWireMutationMatrix.Apply(
            "{\"outer\":{\"words\":[{\"text\":\"hello\",\"keep\":true}]}}", "absent", "/outer/words/0/text");

        JsonNode.DeepEquals(JsonNode.Parse(mutated),
            JsonNode.Parse("{\"outer\":{\"words\":[{\"keep\":true}]}}")).Should().BeTrue();
    }

    [Theory]
    [InlineData("{\"text\":null}", "explicit-null", "/text")]
    [InlineData("{\"text\":\"hello\",\"Text\":\"other\"}", "recased-key", "/text")]
    [InlineData("{\"text\":\"hello\",\"text_renamed\":\"other\"}", "renamed-key", "/text")]
    [InlineData("{\"text\":\"hello\"}", "absent", "/missing")]
    [InlineData("{\"text\":\"hello\"}", "absent", "text")]
    [InlineData("{\"text\":\"hello\"}", "not-a-mutation", "/text")]
    public void Apply_ShouldRejectAnInvalidFixture_WhenTheMutationCannotExerciseItsNamedChange(
        string payload, string mutation, string memberPath)
    {
        var act = () => ProviderWireMutationMatrix.Apply(payload, mutation, memberPath);

        act.Should().Throw<Exception>().Where(exception => exception is ArgumentException || exception is InvalidOperationException);
    }
}
