# Verbara.Sdk.Push.Nats

NATS bridge for `Verbara.Sdk.Push`. The bridge subscribes to the in-process Push bus and republishes every event to a NATS subject derived from the event's `TopicPath`. This unlocks multi-node deployments: one NATS cluster, N SDK instances, each fans out local events to the cluster for topic-based filtering by remote subscribers.

This is the .NET answer to the Go-based `ari-proxy` pattern: keep the SDK's local Rx bus as the source of truth, let NATS be the transport when you need horizontal scale.

## Usage

```csharp
using Verbara.Sdk.Push.Hosting;
using Verbara.Sdk.Push.Nats;

builder.Services.AddVerbaraPush()
                .AddPushNats(opts =>
                {
                    opts.Url = "nats://nats.internal:4222";
                    opts.SubjectPrefix = "asterisk.sdk";
                    opts.Username = "sdk-bridge";
                    opts.Password = builder.Configuration["NATS_PASSWORD"];
                    opts.ConnectTimeoutSeconds = 10;
                });
```

## Subject translation

The bridge maps Push topic paths to NATS subjects by replacing separators with `.`, skipping empty segments, and sanitizing characters that NATS forbids. Example:

| Push `TopicPath` | NATS subject (prefix `asterisk.sdk`) |
|------------------|--------------------------------------|
| `push.channels.uniqueid-42` | `asterisk.sdk.push.channels.uniqueid-42` |
| `push/channels/uniqueid-42` | `asterisk.sdk.push.channels.uniqueid-42` |
| `queues/42/agent state` | `asterisk.sdk.queues.42.agent_state` |
| `calls.*.ended` | `asterisk.sdk.calls._.ended` (wildcards are disallowed in subjects — they become `_`) |

Both `.` and `/` are accepted as input separators so callers are not locked into one convention.

## Extension points

- **Custom payload shape:** implement `INatsPayloadSerializer` and register as singleton before `AddPushNats`. The default serializer emits the same envelope as `Verbara.Sdk.Push.Webhooks`, so downstream consumers can treat both transports interchangeably.

## Observability

Counters on the `Verbara.Sdk.Push.Nats` meter:

- `asterisk.push.nats.events.published`: events handed to the NATS client. It is not a receipt from the broker.
- `asterisk.push.nats.events.failed`: events not known to have been handed over, because they were not serialized, the client refused them, or they were still waiting when the bridge stopped.
- `asterisk.push.nats.events.received`
- `asterisk.push.nats.events.skipped`
- `asterisk.push.nats.events.decode_failed`

Enroll via `Verbara.Sdk.OpenTelemetry.WithAllSources()` — the meter name is already registered in `VerbaraTelemetry.MeterNames`.

## Stopping, and what can be lost

The bridge keeps events only in memory. While the broker is away they wait inside the process, and the NATS client sends them when it reconnects. When the host stops:

- **The client is connected.** The stop lets the publishes in flight finish and asks the broker to confirm that it read them (a NATS `PING`). It waits for at most two seconds, and never past the host's shutdown token. Then it closes the connection.
- **The client is not connected.** The stop does not wait. It counts the waiting events and ends.
- **The bridge is disposed without a stop.** It does not wait either.

Every event the bridge took is counted once. An event lost to an `OutOfMemoryException` is counted at once and without a line; the exception is not handled and reaches `TaskScheduler.UnobservedTaskException`. The ones a stop gave up are added to `asterisk.push.nats.events.failed`, and one Warning (event id 13) gives their number:

```text
NATS bridge stopped with 50 event(s) still waiting, given up and counted as failed; any events handed over before the stop were not confirmed by the broker
```

The number can be 0: then every event was handed to the client, but the broker did not confirm the last ones, and they stay counted as published. A publish that still has no outcome one second after the stop cancelled it is counted as failed, even if it succeeds later.

A stopped bridge can be started again. It opens a new connection, and its count of waiting events begins at zero. A start waits for a stop that is still in progress, does nothing if the bridge already runs, and throws `ObjectDisposedException` if the bridge was disposed.

Four limits:

- An event sent on a connection that is already broken, before the client notices, is counted as published and can be lost. Core NATS has no receipt per message.
- Events that waited during an outage can arrive in another order. `occurredAt` in the envelope orders them.
- An event the Push bus has not delivered to the bridge when the bridge's stop begins is neither sent nor counted. The bus delivers in the background, so an event that a service publishes in its own `StopAsync` is normally lost, whatever the order in which the services were registered. Publish what must arrive well before the host begins to stop.
- A process that is killed reports nothing.

## Subscribe side

- Enabled by setting `Subscribe = new NatsSubscribeOptions { ... }`: the bridge consumes from NATS if and only if `Subscribe` is non-null. `PublishOnly` is kept only for compatibility with v1.12 configurations.
- `SkipSelfOriginated` then requires `NodeId`, and startup validation refuses the configuration without it (loop prevention).
- Remote events arrive on the local bus as `RemotePushEvent`.
- JetStream and durable replay are out of scope for this MIT package.
