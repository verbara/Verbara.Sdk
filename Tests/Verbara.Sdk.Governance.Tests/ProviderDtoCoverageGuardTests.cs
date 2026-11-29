namespace Verbara.Sdk.Governance.Tests;

/// <summary>Names reachable provider replies in matrix theories; parser behavior belongs to those theories.</summary>
public sealed class ProviderDtoCoverageGuardTests
{
    // 116 product C# files in the VoiceAi packages when introduced; leave room for consolidation.
    private const int MinimumScannedFiles = 80;
    private const string Package = "Verbara.Sdk.VoiceAi.Stt";
    private const string DeclarationPath = "src/" + Package + "/Internal/Replies.cs";
    private const string MatrixPath = "Tests/" + Package + ".Tests/Whisper/WhisperDtoRobustnessTests.cs";
    private const string ReplyDeclaration = "class Reply { public Nested? Value { get; set; } }\nclass Nested { public string Text { get; set; } }";
    private const string Matrix = """
        class Cases {
            static object[] Rows() => [typeof(Nested), ProviderWireMutationMatrix.Rows()];
            [Theory, MemberData(nameof(Rows))]
            void Mutate() { JsonSerializer.Deserialize<Reply>(payload, info); }
        }
        """;

    [Fact]
    public void Guard_ShouldCoverEveryReachableReply_WhenWalkingProviderSources()
    {
        var (sources, tests) = ReadTree();

        var violations = ProviderDtoCoverageScanner.Scan(sources, tests);

        violations.Should().BeEmpty(string.Join("\n", violations.Select(violation =>
            $"{violation.Path}:{violation.Line}: {violation.Type}: {violation.Detail}")));
    }

    [Fact]
    public void Guard_ShouldScanManyFiles_WhenWalkingProviderSources()
    {
        var (sources, _) = ReadTree();

        sources.Count.Should().BeGreaterThan(MinimumScannedFiles,
            "a broken source locator must not make the coverage guard falsely green");
    }

    [Fact]
    public void Guard_ShouldDiscoverManyReplyTypes_WhenNoCoverageIsSupplied()
    {
        var (sources, _) = ReadTree();

        var uncovered = ProviderDtoCoverageScanner.Scan(sources, new Dictionary<string, string>());

        // 26 reply types at introduction. This also detects a broken root/context syntax locator.
        uncovered.Select(violation => (violation.Path, violation.Type)).Distinct().Count().Should().BeGreaterThan(20);
    }

    [Fact]
    public void Scan_ShouldReportTypeFileAndOneBasedLine_WhenNestedReplyHasNoMatrix()
    {
        var violations = ProviderDtoCoverageScanner.Scan(Sources(), new Dictionary<string, string>());

        var nested = violations.Should().ContainSingle(violation => violation.Type == "Nested").Subject;
        nested.Path.Should().Be(DeclarationPath);
        nested.Line.Should().Be(2);
        nested.Detail.Should().Contain("proves a matrix test names the type, not what the parser does");
        violations.Should().HaveCount(2);
    }

    [Fact]
    public void Scan_ShouldFollowNullableArraysCollectionsAndCycles_WhenNestedTypesAreNotRegistered()
    {
        const string declarations = """
            class Reply { public List<Branch?[]>? Values { get; set; } }
            class Branch { public Dictionary<string, Leaf?>? Entries { get; set; } }
            class Leaf { public Reply? Parent { get; set; } }
            """;

        var violations = ProviderDtoCoverageScanner.Scan(Sources(declarations), new Dictionary<string, string>());

        violations.Select(violation => violation.Type).Should().BeEquivalentTo("Reply", "Branch", "Leaf");
    }

    [Fact]
    public void Scan_ShouldFollowInheritedProperties_WhenAReplyUsesABaseType()
    {
        const string declarations = "class Reply : BaseReply {}\nclass BaseReply { public Nested Value { get; set; } }\nclass Nested {}";

        var violations = ProviderDtoCoverageScanner.Scan(Sources(declarations), new Dictionary<string, string>());

        violations.Select(violation => violation.Type).Should().BeEquivalentTo("Reply", "BaseReply", "Nested");
    }

    [Fact]
    public void Scan_ShouldIgnoreSendOnlyRegistrations_WhenTheyAreNotDeserializeRoots()
    {
        var sources = Sources("class Reply {}\nclass Outbound { public OutboundNested Value { get; set; } }\nclass OutboundNested {}");
        sources["src/" + Package + "/Internal/Context.cs"] += "\n[JsonSerializable(typeof(Outbound))] partial class SendContext : JsonSerializerContext {}";
        sources["src/" + Package + "/Whisper/Recognizer.cs"] += "\nclass Sender { void Send() => JsonSerializer.Serialize(value, Context.Default.Outbound); }";

        var violations = ProviderDtoCoverageScanner.Scan(sources, new Dictionary<string, string>());

        violations.Should().ContainSingle().Which.Type.Should().Be("Reply");
    }

