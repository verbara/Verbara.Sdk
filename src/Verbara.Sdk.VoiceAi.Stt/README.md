# Verbara.Sdk.VoiceAi.Stt

Speech-to-text providers for [Verbara.Sdk.VoiceAi](https://www.nuget.org/packages/Verbara.Sdk.VoiceAi) turn-based pipelines. **7 providers**, each implementing `ISpeechRecognizer` from `Verbara.Sdk.VoiceAi`. Native AOT, zero reflection, hand-rolled HTTP/WebSocket clients (no vendor SDK dependencies). MIT licensed.

## Providers

| Provider | Mode | Notes |
|----------|------|-------|
| **Deepgram** | Streaming WebSocket | Nova-2 model. Production default. Deepgram publishes first-word latency near 150 ms for streaming ([Deepgram — Understanding and Reducing Latency in Speech-to-Text APIs](https://deepgram.com/learn/understanding-and-reducing-latency-in-speech-to-text-apis), accessed 2026-09-20). |
| **Whisper** (local) | Batch | Self-hosted whisper.cpp / OpenAI Whisper API endpoint. Air-gapped option. |
| **Azure Whisper** | Batch | Azure OpenAI Whisper deployments. Same format as `Whisper` with Azure auth. |
| **Google Speech** | Streaming gRPC over HTTP/2 | Standard model. Multi-language support. |
| **Cartesia (Ink-Whisper)** | Streaming WebSocket | Newer entrant; competitive latency at lower cost. |
| **AssemblyAI (Universal)** | Streaming WebSocket | Universal-2 model with strong technical/code recognition. |
| **Speechmatics** | Streaming WebSocket | Enterprise-grade with fine-grained punctuation/casing. |

All providers report metrics via the `Verbara.Sdk.VoiceAi.Stt` `Meter` (latency histogram, request counters, error counters tagged by provider name). Health checks (`SttHealthCheck`) auto-registered when the recognizer is added through DI.

## Failures

Every recognizer reports a provider failure by throwing `SpeechProviderFailureException` from the `await foreach` over
`StreamAsync`; its `Signal` says how the failure arrived. On the batch providers (Whisper, Azure Whisper, Google) a reply
whose HTTP status is not 2xx is a failure with `Signal = HttpStatus` and the status in `Code` (`"401"`, `"429"`); the
message carries the start of the reply body, at most 512 characters, with the recognizer's own API key masked. A
request that gets no HTTP answer at all (a refused connection, a name or TLS handshake that fails, or the `HttpClient`
timeout while your token is not cancelled) is a failure with `Signal = Transport`, no `Code`, and the client's own
exception as `InnerException`. These providers read the whole reply before judging it, so a reply whose body is cut
off, or not finished within the `HttpClient` timeout, is also `Transport` with no `Code`, even when its status line
arrived. Cancelling your token still throws `OperationCanceledException`. A reply
body the recognizer cannot read is a failure too, reported with the body verbatim in the message. That includes a body
that is not JSON, a self-hosted server that answers HTTP 200 with its own error object, and a Whisper reply without its
required `text` field. A streaming provider does not end the session for one message it cannot read, such as a
Deepgram result without `alternatives` or `transcript`: it counts the message and skips it.

## Install

```sh
dotnet add package Verbara.Sdk.VoiceAi.Stt
```

You almost always want `Verbara.Sdk.VoiceAi` (the orchestration package) too:

```sh
dotnet add package Verbara.Sdk.VoiceAi
```

## Quick start (Deepgram)

```csharp
using Verbara.Sdk.VoiceAi.Stt.DependencyInjection;

services.AddDeepgramSpeechRecognizer(o =>
{
    o.ApiKey = configuration["Deepgram:ApiKey"]!;
    o.Model = "nova-2";
    o.Language = "en-US";
});
```

The recognizer is now resolvable as `ISpeechRecognizer` and registered with the VoiceAi pipeline. Connect AudioSocket on the Asterisk side and you have a streaming STT bridge.

## Per-provider DI extensions

Each provider has its own `Add*SpeechRecognizer` extension (in `Verbara.Sdk.VoiceAi.Stt.DependencyInjection`):

```csharp
services.AddDeepgramSpeechRecognizer(o => { ... });
services.AddWhisperSpeechRecognizer(o => { ... });
services.AddAzureWhisperSpeechRecognizer(o => { ... });
services.AddGoogleSpeechRecognizer(o => { ... });
services.AddCartesiaSpeechRecognizer(o => { ... });
services.AddAssemblyAiSpeechRecognizer(o => { ... });
services.AddSpeechmaticsSpeechRecognizer(o => { ... });
```

## Examples

- `Examples/VoiceAiExample/` — Deepgram + ElevenLabs + echo handler (default end-to-end demo).
- `Examples/VoiceAiAssemblyAiExample/` — AssemblyAI Universal-2.
- `Examples/VoiceAiSpeechmaticsExample/` — Speechmatics enterprise STT.
- `Examples/VoiceAiCartesiaExample/` — Cartesia Ink-Whisper STT + Sonic-3 TTS.

## Native AOT

All HTTP/WebSocket clients hand-rolled with `HttpClient` / `ClientWebSocket`. JSON serialization via source-generated `JsonSerializerContext` (`VoiceAiSttJsonContext`). 0 trim warnings. No vendor SDKs by design: the vendor SDKs surveyed rely on reflection-based serialization and transitive dependencies that block `PublishAot=true` downstream.

## License

MIT. Part of the [Verbara.Sdk](https://github.com/verbara/Verbara.Sdk) project.
