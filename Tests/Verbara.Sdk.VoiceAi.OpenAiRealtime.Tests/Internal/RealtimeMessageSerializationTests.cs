using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Verbara.Sdk.VoiceAi.OpenAiRealtime.Internal;
using Verbara.Sdk.VoiceAi.Tests.Shared;
using FluentAssertions;
using Xunit;

namespace Verbara.Sdk.VoiceAi.OpenAiRealtime.Tests.Internal;

public sealed class RealtimeMessageSerializationTests
{
    private static JsonTypeInfo<T> StrictInfo<T>() => RealtimeJsonReadOptions.For<T>.TypeInfo;

    // No checked-in Realtime reply recording exists. These complete payloads are hand-authored
    // from the pinned event schemas; each row changes one member and retains required siblings.
    // The DTOs have no collections or dictionaries: their null-element/value rows exercise
    // wrong-shape rejection, not element nullability (which the serializer does not enforce).
    public static IEnumerable<object[]> RealtimeWireMutations()
    {
        (string Dto, string Payload, string MemberPath, string Policy, string Value)[] members =
        [
            (nameof(ServerEventBase), """{"type":"session.created"}""", "/type", "unfenced", "session.created"),
            (nameof(ResponseAudioDeltaEvent), """{"type":"response.output_audio.delta","delta":"AAAA"}""", "/delta", "required", "AAAA"),
            (nameof(ResponseAudioTranscriptDeltaEvent), """{"type":"response.output_audio_transcript.delta","delta":"part"}""", "/delta", "required", "part"),
            (nameof(ResponseAudioTranscriptDoneEvent), """{"type":"response.output_audio_transcript.done","transcript":"words"}""", "/transcript", "required", "words"),
            (nameof(FunctionCallArgumentsDoneEvent), """{"type":"response.function_call_arguments.done","call_id":"call-1","name":"lookup","arguments":"{}"}""", "/call_id", "required", "call-1"),
            (nameof(FunctionCallArgumentsDoneEvent), """{"type":"response.function_call_arguments.done","call_id":"call-1","name":"lookup","arguments":"{}"}""", "/name", "required", "lookup"),
            (nameof(FunctionCallArgumentsDoneEvent), """{"type":"response.function_call_arguments.done","call_id":"call-1","name":"lookup","arguments":"{}"}""", "/arguments", "required", "{}"),
            (nameof(ServerErrorEvent), """{"type":"error","error":{"message":"vendor failure"}}""", "/error", "required-nullable", "vendor failure"),
            (nameof(ServerErrorEvent), """{"type":"error","error":{"message":"vendor failure"}}""", "/error/message", "required-nullable", "vendor failure"),
            (nameof(ServerError), """{"message":"vendor failure"}""", "/message", "required-nullable", "vendor failure"),
        ];

        foreach (var member in members)
        foreach (var row in ProviderWireMutationMatrix.Rows())
        {
            var mutation = (string)row[0];
            // This outcome table is a declaration of presence/nullability policy, not the result
            // of deserializing the mutant. Unknown additions remain tolerated on every event.
            var expected = mutation switch
            {
                "unknown-sibling" => "preserve",
                "root-null" => "root-null",
                "explicit-null" when member.Policy == "required-nullable" => "null-member",
                "absent" or "renamed-key" or "recased-key" or "empty-object"
                    when member.Policy == "unfenced" => "default-documented",
                _ => "reject",
            };
            yield return [member.Dto, member.Payload, member.MemberPath, mutation, expected, member.Value];
        }
    }

    [Theory]
    [MemberData(nameof(RealtimeWireMutations))]
    public void Deserialize_ShouldHonorPresenceAndValuePolicy_WhenRealtimeWireMemberIsMutated(
        string dto, string payload, string memberPath, string mutation, string expected, string originalValue)
    {
        var mutated = ProviderWireMutationMatrix.Apply(payload, mutation, memberPath);
        if (expected == "reject")
        {
            var act = () => ReadRealtimeMatrixReply(dto, mutated);
            act.Should().Throw<JsonException>();
            return;
        }

        var reply = ReadRealtimeMatrixReply(dto, mutated);
        if (expected == "root-null")
        {
            reply.Should().BeNull("root null remains a documented serializer limitation");
            return;
        }

        reply.Should().NotBeNull();
        var value = RealtimeMatrixMemberValue(reply!, memberPath);
        switch (expected)
        {
            case "preserve":
                value.Should().Be(originalValue, "unknown siblings cannot change the declared event member");
                break;
            case "null-member":
                value.Should().BeNull("required presence preserves the member's nullable value policy");
                break;
            default:
                expected.Should().Be("default-documented");
                value.Should().BeEmpty("the unfenced union discriminator retains its documented empty default");
                break;
        }
    }

