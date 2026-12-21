using System.Text.Json.Nodes;

namespace Verbara.Sdk.Governance.Tests;

/// <summary>
/// Every provider DTO, text frame the SDK sends and message kind it receives on a contracted surface is either
/// watched by a vendored contract's scope manifest or excluded with a reason. The pure function is exercised over a
/// small synthetic world for each rule, then over the real tree with one entry removed at a time, then live.
/// </summary>
public sealed class ProviderContractScopeGuardTests
{
    // 20 text-frame send sites and 51 reachable DTOs across the three provider contexts when introduced.
    private const int MinimumSendSites = 15;
    private const int MinimumReachableTypes = 40;

    // ---------------------------------------------------------------- synthetic world, one rule per case

    [Fact]
    public void Evaluate_ShouldPass_WhenEveryItemIsMappedOrExcluded()
    {
        var violations = ProviderContractScopeGuard.Evaluate(World.Build());

        violations.Should().BeEmpty(string.Join("\n", violations));
    }

    [Fact]
    public void Evaluate_ShouldPass_WhenATypeIsExcludedWithAReason()
    {
        var world = World.Build();

        ProviderContractScopeGuard.Evaluate(world).Should().NotContain(violation => violation.Contains("OtherDto", StringComparison.Ordinal));
        world.Exclusions["exclusions"]!.AsArray().Should().ContainSingle(entry => (string?)entry!["type"] == "OtherDto");
    }

