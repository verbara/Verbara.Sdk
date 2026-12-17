# Verbara.Sdk.Ari

Asterisk REST Interface (ARI) client for .NET 10 with Native AOT support.

## Features

- REST client for 10 ARI resources (Channels, Bridges, Playbacks, Recordings, Endpoints, Applications, Sounds, DeviceStates, Asterisk, Mailboxes)
- WebSocket event streaming with 46 event types
- AOT-safe JSON serialization via `System.Text.Json` source generation
- Automatic reconnection with exponential backoff
- AudioSocket server for real-time audio streaming
- `System.Diagnostics.Metrics` for observability

## Quick Start

```csharp
var client = new AriClient(Options.Create(new AriClientOptions
{
    BaseUrl = "http://pbx.example.com:8088",
    Username = "admin",
    Password = "secret",
    Application = "myapp"
}), logger);

await client.ConnectAsync();

// Subscribe to events
client.Subscribe(Observer.Create<AriEvent>(evt =>
{
    if (evt is StasisStartEvent start)
        Console.WriteLine($"Channel entered Stasis: {start.Channel?.Name}");
}));

// REST operations
var channels = await client.Channels.ListAsync();
var bridge = await client.Bridges.CreateAsync("mixing", "mybridge");
await client.Bridges.AddChannelAsync(bridge.Id!, channels[0].Id!);
```

The token you hand `ConnectAsync` bounds the dial only: cancelling it once the connect has returned (a host's start
or stopping token, a request token) does not end the connection, its events or a reconnect. End the connection with
`DisconnectAsync` or by disposing the client. A client you have disposed cannot be used again: its `ConnectAsync` throws
`ObjectDisposedException` and dials nothing (with `EventsEnabled = false` it still returns, having nothing to dial). One you
only disconnected can connect again.

## Connecting again after a loss

With `AutoReconnect` off nothing reconnects a lost connection: the client reads `Disconnected`, whether Asterisk closed it
or the network cut it, and the events it had already received are still delivered. If you call `ConnectAsync` while they
are:

- The connect does not wait for them. It returns once the new connection is up, and the client reads `Connected` then, so
  an observer still handling one of those events can wait for `IsConnected`.
- Observers get the lost connection's events first, then the new connection's, in order and never two at once.
- Until the lost connection's events are done, the new connection's wait in its own buffer of 20,000 events. If that
  buffer fills, each new event discards the oldest one in it, counted on `ari.events.dropped` with `reason=buffer_full`.
  The lost connection's events are not discarded. Each connection lost while one event is still being handled keeps a
  buffer of its own until its turn comes, so the memory behind an observer that never returns grows with every loss.
- `DisconnectAsync` and `DisposeAsync` end both: they wait for the event being handled, and no event of either connection
  is delivered after they return. What was left is counted with `reason=caller_ending`. Called from inside an observer's
  event, they cannot wait for that event, and no event follows it.

A connect whose client is disconnected or disposed before it is ready ends with `OperationCanceledException`, and the
client keeps no buffer, events loop or connection of it.

## One connection at a time

A client has one live connection, and `ConnectAsync` never leaves another one behind it:

- **While an earlier `ConnectAsync` has not returned** (`State` reads `Connecting`), another one throws
  `InvalidOperationException` and dials nothing, as an AMI connection's does. The first goes on. Await it, or end it with
  `DisconnectAsync`. A hosted client is connected by its host: wait for the host to start instead of connecting it yourself.
- **On a client that reads `Connected` or `Reconnecting`**, `ConnectAsync` takes that connection's place. It closes it with a
  close frame, waits for Asterisk's answer for at most 5 seconds (or stops the redial), and then dials. The events already
  received are delivered first. If the new dial fails, the client has no connection and reads `Faulted`.

You can also connect again without waiting for `DisconnectAsync` to return. The new connection's events wait for the one
still being handled, and what is left of the old connection changes neither the new one nor the state.

## Closing

Every ending the SDK starts on an open WebSocket sends a close frame first, and every close Asterisk sends is answered:

