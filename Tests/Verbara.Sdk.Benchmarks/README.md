# Verbara.Sdk.Benchmarks

Micro-benchmarks for the SDK's hot paths, driven by [BenchmarkDotNet](https://benchmarkdotnet.org/).

## What's measured

| Benchmark class | Target |
|-----------------|--------|
| `AmiProtocolReaderBenchmark` | AMI message parse (bytes → raw `AmiMessage`; no typed event or dispatch) |
| `AmiProtocolWriterBenchmark` | AMI action serialize (`AmiAction` → bytes) |
| `ActionCorrelationBenchmark` | Request/response correlation via `ConcurrentDictionary<string, TCS>` |
| `AsyncEventPumpBenchmark` | Channel-based event pump throughput |
| `EventDeserializerBenchmark` | Source-generated `EventDeserializer` lookup |
| `ParkingEventDeserializeBenchmark` | Source-generated deserializer on a captured `Newchannel` and a captured `ParkedCall` (prefixed `Parkee` members) |
| `ChannelManagerBenchmark` | `ChannelManager` O(1) lookups (primary + secondary index) |
| `ChannelLocationFollowBenchmark` | `ChannelManager.OnNewExten` per-report cost on 1,000 held channels (fresh and at the 100-entry history bound) and the cost of reading `ExtensionHistory` |
| `QueueManagerBenchmark` | `QueueManager` per-event cost of member, device, caller-status, abandon and join/leave events, with and without one subscriber |
| `ConferenceManagerBenchmark` | `ConferenceManager` per-event cost of a participant's mute change (with and without one subscriber), of a join and leave, and of a reconcile that removes participants |
| `AgentManagerBenchmark` | `AgentManager` per-event cost of a pause change and of an answered queue call (`AgentStateChanged` then `AgentConnected`), with and without one subscriber |
| `BridgeManagerBenchmark` | `BridgeManager` per-event cost of a channel entering and leaving a bridge and of a blind transfer, with and without one subscriber |
| `CircuitBreakerBenchmark` | `CircuitBreakerState` per-call cost and allocation of the closed path (`ShouldAllow` + `RecordSuccess`) and of one trip, probe and close cycle |
| `ObserverDispatchBenchmark` | Observer fan-out loop re-implemented over no-op observers (not `AmiConnection` dispatch) |
| `ConcurrentThroughputBenchmark` | AMI end-to-end on a single connection |
| `AriJsonBenchmark` | ARI source-generated JSON deserialization |
| `AriParseEventBenchmark` | ARI WebSocket event parse |
| `AriAwaitPathsBenchmark` | ARI awaits that suspend and that complete at once: frame reads and writes on both audio streams, the AudioSocket pumps, the event receive loop and one REST call |
| `AudioSocketBenchmark` | AudioSocket frame framing/unframing |
| `VoiceAiBenchmarks` | STT/TTS `ProviderName` virtual vs `GetType().Name` fallback (v1.10.0+) |
| `SessionDialPairBenchmark` | What the session manager pays per call to keep the caller's open dials (one dial, two at once), over the SDK's AMI connection and over one that gives no proof; `--control-dial-pair` runs its untimed control |
| `SessionsBackendsBenchmark` | `ISessionStore` (Redis + Postgres) via Testcontainers — **known flaky under BDN's iteration isolation**, use `PostgresLatencyBenchmark` / `RedisLatencyBenchmark` xunit `Fact`s instead for stable numbers |

## Running

**All benchmarks** (long — typically 20-40 min on a Ryzen 9 9900X):

```sh
dotnet run -c Release --project Tests/Verbara.Sdk.Benchmarks/
```

**A single class** (fast feedback loop):

```sh
dotnet run -c Release --project Tests/Verbara.Sdk.Benchmarks/ -- \
    --filter "*VoiceAi*"
```

**Smoke test only** (1 iteration, no statistical validity — for CI gating only):

```sh
dotnet run -c Release --project Tests/Verbara.Sdk.Benchmarks/ -- \
    --filter "*ChannelManager*" --iterationCount 1 --warmupCount 1
```

## Reading the output

Every run writes artifacts under `BenchmarkDotNet.Artifacts/results/`:

- `*.md` — Markdown table (the curated figures go to `performance-record.json` in this directory when you rerun the official suite)
- `*.csv` — CSV for scripting / charting
- `*.html` — interactive HTML report
- `*.log` — verbose log (attach for regressions)

The column `Ratio` compares each case against the benchmark marked `[Benchmark(Baseline = true)]` — use it to see perf deltas at a glance.

## Official baseline

The canonical numbers published in the README's Performance table, and recorded in [performance-record.json](performance-record.json), were captured on:

| Dimension | Value |
|-----------|-------|
| CPU | AMD Ryzen 9 9900X (12C/24T, 4.4 GHz base) |
| RAM | 64 GB DDR5-6000 |
| OS | Debian 13 (bookworm) 6.12.x kernel |
| .NET | 10.0.x (pinned in `global.json`) |
| BenchmarkDotNet | 0.14.0 |
| Governor | `performance` |

Re-runs on different hardware will scale roughly linearly for ALU-heavy paths and drift more for allocation-sensitive paths.

## Updating the published figures

1. Run the full suite: `dotnet run -c Release --project Tests/Verbara.Sdk.Benchmarks/`
2. Pick the `*.md` reports you want to cite from `BenchmarkDotNet.Artifacts/results/`.
3. Update `performance-record.json` first, in its own reviewed commit — note the date, runtime and machine — then the README table it binds (`PerformanceTableCoherenceTests` fails the build while the two disagree).
4. Commit under `docs(bench):`.

The raw `BenchmarkDotNet.Artifacts/` directory is in `.gitignore` — only the curated record is versioned.
