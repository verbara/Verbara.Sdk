# Verbara.Sdk -- Technical Reference

> Complete .NET 10 SDK for Asterisk PBX. AMI, AGI, ARI, Live, Sessions, Voice AI.
> Native AOT. Zero reflection. MIT licensed.

---

## Prerequisites

- **.NET 10.0.100+** (pinned in `global.json`)
- **Asterisk 22 LTS or 23 Standard** with AMI enabled (CI runs both; 20 and earlier are not supported — see the [version support matrix](guides/asterisk-version-matrix.md))
- For ARI: Asterisk HTTP and WebSocket enabled
- For Voice AI: API keys for your chosen providers (Deepgram, ElevenLabs, OpenAI, Azure, Google)

---

## Installation

### Core packages (via meta-package)

```bash
# Pulls in Sdk, Ami, Agi, Ari, Live, Activities, Sessions, Config
dotnet add package Verbara.Sdk.Hosting
```

### Individual core packages

```bash
dotnet add package Verbara.Sdk
dotnet add package Verbara.Sdk.Ami
dotnet add package Verbara.Sdk.Agi
dotnet add package Verbara.Sdk.Ari
dotnet add package Verbara.Sdk.Live
dotnet add package Verbara.Sdk.Activities
dotnet add package Verbara.Sdk.Sessions
dotnet add package Verbara.Sdk.Config
```

### Voice AI packages

```bash
dotnet add package Verbara.Sdk.Audio
dotnet add package Verbara.Sdk.VoiceAi
dotnet add package Verbara.Sdk.VoiceAi.AudioSocket
dotnet add package Verbara.Sdk.VoiceAi.Stt
dotnet add package Verbara.Sdk.VoiceAi.Tts
dotnet add package Verbara.Sdk.VoiceAi.OpenAiRealtime
dotnet add package Verbara.Sdk.VoiceAi.Testing
```

---

## Quick Starts

### AMI Connection

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddVerbara(options =>
{
    options.Ami.Hostname = "192.168.1.100";
    options.Ami.Username = "admin";
    options.Ami.Password = "secret";
});

var host = builder.Build();
await host.RunAsync();
```

Or bind from `appsettings.json`:

<!-- skip-doc-snippet -->
```csharp
builder.Services.AddVerbara(builder.Configuration);
```

```json
{
  "Asterisk": {
    "Ami": {
      "Hostname": "192.168.1.100",
      "Username": "admin",
      "Password": "secret"
    }
  }
}
```

### FastAGI Server

<!-- skip-doc-snippet -->
```csharp
var mapping = new SimpleMappingStrategy();
mapping.Add("hello", new HelloScript());