- **`DisconnectAsync`** sends its close before the events loop stops reading, then waits for Asterisk's answering close
  up to the existing 5-second bound, or until the token you passed is cancelled, whichever comes first. The token never
  suppresses the frame: a disconnect whose token is already cancelled (a host's stopping token in a `finally`) still
  sends it, then lets the connection go without waiting. A disconnect does not start a reconnect, even with
  `AutoReconnect` on.
- **A second ending** (another `DisconnectAsync`, or disposing the client while a disconnect is under way) leaves the close
  to the first and waits for it (not for the answer, if its own token is cancelled), and for the event an observer is still
  handling. The observers' `OnCompleted` always comes after that event, also when the client is disposed from inside it.
- **A close Asterisk sends** is answered with one close before the socket is released and before any reconnect the
  `AutoReconnect` policy allows. With `AutoReconnect` off the client then reads `Disconnected`.
- **Disposing the client** while it reconnects (in its backoff, or in a dial the far end holds) ends with
  `Disconnected`, as a disposal of a connected client does.
- **`AriOutboundListener.StopAsync`** stops accepting, sends every open connection its close at the same time and waits
  for the answers under one shared one-second bound; the stop's token can end that wait but never suppresses a frame.
  A connection that has not answered by then is aborted before it is released. Every connection's end logs
  `Connection closed` (Debug); an idle timeout also logs `Idle timeout` (Warning); a stop, or a close bound that runs
  out during a stop or the connection's own disconnect, logs no error. Only a transport failure logs
  `Connection error` (Error).

What this costs, measured on Asterisk 22.12.0-rc2, 23.6.0-rc2 and 24.0.0-rc2 against the full functional test stack:

| Ending | Result | Latency |
|---|---|---|
| A client close on `/ari/events` (settled, right after connect, events flowing; 100 runs per cell, two independent runs) | Asterisk answered 900/900 in each run | answer p50 at most 0.19 ms, max 7.9 ms |
| A close sent to Asterisk's outbound WebSocket client, 1, 10 or 50 connections at once (10 rounds each, two independent runs) | Asterisk answered 1,830/1,830 in each run | answer max 6.5 ms with 50 connections |
| A generic host stopping 1 or 10 `AriConnectionHostedService` instances (20 stops each) | 660/660 sessions ended `Disconnected` | stop p50 0.16–0.19 ms (1), 0.55–0.65 ms (10), max 7.1 ms |

The bounds are there for an Asterisk, proxy or network that does not answer; none of these runs came near them.

## Connection attempts

One `ConnectAsync` call or automatic reconnect attempt can open more than one TCP connection within the existing
five-second connect bound. The .NET HTTP transport can retry a connection that closes before an upgrade response;
these transport retries are separate from the ARI client's automatic reconnect policy.

With .NET SDK 10.0.402 and runtime 10.0.13, twenty independent failed caller dials per loopback-peer shape recorded:

| Peer behavior | TCP connections per caller dial |
|---|---:|
| Accept, then close immediately with FIN | 4 |
| Accept, then reset immediately with RST | 1–4 |
| Reply HTTP 401 or HTTP 503 | 1 |

These are measured framework-specific counts, pinned by `AriDialConnectionCountTests`; a framework upgrade may
change them. They are not a runtime-independent limit for every network. Measurements against Asterisk on the same
framework also found one TCP connection for a wrong password or direct refusal, and one to four when a proxy accepted
and closed while Asterisk was stopped. Additional starts matched HTTP transport retry events; no extra SDK retry layer
was observed. The client does not suppress or replace the runtime's transport retries.

## REST-only clients

A client you use only for REST calls can stay off the events WebSocket:

```csharp
var client = new AriClient(Options.Create(new AriClientOptions
{
    BaseUrl = "http://pbx.example.com:8088",
    Username = "admin",
    Password = "secret",
    Application = "myapp",
    EventsEnabled = false
}), logger);
```

With `EventsEnabled = false`, or `Asterisk:Ari:EventsEnabled` set to `false` through `AddVerbara`, the client opens no
events WebSocket, registers no Stasis application, runs no reconnect loop and keeps no event buffer, so it cannot replace
another client's application. The client reads the option once, when it is built. On such a client:

- `State` reads `RestOnly` until the client is disposed, and `IsConnected` reads `false`.
- `ConnectAsync` and `DisconnectAsync` do nothing and need no Asterisk, also through
  `IAriClientFactory.CreateAndConnectAsync`.
- `Subscribe` throws `InvalidOperationException` naming the option, so code that waits for events fails where the
  mistake is.
- The `ari` health check asks. Each run sends one `GET /ari/asterisk/ping`, bounded at 5 s: an answer reads `Healthy`
  and anything else reads `Unhealthy`, on that run. A client with events sends nothing from this check.

The option's name says less than it takes away. Measured with no WebSocket open, on Asterisk 20.20.1, 22.11.0, 22.12.0-rc2,
23.5.0, 23.6.0-rc2 and 24.0.0-rc2, 18 times per operation:

| What you do | What Asterisk does |
|---|---|
| `hold`/unhold a channel in **another** client's Stasis application | `204` 18/18, with `ChannelHold` seen on the other leg |
| `hold` a channel in the dialplan, in no Stasis application | `409 Channel not in Stasis application` 18/18, `AriConflictException` here |
| Originate, `GET`, a variable and `DELETE` on a dialplan channel | 2xx 18/18 |
| Originate into an application nobody registered | `200` with state `Down` 18/18, then the channel is gone within 2 ms |

- So this client controls channels another client registered, and dialplan channels only for those four operations. The
  `409` is ARI's own rule and not the missing socket: the same client, in the same state, gets `204` on a channel in
  Stasis.
- `hold` was measured with this client only: a `hold` outside Stasis from a client with a WebSocket was not. `mute` and
  `moh` were not measured with it.
- The `200` cannot tell whether anyone registered the application, so neither `State` nor the health check can.
  `Application` stays required, and on this client it has to name an application **someone else** registers, or the
  caller has to pass one to `Channels.CreateAsync`. Nothing checks it.
- `Channels.OriginateAsync` with an extension runs the dialplan and sends no application, on any client. Without one it
  sends `Application`.
- The client, its hosted service and its health check need no reachable Asterisk for a host to start. A host built by
  `AddVerbara` still needs AMI at start: the AMI connection dials then, and a failed dial stops the host. A host that
  wants only REST registers the client with `AddVerbaraAri` from `Verbara.Sdk.Hosting`, which registers nothing of AMI:

  ```csharp
  builder.Services.AddVerbaraAri(options =>
  {
      options.BaseUrl = "http://pbx.example.com:8088";
      options.Username = "admin";
      options.Password = "secret";
      options.Application = "myapp";
      options.EventsEnabled = false;
  });
  ```

  That host starts and stops with no Asterisk reachable, and its `ari` check reads `Unhealthy` until Asterisk answers.

## Blocking on a call

None of the package's own awaits resumes on the caller's `SynchronizationContext`. A thread that blocks on a client's
`ConnectAsync`, `DisconnectAsync` or `DisposeAsync`, on any REST call, on an audio stream's `ReadFrameAsync`,
`WriteFrameAsync`, control command or `DisposeAsync`, or on an audio server's `StopAsync` or `DisposeAsync`, from a
single-threaded context such as a UI thread, is not needed for the call to finish. Your own `await` still resumes on your
context.

Do not count on the thread that completes a sequence on a disposal: a client's event subscription, a stream's
`StateChanges` or a server's `OnStreamConnected`. The completion arrives off your context when the disposal had to wait
for something first, as it does with a live connection, and can arrive on it when nothing was left to wait for, as after a
`DisconnectAsync` or a `StopAsync`. If the handler needs your UI thread, post to it; one that blocks on that thread
(`Send`, `Dispatcher.Invoke`) while the thread is blocked on the same disposal waits for itself.

## An AudioSocket stream nobody reads or writes

`AudioSocketServer` hangs up an announced stream whose first `ReadFrameAsync` or `WriteFrameAsync` has not come within
`AudioServerOptions.UnservedStreamTimeout` (30 s by default): it writes one AudioSocket hangup frame and closes the
connection, so on Asterisk 20 and later the caller goes back to the dialplan instead of being held in silence. It logs a
Warning naming the channel id and counts the stream on `audio.streams.unserved` (tag `audio.transport=audiosocket`).

- The clock starts when the stream is announced on `OnStreamConnected`. A stream with no observer is kept until the
  deadline like any other, so a consumer can still find it through `GetStream` and read it.
- It is a deadline for the first touch, not an inactivity timeout: a stream read or written once is never ended by it.
- `Timeout.InfiniteTimeSpan` turns it off. Zero, a negative value other than that, or one longer than a timer can be
  armed for makes `StartAsync` throw `ArgumentOutOfRangeException`.
- It applies to the AudioSocket server only: `WebSocketAudioServer` ignores it.
- `IdleTimeout` does not close an idle stream. It bounds only the wait for an AudioSocket connection's identification
  frame and the read of a WebSocket connection's upgrade request.

## Observers

An observer that throws stops neither the other observers nor the client. The event goes on to the next observer, later
events keep arriving, on that connection and after a reconnect, and `DisposeAsync` still releases everything. Each failure
logs one Warning, `[ARI] Observer threw on <EventType>` (or `completion` or `error` at the end of the stream), with the
exception, and adds one to `ari.events.subscriber_faults`. It is not a dropped event.

What this cannot do for you:

- An observer subscribed directly stays subscribed. One composed through an Rx operator (`Where`, `Select`, `OfType`, …) is
  ended by that operator on its first failure: the failure is reported, and that subscription gets nothing more.
- Only what throws on the delivering thread is caught. An `async void` handler or a task nobody awaits fails outside it.
- An observer that blocks still holds every later event, and `OutOfMemoryException` is not caught.

The outbound listener follows the same rule, from 2.11.0. An observer of `OnConnectionAccepted` or of an
`AriOutboundConnection`'s `Events` that throws loses only its own call: the connection stays open, tracked and read, the
other observers are still told, and the listener's `DisposeAsync` finishes. Each failure logs one Warning,
`[AriOutbound] OnConnectionAccepted observer threw on <Notification>` or `[AriOutbound] Events observer threw on
<EventType>`, with the exception, and adds one to `ari.outbound.subscriber_faults` (tag `surface`: `connection_accepted`
or `events`). Up to 2.10.x such an observer closed the connection. To refuse a connection, call `DisconnectAsync` on it
instead of throwing.

## Documentation

- [High-Load Tuning Guide](../../docs/guides/high-load-tuning.md)
- [Asterisk Version Compatibility](../../docs/guides/asterisk-version-compatibility.md)
