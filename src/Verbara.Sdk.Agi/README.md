# Verbara.Sdk.Agi

FastAGI and AsyncAGI server for .NET 10 with Native AOT support.

## Features

- FastAGI TCP server with concurrent connection handling
- 52 AGI commands (Answer, Hangup, Playback, Record, SayDigits, etc.)
- Script mapping strategies (Simple, Resource-based)
- Zero-copy I/O via `System.IO.Pipelines`
- `ExecAsync` returns the dialplan application's own value (from 2.12.0): `0` means the application ran (a `Dial` that reaches no one returns `0`; read `DIALSTATUS` for its outcome), `-1` that it asked the dialplan to stop, which is not the same as a hangup (`Dial` without `g` and `Queue` return it when the party who answered hangs up first, with the caller still up); an application Asterisk does not have throws `AgiApplicationNotFoundException`
- Asterisk's `HANGUP` notice is not read as a reply (from 2.12.0): the reader sets it aside and returns the command's own reply, and `HangupNoticeReceived` reports it. After it Asterisk still answers `GET VARIABLE` with the value, and refuses commands that need a live channel with `511` (`AgiHangupException`)
- Every command object and helper sends your text quoted and escaped (from 2.12.0), `EXEC` and its application's argument string included: pass file names, variable names, values and application arguments as the text itself, with no quotes or escapes of your own. `AgiCommand` and `SendCommandAsync(string)` send their text as given
- `StreamFileAsync` returns `'\0'` when no key stopped the file, and `GetVariableAsync` returns `null` for a variable with no value (from 2.12.0)
- One command runs at a time on a channel (from 2.12.0). A command line Asterisk cannot read as one command (over 8191 bytes, or holding CR, LF or NUL) throws `ArgumentException` before anything is sent, and the value reads (`GetVariableAsync`, `GetFullVariableAsync`, `DatabaseGetAsync`) return a value holding line feeds whole, and through raw `SendCommandAsync` a value reply that does not end on its line throws `AgiException` and stops the channel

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

## Blocking on a call

No command of an `AgiChannel`, and no stop of a `FastAgiServer`, resumes on the caller's `SynchronizationContext` (from
2.12.0). A thread that blocks on one from a single-threaded context, such as a UI thread, is not needed for the call to
finish. Your own `await` still resumes on your context. A server can be stopped or disposed again, also while another
stop or disposal is under way. The server runs `IMappingStrategy.Resolve` and the scripts on the thread pool, whatever
thread started it, also when a generic host that you start from a UI thread starts it. Scripts of different connections
run at the same moment: protect what they share, and post to your UI thread what must run there.

## Documentation

- [Asterisk Version Compatibility](../../docs/guides/asterisk-version-compatibility.md)
