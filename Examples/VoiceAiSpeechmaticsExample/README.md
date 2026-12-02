# VoiceAiSpeechmaticsExample

Speechmatics full stack: Realtime v2 WebSocket STT + REST TTS, from the same vendor. Pitched for **enterprise multilingual deployments**; Speechmatics advertises speech-to-text in "55+ languages".

This example uses Spanish with the `enhanced` operating point and the `eleanor` voice for TTS.

## Prerequisites

- .NET 10 SDK
- Asterisk PBX with AudioSocket support
- Speechmatics API key (same key works for both STT and TTS)

## Setup

Set the key in `appsettings.json` or environment variables:

```json
{
  "Speechmatics": { "ApiKey": "..." }
}
```

## Run

```bash
dotnet run --project Examples/VoiceAiSpeechmaticsExample/
```

Point Asterisk's `AudioSocket()` dialplan at `127.0.0.1:9092`.

## What It Shows

- `AddAudioSocketServer` — raw audio from Asterisk on port 9092.
- `AddSpeechmaticsStt` — Realtime v2 WebSocket STT (Spanish, `enhanced` operating point).
- `AddSpeechmaticsTts` — REST synthesis, `eleanor` voice, Spanish.
- `AddVoiceAiPipeline<EchoConversationHandler>` — turn-based wiring.

## Why Speechmatics

- **Cost.** Speechmatics positions itself below the premium providers on list price. No figure is published here: a price is a third party's, it changes without notice, and a ratio between two vendors' price lists is our arithmetic on their data rather than anyone's published measurement.
- **Language coverage.** Speechmatics advertises "55+ languages" ([Speech to text](https://www.speechmatics.com/speech-to-text), accessed 2026-12-01). Its language list describes one Global Spanish model as accurate "across many accents", naming Mexico, Colombia, Argentina, Venezuela, Chile and Peru among them, and a separate bilingual Spanish–English pack ([Supported languages](https://docs.speechmatics.com/introduction/supported-languages), accessed 2026-12-01).
- **Latency.** Speechmatics documents partial transcripts returned in **under 500 ms** and final transcripts **as fast as 0.7 s**, with `max_delay` configurable between 0.7 s and 4 s ([Output – Realtime](https://docs.speechmatics.com/features/realtime-latency), accessed 2026-12-01). For voice agents the vendor recommends a `max_delay` of 0.7-1.5 s.
- **No official C# SDK.** This provider is a hand-rolled, AOT-clean wrapper.

## Key SDK Packages Used

- `Verbara.Sdk.VoiceAi.AudioSocket` — AudioSocket server.
- `Verbara.Sdk.VoiceAi.Stt` — Speechmatics recognizer.
- `Verbara.Sdk.VoiceAi.Tts` — Speechmatics synthesizer.
- `Verbara.Sdk.VoiceAi` — `IConversationHandler`, `AddVoiceAiPipeline`.