    private static object? ReadRealtimeMatrixReply(string dto, string json) => dto switch
    {
        nameof(ServerEventBase) => JsonSerializer.Deserialize(json, RealtimeJsonReadOptions.For<ServerEventBase>.TypeInfo),
        nameof(ResponseAudioDeltaEvent) => JsonSerializer.Deserialize(json, RealtimeJsonReadOptions.For<ResponseAudioDeltaEvent>.TypeInfo),
        nameof(ResponseAudioTranscriptDeltaEvent) => JsonSerializer.Deserialize(json, RealtimeJsonReadOptions.For<ResponseAudioTranscriptDeltaEvent>.TypeInfo),
        nameof(ResponseAudioTranscriptDoneEvent) => JsonSerializer.Deserialize(json, RealtimeJsonReadOptions.For<ResponseAudioTranscriptDoneEvent>.TypeInfo),
        nameof(FunctionCallArgumentsDoneEvent) => JsonSerializer.Deserialize(json, RealtimeJsonReadOptions.For<FunctionCallArgumentsDoneEvent>.TypeInfo),
        nameof(ServerErrorEvent) => JsonSerializer.Deserialize(json, RealtimeJsonReadOptions.For<ServerErrorEvent>.TypeInfo),
        nameof(ServerError) => JsonSerializer.Deserialize(json, RealtimeJsonReadOptions.For<ServerError>.TypeInfo),
        _ => throw new ArgumentOutOfRangeException(nameof(dto)),
    };

    private static string? RealtimeMatrixMemberValue(object reply, string memberPath) => reply switch
    {
        ServerEventBase value => value.Type,
        ResponseAudioDeltaEvent value => value.Delta,
        ResponseAudioTranscriptDeltaEvent value => value.Delta,
        ResponseAudioTranscriptDoneEvent value => value.Transcript,
        FunctionCallArgumentsDoneEvent value when memberPath == "/call_id" => value.CallId,
        FunctionCallArgumentsDoneEvent value when memberPath == "/name" => value.Name,
        FunctionCallArgumentsDoneEvent value => value.Arguments,
        ServerErrorEvent value => value.Error?.Message,
        ServerError value => value.Message,
        _ => throw new ArgumentOutOfRangeException(nameof(reply)),
    };