    [Theory]
    [InlineData("Verbara.Sdk.Ami")]
    [InlineData("Verbara.Sdk.Ari")]
    [InlineData("Verbara.Sdk.Agi")]
    [InlineData("Verbara.Sdk.Sessions")]
    [InlineData("Verbara.Sdk.VoiceAix")]
    public void Scan_ShouldIgnoreNonProviderPackages_WhenTheirContextsDeserializeReplies(string package)
    {
        var sources = Sources().ToDictionary(pair => pair.Key.Replace(Package, package, StringComparison.Ordinal), pair => pair.Value);

        ProviderDtoCoverageScanner.Scan(sources, new Dictionary<string, string>()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("// JsonSerializer.Deserialize(json, ReadOptions.For<Reply>.TypeInfo);")]
    [InlineData("/// <summary>JsonSerializer.Deserialize(json, ReadOptions.For<Reply>.TypeInfo);</summary>\nclass Empty {}")]
    [InlineData("class Empty { string Text = \"JsonSerializer.Deserialize(json, ReadOptions.For<Reply>.TypeInfo)\"; }")]
    public void Scan_ShouldIgnoreProseDeserializeCalls_WhenNoActualRootExists(string decoder)
    {
        var sources = Sources();
        sources["src/" + Package + "/Whisper/Recognizer.cs"] = decoder;

        ProviderDtoCoverageScanner.Scan(sources, new Dictionary<string, string>()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("// [JsonSerializable(typeof(Reply))] class Context : JsonSerializerContext {}")]
    [InlineData("/// <summary>[JsonSerializable(typeof(Reply))] class Context : JsonSerializerContext {}</summary>\nclass Empty {}")]
    [InlineData("class Empty { string Text = \"[JsonSerializable(typeof(Reply))] class Context : JsonSerializerContext {}\"; }")]
    public void Scan_ShouldIgnoreProseRegistrations_WhenNoActualProviderContextExists(string context)
    {
        var sources = Sources();
        sources["src/" + Package + "/Internal/Context.cs"] = context;

        ProviderDtoCoverageScanner.Scan(sources, new Dictionary<string, string>()).Should().BeEmpty();
    }

    [Fact]
    public void Scan_ShouldAcceptTypeNames_WhenARealMatrixTheoryAndItsDataNameTheClosure()
    {
        ProviderDtoCoverageScanner.Scan(Sources(), Tests(Matrix)).Should().BeEmpty();
    }

    [Fact]
    public void Scan_ShouldFollowMemberDataMethod_WhenItsNameIsAStringArgument()
    {
        var matrix = Matrix.Replace("MemberData(nameof(Rows))", "MemberData(\"Rows\")", StringComparison.Ordinal);

        ProviderDtoCoverageScanner.Scan(Sources(), Tests(matrix)).Should().BeEmpty();
    }

    [Fact]
    public void Scan_ShouldFollowHelpers_WhenTheTheoryCallsThem()
    {
        const string matrix = """
            class Cases {
                [Theory] void Mutate() { Run<Reply>(); }
                void Run<T>() { ProviderWireMutationMatrix.Apply(json, mutation, pointer); Read<Nested>(); }
            }
            """;

        ProviderDtoCoverageScanner.Scan(Sources(), Tests(matrix)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("// typeof(Reply); typeof(Nested)")]
    [InlineData("/// <summary>typeof(Reply); typeof(Nested)</summary>")]
    [InlineData("string prose = \"typeof(Reply); typeof(Nested)\";")]
    public void Scan_ShouldRejectProseCoverage_WhenTheMatrixDoesNotNameTheTypes(string prose)
    {
        var matrix = "class Cases { [Theory] void Mutate() { ProviderWireMutationMatrix.Apply(json, row, pointer);\n" + prose + "\n} }";

        ProviderDtoCoverageScanner.Scan(Sources(), Tests(matrix)).Should().HaveCount(2);
    }

    [Fact]
    public void Scan_ShouldRejectUncalledTypeMentions_WhenTheyAreOutsideTheMatrixTheory()
    {
        const string matrix = """
            class Cases {
                object Unused() => (typeof(Reply), typeof(Nested));
                [Theory] void Mutate() { ProviderWireMutationMatrix.Apply(json, row, pointer); }
            }
            """;

        ProviderDtoCoverageScanner.Scan(Sources(), Tests(matrix)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("Fact")]
    [InlineData("NotATheory")]
    public void Scan_ShouldRejectOtherTestKinds_WhenTheyMentionMatrixTypes(string attribute)
    {
        var matrix = Matrix.Replace("Theory", attribute, StringComparison.Ordinal);

        ProviderDtoCoverageScanner.Scan(Sources(), Tests(matrix)).Should().HaveCount(2);
    }

    [Fact]
    public void Scan_ShouldRejectNonMatrixTheories_WhenTheyOnlyMentionTheTypes()
    {
        var matrix = Matrix.Replace("ProviderWireMutationMatrix.Rows()", "Other.Rows()", StringComparison.Ordinal);

        ProviderDtoCoverageScanner.Scan(Sources(), Tests(matrix)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("Tests/Verbara.Sdk.VoiceAi.Stt.Tests/Deepgram/DeepgramDtoRobustnessTests.cs")]
    [InlineData("Tests/Verbara.Sdk.VoiceAi.Stt.Tests/Whisper/OrdinaryTests.cs")]
    [InlineData("Tests/Verbara.Sdk.VoiceAi.Tts.Tests/Whisper/WhisperDtoRobustnessTests.cs")]
    public void Scan_ShouldRejectCoverageFromOtherProviders_WhenTheFileDoesNotBelongToTheDecode(string path)
    {
        ProviderDtoCoverageScanner.Scan(Sources(), new Dictionary<string, string> { [path] = Matrix }).Should().HaveCount(2);
    }

    [Fact]
    public void Scan_ShouldUseExistingRealtimeSerializationFile_WhenScanningRealtime()
    {
        const string package = "Verbara.Sdk.VoiceAi.OpenAiRealtime";
        var sources = Sources().ToDictionary(pair => pair.Key.Replace(Package, package, StringComparison.Ordinal), pair => pair.Value);
        var tests = new Dictionary<string, string>
        {
            ["Tests/" + package + ".Tests/Internal/RealtimeMessageSerializationTests.cs"] = Matrix,
        };

        ProviderDtoCoverageScanner.Scan(sources, tests).Should().BeEmpty();
    }

    [Fact]
    public void Scan_ShouldRecognizeContextMetadataAndGenericCalls_WhenTheyNameRegisteredRoots()
    {
        var sources = Sources();
        sources["src/" + Package + "/Whisper/Recognizer.cs"] = """
            class Reader {
                void Read() { JsonSerializer.Deserialize<Reply>(json, options); JsonSerializer.DeserializeAsync(stream, Context.Default.Reply); }
            }
            """;

        ProviderDtoCoverageScanner.Scan(sources, new Dictionary<string, string>()).Should().HaveCount(2);
    }

    [Fact]
    public void Scan_ShouldRejectNullSources_WhenCalled()
    {
        var act = () => ProviderDtoCoverageScanner.Scan(null!, new Dictionary<string, string>());

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("sources");
    }

    [Fact]
    public void Scan_ShouldRejectNullTests_WhenCalled()
    {
        var act = () => ProviderDtoCoverageScanner.Scan(Sources(), null!);

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("tests");
    }

    [Fact]
    public void IsInScope_ShouldRejectNullPath_WhenCalled()
    {
        var act = () => ProviderDtoCoverageScanner.IsInScope(null!);

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("path");
    }

    private static Dictionary<string, string> Sources(string declarations = ReplyDeclaration) => new()
    {
        [DeclarationPath] = declarations,
        ["src/" + Package + "/Internal/Context.cs"] = "[JsonSerializable(typeof(Reply))] partial class Context : JsonSerializerContext {}",
        ["src/" + Package + "/Whisper/Recognizer.cs"] = "class Reader { void Read() => JsonSerializer.Deserialize(json, SttJsonReadOptions.For<Reply>.TypeInfo); }",
    };

    private static Dictionary<string, string> Tests(string source) => new() { [MatrixPath] = source };

    private static (Dictionary<string, string> Sources, Dictionary<string, string> Tests) ReadTree()
    {
        var root = Directory.GetParent(SrcTreeSource.SrcRoot())!.FullName;
        var sources = SrcTreeSource.EnumerateSrcSources()
            .Select(file => (Path: Relative(file), Source: File.ReadAllText(file)))
            .Where(file => ProviderDtoCoverageScanner.IsInScope(file.Path))
            .ToDictionary(file => file.Path, file => file.Source, StringComparer.Ordinal);
        var tests = TestTreeSource.EnumerateTestSources()
            .Select(file => (Path: Relative(file), Source: File.ReadAllText(file)))
            .Where(file => file.Path.EndsWith("DtoRobustnessTests.cs", StringComparison.Ordinal)
                || file.Path.EndsWith("/Internal/RealtimeMessageSerializationTests.cs", StringComparison.Ordinal))
            .ToDictionary(file => file.Path, file => file.Source, StringComparer.Ordinal);
        return (sources, tests);

        string Relative(string file) => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
    }
}
