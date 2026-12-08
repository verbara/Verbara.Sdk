# Verbara.Sdk.Agi

FastAGI and AsyncAGI server for .NET 10 with Native AOT support.

## Features

- FastAGI TCP server with concurrent connection handling
- 54 AGI commands (Answer, Hangup, Playback, Record, SayDigits, etc.)
- Script mapping strategies (Simple, Resource-based)
- Zero-copy I/O via `System.IO.Pipelines`
- `ExecAsync` returns the dialplan application's own value (from 2.12.0): `0` means the application ran (a `Dial` that reaches no one returns `0`; read `DIALSTATUS` for its outcome), `-1` that it asked the dialplan to stop, which is not the same as a hangup (`Dial` without `g` and `Queue` return it when the party who answered hangs up first, with the caller still up); an application Asterisk does not have throws `AgiApplicationNotFoundException`
- Asterisk's `HANGUP` notice is not read as a reply (from 2.12.0): the reader sets it aside and returns the command's own reply, and `HangupNoticeReceived` reports it. After it Asterisk still answers `GET VARIABLE` with the value, and refuses commands that need a live channel with `511` (`AgiHangupException`)

## Quick Start

```csharp
var server = new FastAgiServer(new FastAgiServerOptions
{
    BindAddress = "0.0.0.0",
    Port = 4573
}, new SimpleMappingStrategy(new Dictionary<string, Func<AgiChannel, Task>>
{
    ["hello.agi"] = async channel =>
    {
        await channel.AnswerAsync();
        await channel.StreamFileAsync("hello-world");
        await channel.HangupAsync();
    }
}), logger);

await server.StartAsync(cancellationToken);
```

## Documentation

- [Asterisk Version Compatibility](../../docs/guides/asterisk-version-compatibility.md)