    [Theory]
    [InlineData("ServerEventBase", "type")]
    [InlineData("ResponseAudioDeltaEvent", "type")]
    [InlineData("ResponseAudioDeltaEvent", "delta")]
    [InlineData("ResponseAudioTranscriptDeltaEvent", "type")]
    [InlineData("ResponseAudioTranscriptDeltaEvent", "delta")]
    [InlineData("ResponseAudioTranscriptDoneEvent", "type")]
    [InlineData("ResponseAudioTranscriptDoneEvent", "transcript")]
    [InlineData("FunctionCallArgumentsDoneEvent", "type")]
    [InlineData("FunctionCallArgumentsDoneEvent", "call_id")]
    [InlineData("FunctionCallArgumentsDoneEvent", "name")]
    [InlineData("FunctionCallArgumentsDoneEvent", "arguments")]
    [InlineData("ServerErrorEvent", "type")]
    public void Deserialize_ShouldRejectExplicitNull_WhenMemberIsFenced(string dto, string member)
    {
        // Hand-authored complete payloads: only the selected member violates its contract.
        var payload = dto switch
        {
            "ResponseAudioDeltaEvent" or "ResponseAudioTranscriptDeltaEvent" => """{"type":"event","delta":"AAAA"}""",
            "ResponseAudioTranscriptDoneEvent" => """{"type":"event","transcript":"words"}""",
            "FunctionCallArgumentsDoneEvent" => """{"type":"event","call_id":"c1","name":"f","arguments":"{}"}""",
            "ServerErrorEvent" => """{"type":"error","error":{"message":"boom"}}""",
            _ => """{"type":"event"}""",
        };
        var node = JsonNode.Parse(payload)!.AsObject();
        node[member] = null;
        var json = node.ToJsonString();
        JsonTypeInfo info = dto switch
        {
            "ServerEventBase" => StrictInfo<ServerEventBase>(),
            "ResponseAudioDeltaEvent" => StrictInfo<ResponseAudioDeltaEvent>(),
            "ResponseAudioTranscriptDeltaEvent" => StrictInfo<ResponseAudioTranscriptDeltaEvent>(),
            "ResponseAudioTranscriptDoneEvent" => StrictInfo<ResponseAudioTranscriptDoneEvent>(),
            "FunctionCallArgumentsDoneEvent" => StrictInfo<FunctionCallArgumentsDoneEvent>(),
            "ServerErrorEvent" => StrictInfo<ServerErrorEvent>(),
            _ => throw new ArgumentOutOfRangeException(nameof(dto)),
        };
        var act = () => JsonSerializer.Deserialize(json, info);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Deserialize_ShouldAcceptExplicitNull_WhenErrorMessageIsNullable()
    {
        var result = JsonSerializer.Deserialize("""{"type":"error","error":{"message":null}}""", StrictInfo<ServerErrorEvent>());

        result.Should().NotBeNull();
        result!.Error.Should().NotBeNull();
        result.Error!.Message.Should().BeNull();
    }

    [Fact]
    public void Deserialize_ShouldKeepSnakeCaseNaming_WhenUsingStrictReadMetadata()
    {
        var info = StrictInfo<FunctionCallArgumentsDoneEvent>();

        var snake = JsonSerializer.Deserialize(
            """{"type":"response.function_call_arguments.done","call_id":"c1","name":"f","arguments":"{}"}""", info);
        var camel = () => JsonSerializer.Deserialize(
            """{"type":"response.function_call_arguments.done","callId":"c1","name":"f","arguments":"{}"}""", info);

        info.Options.PropertyNamingPolicy.Should().BeSameAs(JsonNamingPolicy.SnakeCaseLower);
        info.Options.RespectNullableAnnotations.Should().BeTrue();
        info.Options.IsReadOnly.Should().BeTrue();
        snake.Should().NotBeNull();
        snake!.CallId.Should().Be("c1");
        snake.Name.Should().Be("f");
        snake.Arguments.Should().Be("{}");
        camel.Should().Throw<JsonException>("camelCase leaves the required snake_case key absent");
    }

    [Fact]
    public void Deserialize_ShouldReturnNull_WhenStrictReadPayloadIsRootNull()
    {
        JsonSerializer.Deserialize("null", StrictInfo<ServerEventBase>()).Should().BeNull();
    }

    // ── InputAudioBufferAppendRequest ────────────────────────────────────────

    [Fact]
    public void InputAudioBufferAppendRequest_ShouldRoundTrip()
    {
        var request = new InputAudioBufferAppendRequest { Audio = "dGVzdA==" };

        var json = JsonSerializer.Serialize(request, RealtimeJsonContext.Default.InputAudioBufferAppendRequest);
        var deserialized = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.InputAudioBufferAppendRequest);

        deserialized.Should().NotBeNull();
        deserialized!.Type.Should().Be("input_audio_buffer.append");
        deserialized.Audio.Should().Be("dGVzdA==");
    }

    [Fact]
    public void InputAudioBufferAppendRequest_ShouldSerializeWithSnakeCaseNaming()
    {
        var request = new InputAudioBufferAppendRequest { Audio = "base64data" };

        var json = JsonSerializer.Serialize(request, RealtimeJsonContext.Default.InputAudioBufferAppendRequest);

        json.Should().Contain("\"type\":");
        json.Should().Contain("\"audio\":");
        json.Should().Contain("\"input_audio_buffer.append\"");
        json.Should().Contain("\"base64data\"");
    }

    [Fact]
    public void InputAudioBufferAppendRequest_DefaultAudio_ShouldBeEmpty()
    {
        var request = new InputAudioBufferAppendRequest();

        request.Audio.Should().BeEmpty();
        request.Type.Should().Be("input_audio_buffer.append");
    }

    // ── InputAudioBufferCommitRequest ────────────────────────────────────────

    [Fact]
    public void InputAudioBufferCommitRequest_ShouldRoundTrip()
    {
        var request = new InputAudioBufferCommitRequest();

        var json = JsonSerializer.Serialize(request, RealtimeJsonContext.Default.InputAudioBufferCommitRequest);
        var deserialized = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.InputAudioBufferCommitRequest);