builder.Services.AddVerbara(options =>
{
    options.Ami.Hostname = "192.168.1.100";
    options.Ami.Username = "admin";
    options.Ami.Password = "secret";
    options.AgiPort = 4573;
    options.AgiMappingStrategy = mapping;
});
```

Asterisk dialplan:

```
exten => 100,1,AGI(agi://your-server:4573/hello)
```

### Live API + Sessions

<!-- skip-doc-snippet -->
```csharp
builder.Services.AddVerbara(options =>
{
    options.Ami.Hostname = "192.168.1.100";
    options.Ami.Username = "admin";
    options.Ami.Password = "secret";
});

var host = builder.Build();

// VerbaraServer auto-starts when AMI connects
var server = host.Services.GetRequiredService<VerbaraServer>();

// Real-time state
int channels = server.Channels.ChannelCount;
int queues = server.Queues.QueueCount;

// Events
server.Channels.ChannelAdded += (sender, channel) =>
{
    Console.WriteLine($"New channel: {channel.Name}");
};

// Sessions auto-correlate AMI events by LinkedId
var sessionManager = host.Services.GetRequiredService<ICallSessionManager>();

// Active sessions
foreach (var session in sessionManager.Sessions)
{
    Console.WriteLine($"Session {session.LinkedId}: {session.State}");
}

// Observable stream
sessionManager.Events.Subscribe(evt =>
{
    Console.WriteLine($"Session event: {evt.GetType().Name}");
});
```

### Voice AI Pipeline

<!-- skip-doc-snippet -->
```csharp
services.AddAudioSocketServer(o => o.Port = 9091);
services.AddDeepgramSpeechRecognizer(o => o.ApiKey = "dg-key");
services.AddElevenLabsSpeechSynthesizer(o => o.ApiKey = "el-key");
services.AddVoiceAiPipeline<MyConversationHandler>();
```

Asterisk dialplan:

```
exten => 200,1,Answer()
 same => n,AudioSocket(your-server:9091)
```

Implement `IConversationHandler`:

<!-- skip-doc-snippet -->
```csharp
public class MyConversationHandler : IConversationHandler
{
    public Task OnTranscriptAsync(string text, CancellationToken ct)
    {
        // Process STT result, generate response, send to TTS
    }
}
```

---

## Packages

### Core (9 packages)

| Package | Description |
|---------|-------------|
| `Verbara.Sdk` | Core abstractions: interfaces, base classes, enums, attributes |
| `Verbara.Sdk.Ami` | AMI client with System.IO.Pipelines, source-generated serialization |
| `Verbara.Sdk.Agi` | FastAGI server with pluggable script mapping |
| `Verbara.Sdk.Ari` | ARI REST + WebSocket client with source-generated JSON |
| `Verbara.Sdk.Live` | Real-time channel, queue, agent, conference tracking |
| `Verbara.Sdk.Activities` | High-level telephony: Dial, Hold, Transfer, Park, Bridge, Conference |
| `Verbara.Sdk.Sessions` | Session Engine: call correlation, state machines, domain events |
| `Verbara.Sdk.Config` | Asterisk `.conf` and `extensions.conf` parsers |
| `Verbara.Sdk.Hosting` | DI extensions (`AddVerbara`) + meta-package |

### Voice AI (8 packages)

| Package | Description |
|---------|-------------|
| `Verbara.Sdk.Audio` | Polyphase FIR resampler, VAD, PCM16 processing |
| `Verbara.Sdk.VoiceAi` | Pipeline orchestration, `ISessionHandler`, `IConversationHandler`, `ITurnDetector`, `SpeechRecognizer`/`SpeechSynthesizer` base types with `ProviderName` |
| `Verbara.Sdk.VoiceAi.AudioSocket` | AudioSocket + `chan_websocket` servers with Pipelines streaming |
| `Verbara.Sdk.VoiceAi.Stt` | STT providers: AssemblyAI, Cartesia, Deepgram, Google Speech, Speechmatics, Whisper (cloud REST), Azure Whisper |
| `Verbara.Sdk.VoiceAi.Tts` | TTS providers: ElevenLabs (Flash 2.5), Azure, Cartesia, Speechmatics, Deepgram (Aura 2 WS), LMNT |
| `Verbara.Sdk.VoiceAi.OpenAiRealtime` | OpenAI Realtime API bridge (voice-to-voice, default model `gpt-realtime`) |
| `Verbara.Sdk.VoiceAi.TurnDetection` | ML-based turn detector (Pipecat smart-turn-v3.2 ONNX) — drop-in replacement for `SilenceTurnDetector` |
| `Verbara.Sdk.VoiceAi.Testing` | Fakes for unit testing Voice AI pipelines (STT/TTS/handler/turn-detector) |

> Five Voice AI packages ship an `IHealthCheck`: `VoiceAi`, `VoiceAi.AudioSocket`, `VoiceAi.Stt`, `VoiceAi.Tts` and `VoiceAi.OpenAiRealtime`. Three publish an `ActivitySource` (`Verbara.Sdk.VoiceAi`, `Verbara.Sdk.VoiceAi.AudioSocket`, `Verbara.Sdk.VoiceAi.OpenAiRealtime`), and five meters cover the stack (those three names plus `Verbara.Sdk.VoiceAi.Stt` and `Verbara.Sdk.VoiceAi.Tts`, which `Verbara.Sdk.VoiceAi` publishes for the STT and TTS providers). `Audio`, `VoiceAi.TurnDetection` and `VoiceAi.Testing` publish none. All names are listed at runtime in `VerbaraTelemetry.ActivitySourceNames` and `VerbaraTelemetry.MeterNames` (see `Verbara.Sdk.Hosting`).

### Push (4 packages)

| Package | Description |
|---------|-------------|
| `Verbara.Sdk.Push` | Domain-layer push event bus: `IPushEventBus`, hierarchical topic routing (`TopicPattern` with `*` / `**` / `{self}`), `ISubscriptionAuthorizer` |
| `Verbara.Sdk.Push.AspNetCore` | Server-Sent Events delivery endpoints on top of `IPushEventBus`: `MapPushEndpoints(prefix)` |
| `Verbara.Sdk.Push.Nats` | Publishes Push bus events to a NATS subject hierarchy that mirrors the Push topic tree |
| `Verbara.Sdk.Push.Webhooks` | Outbound HTTP webhook delivery from the Push bus: topic-pattern subscriptions, HMAC-SHA256 signature, exponential retry/backoff |

### Source Generators (1 analyzer)

| Package | Description |
|---------|-------------|
| `Verbara.Sdk.Ami.SourceGenerators` | Compile-time AMI action/event/response serializers (ships as analyzer with `Verbara.Sdk.Ami`) |

---

## Architecture

### Dependency Graph

```
Verbara.Sdk (core: interfaces, attributes, enums, base types)
     |
     +--- Ami (+ Ami.SourceGenerators as analyzer)
     |     |
     |     +--- Agi  (-> Sdk + Ami)
     |     +--- Live (-> Sdk + Ami)
     |              |
     |              +--- Sessions   (-> Sdk + Ami + Live)
     |              +--- Activities (-> Sdk + Ami + Agi + Live)
     |
     +--- Ari    (-> Sdk only)
     +--- Config (-> Sdk only)
     |
     +--- Push              (-> Sdk)
     |     |
     |     +--- Push.AspNetCore (-> Push + ASP.NET Core)
     |
     +--- Audio             (standalone, zero external deps)
            |
            +--- VoiceAi.AudioSocket  (-> Audio)
                    |
                    +--- VoiceAi                (-> AudioSocket)
                            |
                            +--- VoiceAi.Stt              (-> VoiceAi)
                            +--- VoiceAi.Tts              (-> VoiceAi)
                            +--- VoiceAi.OpenAiRealtime   (-> VoiceAi + Audio + AudioSocket)
                            +--- VoiceAi.Testing          (-> VoiceAi)

Hosting   (-> all core + Push; registers `VerbaraTelemetry` and all HealthChecks)
```

### Design Decisions

**Zero-copy TCP parsing.** AMI and AGI protocols are parsed with `System.IO.Pipelines` via `PipelineSocketConnection`. Configurable `MemoryPool`, backpressure thresholds, and inline schedulers minimize allocations on the hot path.

**Async event pump.** `AsyncEventPump` uses `System.Threading.Channels` with configurable capacity (`EventPumpCapacity`). When the channel is full, events are dropped with metrics incremented and an `OnEventDropped` callback invoked.

**Four source generators replace all runtime reflection:**

- `ActionSerializerGenerator` -- serializes AMI actions to wire format
- `EventDeserializerGenerator` -- deserializes AMI events from parsed key-value pairs
- `EventRegistryGenerator` -- maps event names to types at compile time
- `ResponseDeserializerGenerator` -- deserializes AMI responses

**Observable state machines.** Live and Activities layers use `System.Reactive` (`IObservable<T>`, `BehaviorSubject<T>`) for state transitions. Subscribers receive real-time updates on channel, queue, and agent state changes.

**Thread-safe state management.** `ConcurrentDictionary` for all entity collections. Per-entity `Lock` for atomic property updates on `AsteriskAgent`, `AsteriskChannel`, `AsteriskQueue`. Copy-on-write volatile arrays for observer dispatch (lock-free snapshot, no lock on the hot path).

**AMI request/response correlation.** Outbound actions are tracked via `ConcurrentDictionary<string, TaskCompletionSource<AmiMessage>>`. Responses are matched by `ActionId` and complete the corresponding `TaskCompletionSource`.

**Writer serialization.** `SemaphoreSlim` (`_writeLock`) serializes concurrent `PipeWriter` writes in `AmiConnection`, preventing interleaved AMI action frames on the wire.

**AMI authentication.** Supports both plaintext `Login` and MD5 challenge-response (`Challenge` + `Login` with key).

**Multi-server federation.** `IAmiConnectionFactory` creates connections dynamically. `VerbaraServerPool` federates N servers with an agent routing table. `IAmiConnection.Reconnected` event triggers state reload.

**Observability.** `AmiMetrics` and `LiveMetrics` expose counters, histograms, and observable gauges via `System.Diagnostics.Metrics` (events received/dropped/dispatched, action roundtrip latency, reconnection count, channel/queue/agent gauges).

**AOT-safe options validation.** `[OptionsValidator]` source generator replaces reflection-based `ValidateDataAnnotations` for all option types.

**JSON serialization.** ARI uses `System.Text.Json` with `[JsonSerializable]` source-generated contexts (`AriJsonContext`). Zero runtime reflection.

---

## Performance

Benchmarks run with BenchmarkDotNet v0.14.0 on .NET 10.0.5, AMD Ryzen 9 9900X (12 cores, X64 RyuJIT AVX-512). `ShortRun` profile: 3 warmup iterations + 3 measurement iterations per benchmark.

### AMI Protocol Reader (`System.IO.Pipelines`)

| Benchmark | Mean | Allocated |
|-----------|-----:|----------:|
| Parse single event (10 fields) | 635 ns | 1.83 KB |
| Parse response message | 430 ns | 1.24 KB |
| Parse 100-event batch | 35.8 µs | 68.1 KB |

### AMI Protocol Writer

| Benchmark | Mean | Allocated |
|-----------|-----:|----------:|
| Write simple action (Ping) | 114 ns | 0 B |
| Write action with 7 fields (Originate) | 261 ns | 32 B |
| Write 1 000 actions | 77.7 µs | 0 B |

### Event Deserializer

| Benchmark | Mean | Allocated |
|-----------|-----:|----------:|
| Parse `Newchannel` (15 fields) | 828 ns | 1.90 KB |
| Parse `VarSet` (5 fields) | 407 ns | 1.30 KB |
| Parse `QueueParams` (11 fields) | 712 ns | 1.97 KB |

### Observer fan-out loop alone (no-op observers, not `AmiConnection` dispatch)

The benchmark re-implements the volatile snapshot + `foreach` over no-op observers; that loop allocates nothing at any subscriber count. `AmiConnection`'s dispatch is not measured here and allocates a dispatch frame per event.

| Benchmark | Mean | Allocated |
|-----------|-----:|----------:|
| Dispatch to 1 observer | 0.27 ns | 0 B |
| Dispatch to 10 observers | 1.88 ns | 0 B |
| Dispatch to 100 observers | 22.8 ns | 0 B |

### Async Event Pump (`System.Threading.Channels`)

| Benchmark | Mean | Allocated |
|-----------|-----:|----------:|
| Enqueue + consume 1 000 events (end-to-end) | 67.0 µs | 15.4 KB |
| Enqueue-only 10 000 events | 130.7 µs | 257 KB |

### Action Correlation (`ConcurrentDictionary`)

| Benchmark | Mean | Allocated |
|-----------|-----:|----------:|
| Register + correlate 1 000 actions | 60.6 µs | 140.6 KB |
| Remove + complete 1 000 TCS | 65.4 µs | 140.6 KB |

### Channel Manager (Live API, dual index)

10 000 channels pre-loaded; lookups use secondary indices (`_channelsByName`, `_channelsByUniqueId`).

| Benchmark | Mean | Allocated |
|-----------|-----:|----------:|
| Create 1 000 channels | 172.0 µs | 812 KB |
| Update 1 000 channel states | 31.9 µs | 31.3 KB |
| Lookup by UniqueId (O(1)) | 6.1 ns | 0 B |
| Lookup by Name (O(1)) | 7.1 ns | 0 B |
| Enumerate by state (10 K channels) | 60.9 µs | 78.3 KB |

### Concurrent Throughput (mixed AMI traffic)

| Benchmark | Mean | Allocated |
|-----------|-----:|----------:|
| Parse 100 mixed messages (events + responses) | 25.8 µs | 48.1 KB |
| Write + read roundtrip 100 actions | 23.6 µs | 37.4 KB |

### ARI JSON (source-generated, zero reflection)

| Benchmark | Mean | Allocated |
|-----------|-----:|----------:|
| Serialize `AriChannel` | 159 ns | 424 B |
| Deserialize minimal `AriChannel` (id, name, state only) | 299 ns | 232 B |
| Serialize `AriBridge` | 117 ns | 280 B |
| Deserialize `AriBridge` | 249 ns | 832 B |
| Deserialize 100 channels | 27.6 µs | 24.5 KB |

### AudioSocket Protocol

| Benchmark | Mean | Allocated |
|-----------|-----:|----------:|
| Parse single 640-byte audio frame | 11.1 ns | 0 B |
| Parse 100 audio frames | 569 ns | 0 B |
| Write 640-byte audio frame | 26.0 ns | 704 B |
| Incomplete frame — rewind | 10.8 ns | 0 B |

### Key takeaways

- **Sub-microsecond lookups.** Channel lookup by UniqueId or Name is ~6–7 ns via `ConcurrentDictionary` secondary indices — no linear scan.
- **Allocation-free fan-out loop.** The volatile read + `foreach` over the observer snapshot allocates nothing for N subscribers; `AmiConnection`'s full dispatch adds a dispatch frame per event and is not benchmarked.
- **Zero-alloc audio parsing.** AudioSocket frame parsing allocates nothing, critical for real-time PCM streams at 50 frames/sec per call.
- **Source-generated JSON.** ARI serialization uses `System.Text.Json` source generation: `SerializeChannel` in 159 ns, `DeserializeChannel` in 299 ns for the minimal three-field fixture, no reflection.
- **Throughput.** 100 mixed AMI messages parsed in 25.8 µs → ~3.9 million messages/sec theoretical throughput on this hardware.

### Reproduce

```bash
dotnet run --project Tests/Verbara.Sdk.Benchmarks/ -c Release
```

Results are exported to `BenchmarkDotNet.Artifacts/results/` as CSV, HTML, and Markdown.

---

## Build and Test

```bash
# Build entire solution
dotnet build Verbara.Sdk.slnx

# Run all tests
dotnet test Verbara.Sdk.slnx

# Run a single test project
dotnet test Tests/Verbara.Sdk.Ami.Tests/

# Run tests by name filter
dotnet test Tests/Verbara.Sdk.Ami.Tests/ --filter "FullyQualifiedName~AmiProtocolReaderTests"

# Run benchmarks
dotnet run --project Tests/Verbara.Sdk.Benchmarks/

# Integration tests (requires Docker)
docker compose -f docker/docker-compose.test.yml up --build
```

All projects enforce `TreatWarningsAsErrors`. The build must produce zero warnings. Central package management is handled via `Directory.Packages.props`.

---

## Project Structure

```
Verbara.Sdk/
|-- src/          # 29 packages: 9 core, 8 Voice AI, 4 Push, 2 Sessions stores (Redis, Postgres),
|                 # 2 Cluster (Primitives, Postgres), Data.Npgsql, Resilience, OpenTelemetry,
|                 # and the Ami.SourceGenerators analyzer
|-- Examples/     # 25 runnable example applications (see Examples/README.md)
|-- Tests/        # unit, functional and integration test projects, plus the benchmarks
|-- tools/        # AOT canary and repository scripts
+-- docker/       # Asterisk test image and Docker Compose stacks for 22, 23 and 24
```

---

## DI Registration Reference

### Core -- `AddVerbara`

<!-- skip-doc-snippet -->
```csharp
// Lambda configuration
services.AddVerbara(options =>
{
    // AMI connection (required)
    options.Ami.Hostname = "pbx.local";
    options.Ami.Port = 5038;           // default
    options.Ami.Username = "admin";
    options.Ami.Password = "secret";

    // FastAGI server (optional)
    options.AgiPort = 4573;
    options.AgiMappingStrategy = new SimpleMappingStrategy();

    // Event pump tuning (optional)
    options.Ami.EventPumpCapacity = 20_000; // default
});

// Or from IConfiguration
services.AddVerbara(configuration);
```

Registers: `IAmiConnection`, `VerbaraServer`, `ChannelManager`, `QueueManager`, `AgentManager`, `ICallSessionManager`, `FastAgiServer` (if AGI port configured).

### Voice AI

<!-- skip-doc-snippet -->
```csharp
// AudioSocket server
services.AddAudioSocketServer(o => o.Port = 9091);

// STT providers (pick one)
services.AddDeepgramSpeechRecognizer(o => o.ApiKey = "...");
services.AddWhisperSpeechRecognizer(o => { o.ApiKey = "..."; });
services.AddAzureWhisperSpeechRecognizer(o => { o.Endpoint = "..."; o.ApiKey = "..."; });
services.AddGoogleSpeechRecognizer(o => o.CredentialsJson = "...");

// TTS providers (pick one)
services.AddElevenLabsSpeechSynthesizer(o => { o.ApiKey = "..."; o.VoiceId = "..."; });
services.AddAzureSpeechSynthesizer(o => { o.SubscriptionKey = "..."; o.Region = "..."; });

// Pipeline with your handler
services.AddVoiceAiPipeline<MyConversationHandler>();

// Or OpenAI Realtime (voice-to-voice, no separate STT/TTS needed)
services.AddOpenAiRealtimeBridge(o => { o.ApiKey = "..."; o.Model = "gpt-realtime"; });
```

---

## Key Types

| Type | Namespace | Purpose |
|------|-----------|---------|
| `IAmiConnection` | `Verbara.Sdk.Ami` | Send actions, receive events/responses |
| `ManagerAction` | `Verbara.Sdk` | Base class for all 118 AMI actions |
| `ManagerEvent` | `Verbara.Sdk` | Base class for all 223 AMI events |
| `VerbaraServer` | `Verbara.Sdk.Live` | Top-level live model: channels, queues, agents |
| `ChannelManager` | `Verbara.Sdk.Live` | Real-time channel tracking with secondary indices |
| `QueueManager` | `Verbara.Sdk.Live` | Real-time queue tracking with member reverse index |
| `AgentManager` | `Verbara.Sdk.Live` | Real-time agent state tracking |
| `VerbaraServerPool` | `Verbara.Sdk.Live` | Multi-server federation with agent routing |
| `ICallSessionManager` | `Verbara.Sdk.Sessions` | Call session correlation and lifecycle |
| `FastAgiServer` | `Verbara.Sdk.Agi` | FastAGI TCP server |
| `AgiChannel` | `Verbara.Sdk.Agi` | Per-call AGI command interface |
| `AriClient` | `Verbara.Sdk.Ari` | ARI REST + WebSocket client |
| `IAudioSocketServer` | `Verbara.Sdk.VoiceAi.AudioSocket` | AudioSocket protocol server |
| `IConversationHandler` | `Verbara.Sdk.VoiceAi` | Voice AI pipeline callback interface |

---

## Conventions

- **Async-first.** All I/O returns `ValueTask` or `Task` with `CancellationToken` support.
- **Private fields.** `_camelCase` prefix (enforced by `.editorconfig`).
- **File-scoped namespaces.** Warning-level enforcement across all projects.
- **Test naming.** `Method_ShouldExpected_WhenCondition` (CA1707 suppressed in test projects).
- **Test stack.** xunit v3 (run on VSTest), FluentAssertions, NSubstitute.
- **AOT constraint.** No reflection at runtime. Source generators, `[JsonSerializable]`, `[OptionsValidator]`, and static dispatch only.

---

## See Also

- [Repository overview](../README.md)
- [For decision-makers](README-commercial.md)
- [Pro (enterprise extension)](https://github.com/verbara/Verbara.Sdk.Pro)

---

## License

MIT. See [LICENSE](../LICENSE) in the repository root.
