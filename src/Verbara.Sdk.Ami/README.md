# Verbara.Sdk.Ami

Asterisk Manager Interface (AMI) client for .NET 10 with Native AOT support.

## Features

- Full AMI protocol implementation (118 actions, 223 events, 14 response types)
- Zero-copy TCP parsing via `System.IO.Pipelines`
- Async event pump with configurable backpressure (`EventPumpCapacity`)
- MD5 challenge-response authentication
- Automatic reconnection with exponential backoff
- Source-generated serialization (no runtime reflection)
- `System.Diagnostics.Metrics` for observability

## Quick Start

```csharp
services.AddVerbara(options =>
{
    options.Ami.Hostname = "pbx.example.com";
    options.Ami.Username = "admin";
    options.Ami.Password = "secret";
});
```

```csharp
// Send an action
var response = await connection.SendActionAsync(new StatusAction());

// Subscribe to events
connection.Subscribe(Observer.Create<ManagerEvent>(evt =>
{
    Console.WriteLine($"Event: {evt.EventType}");
}));
```

## Connecting

`ConnectAsync` identifies the peer by the first line it sends. When that line is not the AMI protocol identifier
(for example, an SSH or HTTP server answers on the port), the connect fails as soon as the line arrives with
`AmiProtocolException`, and nothing is written to the peer. The exception message gives the number of bytes read,
never their text. A peer that accepts the connection and sends nothing still fails at `ConnectionTimeout` with
`OperationCanceledException`, because nothing on the wire tells it apart from a slow Asterisk.

That is the plain-TCP behaviour. With `UseSsl` the TLS handshake runs first, so the client's handshake has already
reached the peer, and a peer that is not a TLS server usually fails the handshake itself with `AuthenticationException`
or `IOException`. Only a peer that completes the handshake and then sends a line that is not the identifier fails
with `AmiProtocolException`.

None of the connection's own awaits resumes on the caller's `SynchronizationContext`. A thread that blocks on
`ConnectAsync`, `SendActionAsync`, `DisconnectAsync` or `DisposeAsync` from a single-threaded context, such as a UI
thread, is not needed for the call to finish. Your own `await` still resumes on your context.

## Sending an action the SDK does not type

`RawAction` sends any AMI action by its name and fields through the same connection, for example a `DAHDI*` action
or `LoggerRotate`:

```csharp
// Written as: Action: DAHDIDNDon, the connection's ActionID, DAHDIChannel: 1
var response = await connection.SendActionAsync(new RawAction("DAHDIDNDon").Add("DAHDIChannel", "1"));

// A listing action: the sequence ends at its ...Complete event, which it does not yield
await foreach (var peer in connection.SendEventGeneratingActionAsync(new RawAction("IAXpeers")))
    Console.WriteLine(peer.RawFields?["ObjectName"]);
```

Fields are written in the order added, and a repeated key is written each time. The name must be ASCII letters and
digits; a key ASCII letters, digits, `-`, `_`, `(` or `)`, and not `Action` or `ActionID`; a value holds no CR or LF.
Each is checked where the action is built and throws `ArgumentException`, which never includes the value. The answer
is read by the action's name: the response type of the typed action of that name when there is one, otherwise a
`ManagerResponse` whose `RawFields` hold every header. A name Asterisk does not register is answered by Asterisk with
`Response: Error`.

The connection refuses a `ManagerAction` subclass of your own with `ArgumentException` naming its type, before any
byte is written; send it as a `RawAction` instead. The connection's `Trace` log writes every sent field with its
value, raw actions included, so keep `Trace` off where a field carries a secret.

## Documentation

- [High-Load Tuning Guide](../../docs/guides/high-load-tuning.md)
- [Asterisk Version Compatibility](../../docs/guides/asterisk-version-compatibility.md)