        deserialized.Should().NotBeNull();
        deserialized!.Type.Should().Be("input_audio_buffer.commit");
    }

    [Fact]
    public void InputAudioBufferCommitRequest_ShouldSerializeTypeField()
    {
        var request = new InputAudioBufferCommitRequest();
        var json = JsonSerializer.Serialize(request, RealtimeJsonContext.Default.InputAudioBufferCommitRequest);

        json.Should().Contain("\"type\":\"input_audio_buffer.commit\"");
    }

    // ── ResponseAudioDeltaEvent ──────────────────────────────────────────────

    [Fact]
    public void ResponseAudioDeltaEvent_ShouldRoundTrip()
    {
        var evt = new ResponseAudioDeltaEvent
        {
            Type = "response.output_audio.delta",
            Delta = "SGVsbG8=",
        };

        var json = JsonSerializer.Serialize(evt, RealtimeJsonContext.Default.ResponseAudioDeltaEvent);
        var deserialized = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.ResponseAudioDeltaEvent);

        deserialized.Should().NotBeNull();
        deserialized!.Type.Should().Be("response.output_audio.delta");
        deserialized.Delta.Should().Be("SGVsbG8=");
    }

    [Fact]
    public void ResponseAudioDeltaEvent_ShouldDeserializeFromOpenAiJson()
    {
        const string json = """{"type":"response.output_audio.delta","delta":"AAAA"}""";

        var evt = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.ResponseAudioDeltaEvent);

        evt.Should().NotBeNull();
        evt!.Type.Should().Be("response.output_audio.delta");
        evt.Delta.Should().Be("AAAA");
    }

    // ── ResponseCreateRequest ────────────────────────────────────────────────

    [Fact]
    public void ResponseCreateRequest_ShouldRoundTrip()
    {
        var request = new ResponseCreateRequest();

        var json = JsonSerializer.Serialize(request, RealtimeJsonContext.Default.ResponseCreateRequest);
        var deserialized = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.ResponseCreateRequest);

        deserialized.Should().NotBeNull();
        deserialized!.Type.Should().Be("response.create");
    }

    // ── ConversationItemCreateRequest ────────────────────────────────────────

    [Fact]
    public void ConversationItemCreateRequest_ShouldRoundTrip()
    {
        var request = new ConversationItemCreateRequest
        {
            Item = new ConversationItem
            {
                Type = "function_call_output",
                CallId = "call-123",
                Output = """{"result":"ok"}""",
            },
        };

        var json = JsonSerializer.Serialize(request, RealtimeJsonContext.Default.ConversationItemCreateRequest);
        var deserialized = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.ConversationItemCreateRequest);

        deserialized.Should().NotBeNull();
        deserialized!.Type.Should().Be("conversation.item.create");
        deserialized.Item.Should().NotBeNull();
        deserialized.Item.Type.Should().Be("function_call_output");
        deserialized.Item.CallId.Should().Be("call-123");
        deserialized.Item.Output.Should().Be("""{"result":"ok"}""");
    }

    [Fact]
    public void ConversationItemCreateRequest_ShouldSerializeSnakeCase()
    {
        var request = new ConversationItemCreateRequest
        {
            Item = new ConversationItem
            {
                Type = "function_call_output",
                CallId = "call-1",
                Output = "{}",
            },
        };

        var json = JsonSerializer.Serialize(request, RealtimeJsonContext.Default.ConversationItemCreateRequest);

        json.Should().Contain("\"call_id\":");
    }

    // ── FunctionCallErrorOutput ──────────────────────────────────────────────

    /// <summary>
    /// The bridge writes this type through <see cref="OpenAiRealtimeBridge.ReadableOutputContext"/>
    /// rather than <see cref="RealtimeJsonContext.Default"/>. The model reads the text as written, so an
    /// HTML-safe encoder's escapes for the apostrophe, the plus sign, <c>&gt;</c> and a non-ASCII letter
    /// would reach it verbatim; the backslash and the control character are escaped because a JSON
    /// string requires it.
    /// </summary>
    [Fact]
    public void FunctionCallErrorOutput_ShouldSerializeAsReadableErrorProperty_WhenWrittenThroughReadableOutputContext()
    {
        var output = new FunctionCallErrorOutput
        {
            Error = "Can't transfer Jos\u00E9's call to +15551234567: retries > 3 at C:\\queues\u0007",
        };

        var json = JsonSerializer.Serialize(output, OpenAiRealtimeBridge.ReadableOutputContext.FunctionCallErrorOutput);

        json.Should().Be("""{"error":"Can't transfer José's call to +15551234567: retries > 3 at C:\\queues\u0007"}""");
        using var document = JsonDocument.Parse(json);
        document.RootElement.EnumerateObject().Should().ContainSingle()
            .Which.Name.Should().Be("error", "the options replace the context's own, and must keep its snake_case naming");
        document.RootElement.GetProperty("error").GetString().Should().Be(output.Error);
    }

    // ── FunctionCallArgumentsDoneEvent ────────────────────────────────────────

    [Fact]
    public void FunctionCallArgumentsDoneEvent_ShouldDeserialize()
    {
        const string json = """{"type":"response.function_call_arguments.done","call_id":"call-42","name":"get_weather","arguments":"{\"city\":\"NYC\"}"}""";

        var evt = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.FunctionCallArgumentsDoneEvent);

        evt.Should().NotBeNull();
        evt!.Type.Should().Be("response.function_call_arguments.done");
        evt.CallId.Should().Be("call-42");
        evt.Name.Should().Be("get_weather");
        evt.Arguments.Should().Be("""{"city":"NYC"}""");
    }

    [Fact]
    public void FunctionCallArgumentsDoneEvent_ShouldRoundTrip()
    {
        var evt = new FunctionCallArgumentsDoneEvent
        {
            Type = "response.function_call_arguments.done",
            CallId = "call-99",
            Name = "search",
            Arguments = """{"q":"test"}""",
        };

        var json = JsonSerializer.Serialize(evt, RealtimeJsonContext.Default.FunctionCallArgumentsDoneEvent);
        var deserialized = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.FunctionCallArgumentsDoneEvent);

        deserialized.Should().NotBeNull();
        deserialized!.CallId.Should().Be("call-99");
        deserialized.Name.Should().Be("search");
    }

    // ── ServerErrorEvent ─────────────────────────────────────────────────────

    [Fact]
    public void ServerErrorEvent_ShouldDeserialize()
    {
        const string json = """{"type":"error","error":{"message":"rate limit exceeded"}}""";

        var evt = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.ServerErrorEvent);

        evt.Should().NotBeNull();
        evt!.Type.Should().Be("error");
        evt.Error.Should().NotBeNull();
        evt.Error!.Message.Should().Be("rate limit exceeded");
    }

    [Fact]
    public void Deserialize_ShouldPreserveNullableError_WhenErrorIsExplicitNull()
    {
        const string json = """{"type":"error","error":null}""";

        var evt = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.ServerErrorEvent);

        evt.Should().NotBeNull();
        evt!.Error.Should().BeNull();
    }

    // ── ResponseAudioTranscriptDeltaEvent ────────────────────────────────────

    [Fact]
    public void ResponseAudioTranscriptDeltaEvent_ShouldRoundTrip()
    {
        var evt = new ResponseAudioTranscriptDeltaEvent
        {
            Type = "response.output_audio_transcript.delta",
            Delta = "Hello",
        };

        var json = JsonSerializer.Serialize(evt, RealtimeJsonContext.Default.ResponseAudioTranscriptDeltaEvent);
        var deserialized = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.ResponseAudioTranscriptDeltaEvent);

        deserialized.Should().NotBeNull();
        deserialized!.Delta.Should().Be("Hello");
    }

    // ── ResponseAudioTranscriptDoneEvent ─────────────────────────────────────

    [Fact]
    public void ResponseAudioTranscriptDoneEvent_ShouldRoundTrip()
    {
        var evt = new ResponseAudioTranscriptDoneEvent
        {
            Type = "response.output_audio_transcript.done",
            Transcript = "Hello world",
        };

        var json = JsonSerializer.Serialize(evt, RealtimeJsonContext.Default.ResponseAudioTranscriptDoneEvent);
        var deserialized = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.ResponseAudioTranscriptDoneEvent);

        deserialized.Should().NotBeNull();
        deserialized!.Transcript.Should().Be("Hello world");
    }

    // ── ServerEventBase ──────────────────────────────────────────────────────

    [Fact]
    public void ServerEventBase_ShouldDeserializeUnknownType()
    {
        const string json = """{"type":"some.unknown.event","extra":"ignored"}""";

        var evt = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.ServerEventBase);

        evt.Should().NotBeNull();
        evt!.Type.Should().Be("some.unknown.event");
    }

    [Fact]
    public void ServerEventBase_ShouldHandleEmptyObject()
    {
        const string json = """{}""";

        var evt = JsonSerializer.Deserialize(json, RealtimeJsonContext.Default.ServerEventBase);

        evt.Should().NotBeNull();
        evt!.Type.Should().BeEmpty();
    }
}