    [Fact]
    public void Evaluate_ShouldFailNamingTheType_WhenAReachableTypeHasNeitherMappingNorExclusion()
    {
        var world = World.Build(reachable: [.. World.Reachable, new ContractTypeRef("NewDto", "Ctx")]);

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("NewDto").And.Contain("neither");
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenAnExclusionNamesATypeNoLongerReached()
    {
        var world = World.Build(reachable: World.Reachable.Where(type => type.Type != "OtherDto").ToArray());

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("OtherDto").And.Contain("stale");
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenAnExclusionNamesAMessageNoInventoryHolds()
    {
        var world = World.Build();
        world.Exclusions["exclusions"]!.AsArray().Add((JsonNode)Exclusion("Gone", "send", "acme-ws", "no-contract", "a reason"));

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Gone").And.Contain("stale");
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenATypeIsBothMappedAndExcluded()
    {
        var world = World.Build();
        world.Exclusions["exclusions"]!.AsArray().Add((JsonNode)TypeExclusion("HelloDto", "no-contract", "a reason"));

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("HelloDto").And.Contain("both");
    }

    [Theory]
    [InlineData("no-contract", "")]
    [InlineData("no-contract", "   ")]
    [InlineData("not-a-kind", "a reason")]
    public void Evaluate_ShouldFail_WhenAnExclusionHasAnEmptyReasonOrAnUnknownKind(string kind, string reason)
    {
        var world = World.Build();
        world.Exclusions["exclusions"]![0]!["kind"] = kind;
        world.Exclusions["exclusions"]![0]!["reason"] = reason;

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle(violation => violation.Contains("OtherDto")
            && (violation.Contains("`reason`") || violation.Contains("`kind`")));
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenAManifestPathIsAbsentFromTheNormalizedContract()
    {
        var world = World.Build();
        Subtree(world, "hello")["pointer"] = "/components/schemas/Helo";

        ProviderContractScopeGuard.Evaluate(world).Should().Contain(violation =>
            violation.Contains("/components/schemas/Helo") && violation.Contains("does not resolve"));
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenAManifestPathResolvesOnlyIntoStrippedDocumentation()
    {
        var world = World.Build();
        world.Manifests["acme"]["subtrees"]!.AsArray().Add((JsonNode)new JsonObject
        {
            ["id"] = "hello-prose", ["pointer"] = "/components/schemas/Hello/description",
        });

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("hello-prose").And.Contain("strips");
    }

    [Fact]
    public void Evaluate_ShouldPass_WhenAManifestPathNamesAPropertyCalledDescription()
    {
        var world = World.Build();
        world.Manifests["acme"]["subtrees"]!.AsArray().Add((JsonNode)new JsonObject
        {
            ["id"] = "hello-description", ["pointer"] = "/components/schemas/Hello/properties/description",
        });

        ProviderContractScopeGuard.Evaluate(world).Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenAnInventoryEntryNamesASendSiteThatNoLongerExists()
    {
        var world = World.Build(sendSites: []);

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain(World.SendFile).And.Contain("no longer exists");
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenTheScanFindsASendSiteTheInventoryOmits()
    {
        var world = World.Build(sendSites: [.. World.SendSites, new TextSendSite(World.SendFile, "Other")]);

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Other").And.Contain("no inventory entry");
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenASentMessageIsNeitherMappedNorExcluded()
    {
        var world = World.Build();
        world.Inventory["send"]![0]!["messages"]![0]!.AsObject().Remove("mapped");

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Start").And.Contain("neither");
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenAMappedSentMessageIsNotOneTheContractLists()
    {
        var world = World.Build();
        world.Inventory["send"]![0]!["messages"]![0]!["name"] = "Begin";

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Begin").And.Contain("does not list");
    }

    [Fact]
    public void Evaluate_ShouldFailNamingTheKind_WhenAContractKindHasNoInventoryEntry()
    {
        var world = World.Build();
        RemoveKind(world.Inventory, "HelloDto", "Bye");

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Bye").And.Contain("HelloDto");
    }

    [Fact]
    public void Evaluate_ShouldFailNamingTheKind_WhenADispatchedValueHasNoInventoryEntry()
    {
        var world = World.Build(dispatch: new Dictionary<string, IReadOnlySet<string>>
        {
            ["HelloDto"] = new HashSet<string>(StringComparer.Ordinal) { "Hello", "Oops" },
        });

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Oops").And.Contain("dispatch");
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenAKindTheDispatchComparesIsMarkedListed()
    {
        var world = World.Build(dispatch: new Dictionary<string, IReadOnlySet<string>>
        {
            ["HelloDto"] = new HashSet<string>(StringComparer.Ordinal) { "Hello", "Bye" },
        });

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Bye").And.Contain("listed");
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenABeyondContractExclusionNamesAMessageTheContractLists()
    {
        var world = World.Build();
        var bye = Kinds(world.Inventory, "HelloDto").Single(kind => (string?)kind!["name"] == "Bye")!.AsObject();
        bye.Remove("listed");
        world.Exclusions["exclusions"]!.AsArray().Add((JsonNode)Exclusion("Bye", "receive", "acme-ws", "beyond-contract", "a reason"));

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Bye").And.Contain("beyond-contract");
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenABeyondContractExclusionNamesASentMessageTheContractLists()
    {
        var world = World.Build();
        world.Inventory["send"]![0]!["messages"]![0]!.AsObject().Remove("mapped");
        world.Exclusions["exclusions"]!.AsArray().Add((JsonNode)Exclusion("Start", "send", "acme-ws", "beyond-contract", "a reason"));

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Start").And.Contain("beyond-contract");
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenAContractMessageHasNoDiscriminatorAndIsNotAcknowledged()
    {
        var world = World.Build();
        world.Inventory["surfaces"]!["acme-ws"]!["non_text"] = new JsonArray();

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Audio").And.Contain("non_text");
    }

    [Fact]
    public void ContractKinds_ShouldReadEveryEnumValueAndConst_WhenAMessageSharesADiscriminatorSchema()
    {
        var contract = World.Contract();
        contract["components"]!["schemas"]!["HelloType"] = new JsonObject { ["enum"] = new JsonArray("Hello", "Hi") };
        contract["components"]!["schemas"]!["Hello"]!["properties"]!["type"] = new JsonObject { ["$ref"] = "#/components/schemas/HelloType" };
        var problems = new List<string>();

        var kinds = ProviderContractScopeGuard.ContractKinds(contract, "/channels/~1ws/publish/message/oneOf", "type",
            new HashSet<string>(["Audio"], StringComparer.Ordinal), "acme-ws", problems);

        kinds.Should().BeEquivalentTo("Hello", "Hi", "Bye");
        problems.Should().BeEmpty();
    }

    [Fact]
    public void Resolve_ShouldFollowAReferenceWhoseKeyHoldsASlash_WhenTheVendorDidNotEscapeIt()
    {
        var contract = JsonNode.Parse("""{"components":{"messages":{"sub/v1.msg":{"name":"X"}}}}""")!;

        ProviderContractScopeGuard.Resolve(contract, "#/components/messages/sub/v1.msg").Should().NotBeNull();
        ProviderContractScopeGuard.Resolve(contract, "/components/messages/sub~1v1.msg").Should().NotBeNull();
        ProviderContractScopeGuard.Resolve(contract, "/components/messages/sub~1v2.msg").Should().BeNull();
    }

    // ---------------------------------------------------------------- the real tree, one entry removed at a time

    [Theory]
    [InlineData("OpenAiRealtimeBridge.cs", "sessionUpdateBytes")]
    [InlineData("DeepgramSpeechRecognizer.cs", "CloseStreamFrame")]
    [InlineData("AssemblyAiSpeechRecognizer.cs", "TerminateFrame")]
    [InlineData("CartesiaSpeechRecognizer.cs", "DoneFrame")]
    public void Evaluate_ShouldFailNamingTheSendSite_WhenItsInventoryEntryIsDropped(string file, string payload)
    {
        var world = RealWorld();
        var send = world.Inventory["send"]!.AsArray();
        var entry = send.Single(item => ((string)item!["file"]!).EndsWith("/" + file, StringComparison.Ordinal)
            && (string?)item["payload"] == payload);
        send.Remove(entry);

        ProviderContractScopeGuard.Evaluate(world).Should().Contain(violation =>
            violation.Contains(file) && violation.Contains(payload) && violation.Contains("no inventory entry"));
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenDeepgramControlMessageIsMappedForFlushOnly()
    {
        var world = RealWorld();
        var close = world.Inventory["send"]!.AsArray().SelectMany(item => item!["messages"]!.AsArray())
            .Single(message => (string?)message!["name"] == "Close")!.AsObject();
        close.Remove("mapped");

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("Close").And.Contain("deepgram-tts");
    }

    [Theory]
    [InlineData("SpeechmaticsTranscriptMessage", "Error")]
    [InlineData("DeepgramTtsServerMessage", "Metadata")]
    [InlineData("DeepgramTtsServerMessage", "Cleared")]
    [InlineData("DeepgramTtsServerMessage", "Warning")]
    [InlineData("ServerEventBase", "response.created")]
    public void Evaluate_ShouldFailNamingTheKind_WhenAReceivedKindIsDroppedWhileASiblingStaysMapped(string union, string kind)
    {
        var world = RealWorld();
        RemoveKind(world.Inventory, union, kind);

        ProviderContractScopeGuard.Evaluate(world).Should().Contain(violation =>
            violation.Contains(union) && violation.Contains($"'{kind}'") && violation.Contains("no inventory entry"));
    }

    [Fact]
    public void Evaluate_ShouldFail_WhenResponseCreatedIsMarkedListed()
    {
        var world = RealWorld();
        var created = Kinds(world.Inventory, "ServerEventBase").Single(item => (string?)item!["name"] == "response.created")!.AsObject();
        created.Remove("mapped");
        created["listed"] = true;

        ProviderContractScopeGuard.Evaluate(world).Should().ContainSingle()
            .Which.Should().Contain("response.created").And.Contain("listed");
    }

    // ---------------------------------------------------------------- the syntactic scans

    [Fact]
    public void TextSendSites_ShouldFindTextSendsOnly_WhenBinarySendsSitBesideThem()
    {
        var sources = new Dictionary<string, string>
        {
            ["src/Verbara.Sdk.VoiceAi.Stt/Acme/Recognizer.cs"] = """
                class R { async Task Run() {
                    await ws.SendAsync(Frame, WebSocketMessageType.Text, true, ct);
                    await ws.SendAsync(
                        Encoding.UTF8.GetBytes(json).AsMemory(),
                        System.Net.WebSockets.WebSocketMessageType.Text, true, ct);
                    await ws.SendAsync(audio, WebSocketMessageType.Binary, true, ct);
                    if (result.MessageType == WebSocketMessageType.Text) { }
                } }
                """,
            ["src/Verbara.Sdk.Ami/Other.cs"] = "class O { void S() => ws.SendAsync(x, WebSocketMessageType.Text, true, ct); }",
        };

        ProviderContractScopeScanner.TextSendSites(sources).Should().BeEquivalentTo(new[]
        {
            new TextSendSite("src/Verbara.Sdk.VoiceAi.Stt/Acme/Recognizer.cs", "Frame"),
            new TextSendSite("src/Verbara.Sdk.VoiceAi.Stt/Acme/Recognizer.cs", "Encoding.UTF8.GetBytes(json).AsMemory()"),
        });
    }

    [Fact]
    public void DispatchValues_ShouldReadEveryComparisonForm_WhenTheDiscriminatorIsCompared()
    {
        const string file = "src/Verbara.Sdk.VoiceAi.Tts/Acme/Synth.cs";
        var sources = new Dictionary<string, string>
        {
            [file] = """
                class S { void D(Msg msg, JsonElement kind) {
                    switch (msg.Type) { case "A": break; case Protocol.B: break; }
                    if (string.Equals(msg.Type, "C", StringComparison.Ordinal)) { }
                    if (string.Equals("D", msg.Type)) { }
                    if (msg.Type == "E" || "F" == msg.Type) { }
                    if (msg.Type is "G") { }
                    var x = msg.Type switch { "H" => 1, _ => 0 };
                    if (kind.ValueEquals("I")) { }
                    if (msg.Code == "not-a-kind") { }
                } }
                """,
            ["src/Verbara.Sdk.VoiceAi.Tts/Acme/Protocol.cs"] = "static class Protocol { public const string B = \"B\"; }",
        };

        ProviderContractScopeScanner.DispatchValues(sources, [file], "Type")
            .Should().BeEquivalentTo("A", "B", "C", "D", "E", "F", "G", "H", "I");
    }

    [Fact]
    public void DispatchValues_ShouldThrow_WhenAQualifiedConstNameHasTwoValues()
    {
        const string file = "src/Verbara.Sdk.VoiceAi.Tts/Acme/Synth.cs";
        var sources = new Dictionary<string, string>
        {
            [file] = "class S { void D(Msg msg) { switch (msg.Type) { case Protocol.B: break; } } }",
            ["src/Verbara.Sdk.VoiceAi.Tts/Acme/Protocol.cs"] = "static class Protocol { public const string B = \"B\"; }",
            ["src/Verbara.Sdk.VoiceAi.Stt/Other/Protocol.cs"] = "static class Protocol { public const string B = \"other\"; }",
        };

        var act = () => ProviderContractScopeScanner.DispatchValues(sources, [file], "Type");

        act.Should().Throw<InvalidOperationException>().WithMessage("*Protocol.B*");
    }

    [Fact]
    public void ContextClosure_ShouldIncludeSendOnlyAndNestedTypes_WhenTheyAreRegisteredInANamedContext()
    {
        var sources = new Dictionary<string, string>
        {
            ["src/Verbara.Sdk.VoiceAi.Tts/Internal/Context.cs"] = """
                class Request { public Inner Body { get; set; } }
                class Inner { public string? Text { get; set; } }
                class Unregistered { }
                [JsonSerializable(typeof(Request))] partial class TtsContext : JsonSerializerContext {}
                [JsonSerializable(typeof(Unregistered))] partial class OtherContext : JsonSerializerContext {}
                """,
        };

        ProviderDtoCoverageScanner.ContextClosure(sources, ["TtsContext"]).Should().BeEquivalentTo(new[]
        {
            new ContractTypeRef("Request", "TtsContext"), new ContractTypeRef("Inner", "TtsContext"),
        });
    }

    // ---------------------------------------------------------------- live

    [Fact]
    public void Guard_ShouldRejectAKnownBadInput_BeforeTheLiveScanIsTrusted()
    {
        var world = RealWorld();
        var canary = world with { ReachableTypes = [.. world.ReachableTypes, new ContractTypeRef("CanaryUnmappedDto", "RealtimeJsonContext")] };

        ProviderContractScopeGuard.Evaluate(canary).Should().ContainSingle()
            .Which.Should().Contain("CanaryUnmappedDto");
    }

    [Fact]
    public void Guard_ShouldMapOrExcludeEveryItem_WhenWalkingTheTree()
    {
        var world = RealWorld();

        world.SendSites.Count.Should().BeGreaterThanOrEqualTo(MinimumSendSites, "a broken send-site scan must not pass vacuously");
        world.ReachableTypes.Count.Should().BeGreaterThanOrEqualTo(MinimumReachableTypes, "a broken context walk must not pass vacuously");
        var violations = ProviderContractScopeGuard.Evaluate(world);
        violations.Should().BeEmpty(string.Join("\n", violations));
    }

    // ---------------------------------------------------------------- helpers

    private static ProviderContractScopeInputs RealWorld() => ProviderContractScopeGuard.ReadTree();

    private static JsonObject Subtree(ProviderContractScopeInputs world, string id) =>
        world.Manifests["acme"]["subtrees"]!.AsArray().Single(item => (string?)item!["id"] == id)!.AsObject();

    private static JsonArray Kinds(JsonNode inventory, string union) =>
        inventory["receive"]!.AsArray().Single(item => (string?)item!["union"] == union)!["kinds"]!.AsArray();

    private static void RemoveKind(JsonNode inventory, string union, string kind)
    {
        var kinds = Kinds(inventory, union);
        kinds.Remove(kinds.Single(item => (string?)item!["name"] == kind));
    }

    private static JsonObject Exclusion(string message, string inventory, string surface, string kind, string reason) => new()
    {
        ["message"] = message, ["inventory"] = inventory, ["surface"] = surface, ["kind"] = kind, ["reason"] = reason,
    };

    private static JsonObject TypeExclusion(string type, string kind, string reason) => new()
    {
        ["type"] = type, ["context"] = "Ctx", ["surface"] = "acme-ws", ["kind"] = kind, ["reason"] = reason,
    };

    /// <summary>One contracted surface, one DTO per direction, one excluded DTO.</summary>
    private static class World
    {
        public const string SendFile = "src/Verbara.Sdk.VoiceAi.Stt/Acme/AcmeRecognizer.cs";

        public static readonly ContractTypeRef[] Reachable =
        [
            new("HelloDto", "Ctx"), new("StartDto", "Ctx"), new("OtherDto", "Ctx"),
        ];

        public static readonly TextSendSite[] SendSites = [new(SendFile, "StartFrame")];

        public static JsonNode Contract() => JsonNode.Parse("""
            {
              "channels": {"/ws": {
                "publish": {"message": {"oneOf": [
                  {"$ref": "#/components/messages/Hello"}, {"$ref": "#/components/messages/Bye"},
                  {"$ref": "#/components/messages/Audio"}]}},
                "subscribe": {"message": {"oneOf": [{"$ref": "#/components/messages/Start"}]}}}},
              "components": {
                "messages": {
                  "Hello": {"name": "Hello", "payload": {"$ref": "#/components/schemas/Hello"}},
                  "Bye": {"name": "Bye", "payload": {"$ref": "#/components/schemas/Bye"}},
                  "Audio": {"name": "Audio", "payload": {"$ref": "#/components/schemas/Audio"}},
                  "Start": {"name": "Start", "payload": {"$ref": "#/components/schemas/Start"}}},
                "schemas": {
                  "Hello": {"type": "object", "properties": {"type": {"enum": ["Hello"]}, "description": {"type": "string"}}},
                  "Bye": {"type": "object", "properties": {"type": {"const": "Bye"}}},
                  "Audio": {"type": "string", "format": "binary"},
                  "Start": {"type": "object", "properties": {"type": {"const": "Start"}}}}}
            }
            """)!;

        public static ProviderContractScopeInputs Build(
            IReadOnlyList<ContractTypeRef>? reachable = null,
            IReadOnlyList<TextSendSite>? sendSites = null,
            IReadOnlyDictionary<string, IReadOnlySet<string>>? dispatch = null)
        {
            var manifest = JsonNode.Parse("""
                {"schema": "verbara.contract-scope/1", "contract": "acme.yml", "subtrees": [
                  {"id": "server-list", "pointer": "/channels/~1ws/publish/message/oneOf"},
                  {"id": "client-list", "pointer": "/channels/~1ws/subscribe/message/oneOf"},
                  {"id": "hello", "pointer": "/components/schemas/Hello", "types": ["HelloDto"]},
                  {"id": "start", "pointer": "/components/schemas/Start", "types": ["StartDto"]}]}
                """)!;
            var inventory = JsonNode.Parse($$"""
                {"schema": "verbara.message-inventory/1",
                 "surfaces": {"acme-ws": {"contract": "acme", "discriminator": "type",
                   "server_messages": "server-list", "client_messages": "client-list", "non_text": ["Audio"]} },
                 "send": [{"surface": "acme-ws", "file": "{{SendFile}}", "payload": "StartFrame",
                   "messages": [{"name": "Start", "mapped": ["start"]}]}],
                 "receive": [{"surface": "acme-ws", "union": "HelloDto", "member": "Type", "dispatch": ["{{SendFile}}"],
                   "kinds": [{"name": "Hello", "mapped": ["hello"]}, {"name": "Bye", "listed": true}]} ]}
                """)!;
            var exclusions = JsonNode.Parse("""
                {"schema": "verbara.coverage-exclusions/1", "exclusions": [
                  {"type": "OtherDto", "context": "Ctx", "surface": "acme-ws", "kind": "no-contract", "reason": "No contract."}]}
                """)!;
            return new ProviderContractScopeInputs(
                reachable ?? Reachable,
                sendSites ?? SendSites,
                dispatch ?? new Dictionary<string, IReadOnlySet<string>>
                {
                    ["HelloDto"] = new HashSet<string>(StringComparer.Ordinal) { "Hello" },
                },
                inventory,
                exclusions,
                new Dictionary<string, JsonNode>(StringComparer.Ordinal) { ["acme"] = manifest },
                new Dictionary<string, JsonNode>(StringComparer.Ordinal) { ["acme"] = Contract() });
        }
    }
}
