# Changelog

All notable changes to this project will be documented in this file.

## [Unreleased]

### Added — BREAKING for implementers: `IDistributedLock.TryReleaseAsync` says whether a release removed the lock (#823)

`IDistributedLock` (`Verbara.Sdk.Cluster.Primitives`) gains `TryReleaseAsync(resource, owner, cancellationToken)`,
returning `ValueTask<bool>`: `true` when that call removed the entry naming `owner`, expired or not; `false` when it removed
nothing (never taken, already released, held by another owner, or acquired anew by the same owner while the call ran). Up to
2.11.x `ReleaseAsync` returned nothing, so a caller could not tell a release that freed its lock from a retry that found
it already taken over; the Postgres lock already had the deleted-row count and dropped it. A call that throws after the release was sent leaves unknown whether
the lock it set out to release was removed: it may have been, or may still be after the exception. `ReleaseAsync` keeps its
signature, and both shipped locks now implement it through `TryReleaseAsync`; the cases where it now throws are in the
entry on late releases below (#827). The member is abstract, so this is source-
and binary-breaking for an `IDistributedLock` of your own: its source stops compiling (`CS0535`) until it adds the
member, and a binary built against 2.11.x fails with `TypeLoadException` when the class is loaded. Add the member,
rebuild, and deploy it together with 2.12.0. See
[the migration guide](docs/guides/migration-2.12.0.md#idistributedlock-has-a-tryreleaseasync-that-says-whether-it-removed-the-lock).

### Fixed: an in-memory lock release no longer deletes the lock another owner just took (#823)

`InMemoryDistributedLock.ReleaseAsync` read the entry, checked the owner, then removed the entry by name. When another
owner took over the expired lock between those two steps, the old owner's release deleted the new owner's lock (4 152 to
5 040 of 20 000 raced runs before the fix, 0 after). The release is now a compare-and-remove, retried while the entry still
names the owner, so a renewal by the same owner at the same moment does not make it miss either, unless the release is
cancelled.

### Fixed — BREAKING: a lock release that arrives late no longer deletes the lock its owner acquired again (#827)

A `PostgresDistributedLock` release that was cancelled, timed out or lost its connection could still be on its way to the
server. Up to 2.11.x its `DELETE` compared only the owner, so when the same owner had acquired the lock again meanwhile,
the late `DELETE` removed the new lock and another owner could take it (20 of 20 forced runs against 2.11.0). A release now
reads the row's version (`xmin`) first and deletes that version only. Neither `ReleaseAsync` nor `TryReleaseAsync` removes a
lock the same owner acquired or renewed after the call ended or after its cancellation was requested, whichever came first.
The version check was measured on PostgreSQL 13, 17, 18 and 19 at the default READ COMMITTED isolation. No schema change.

What a caller can notice:

- A release on Postgres takes two round trips instead of one, and two more for each renewal by the owner that lands
  between them.
- `PostgresDistributedLock` throws `InvalidOperationException`, and the row stays, when the database refuses the `DELETE` (a
  trigger or a row-security policy), or when 100 `DELETE`s in a row removed nothing while the owner still held the lock (a
  trigger that writes the row again, or callers renewing it within milliseconds of each other). Up to 2.11.x `ReleaseAsync`
  returned as if it had released the lock.
- `InMemoryDistributedLock` now honours the cancellation token: releasing a held lock with a token already cancelled throws
  `OperationCanceledException` and keeps the lock. It used to ignore the token and release. If a `finally` block releases
  with a token that may be cancelled, pass `CancellationToken.None`.

An `IDistributedLock` of your own over a remote store needs the same check, because comparing the owner is not enough. See
[the migration guide](docs/guides/migration-2.12.0.md#idistributedlock-has-a-tryreleaseasync-that-says-whether-it-removed-the-lock).

### Changed — BREAKING: AGI `GetVariableAsync` returns `null` for a variable with no value, and the whole value otherwise (#744)

`IAgiChannel.GetVariableAsync` and `AgiChannel.GetVariableAsync` (`Verbara.Sdk`, `Verbara.Sdk.Agi`) return
`ValueTask<string?>`. Asterisk answers `GET VARIABLE` with `200 result=0` when there is no value (a variable never set,
a function that does not exist or failed) and with `200 result=1 (value)` otherwise, the value unescaped. Up to 2.11.x
the method returned `"0"` for no value, the same as for a variable holding the text `0`, cut a value at its first `)`,
and read a refused command's reply as a value (usually `""`). It now returns `null` for no value, `""` for an
empty one, and the whole value up to the reply line's last `)`; a reply that is not `200`, or a `200` in neither form,
throws `AgiException` with the reply line, and `511` still throws `AgiHangupException`. `DialActivity.DialStatus` and
`QueueActivity.QueueStatus` (`Verbara.Sdk.Activities`) are read with it, so a status Asterisk left unset, such as
`QUEUESTATUS` on a queue call a member answered, is `null` where 2.11.x gave `"0"`; `HangupNoticeReceived` does not tell
an unset status from a read that was skipped. `AgiReply.Parse` is unchanged, so a `GET VARIABLE` sent through
`SendCommandAsync` still reads `Extra` up to the first `)`. The change is in the nullable annotation only: a binary built
against 2.11.x keeps running and gets `null`; with nullable reference types enabled, code that returns the value as a
`string` reports `CS8603`, and an `IAgiChannel` of your own returning `ValueTask<string>` reports `CS8613`. Measured on
Asterisk 22.12.0, 23.6.0 and 24.0.0, which also showed two limits of Asterisk's: a value longer than 1023 bytes comes
back cut to 1023 bytes with nothing marking the cut, which this release works around for a plain variable without a
line feed (#804); and a value holding a line feed arrives over several reply lines, which the method now reads whole
(#812). See
[the migration guide](docs/guides/migration-2.12.0.md#getvariableasync-returns-null-for-a-variable-with-no-value).

### Changed — BREAKING: AGI refuses an environment block Asterisk would not write (#824)

The AGI environment block reader (`AgiRequest.Parse`, `FastAgiReader.ReadRequestAsync` and `FastAgiServer`,
`Verbara.Sdk.Agi`) kept the last copy of a repeated variable and any other `name: value` line under its trimmed name,
so a value holding a line feed (a caller number or name, for example) could add a line shaped like
`agi_network_script` and choose the script the server ran. Asterisk writes each variable once and in a fixed order, so
the reader now refuses a block in which a line is not an `agi_` variable line (`agi_`, then ASCII letters, digits or
`_`, then `:`), a variable comes twice, or a variable Asterisk writes comes after one it writes later (`agi_arg_1`,
`agi_arg_2`, … come last, in ascending order). A variable Asterisk does not write is accepted once, anywhere. For a
refused block `FastAgiServer` runs no script, records no span or script metric, writes one Warning
(`EnvironmentRefused`, with the rule broken and the line number, no text from the block) and closes the connection;
`AgiRequest.Parse` and `FastAgiReader.ReadRequestAsync` throw `AgiException`. Up to 2.11.x such a block was read. A
scripted FastAGI peer of your own (a test double, for example) must write each variable once and in Asterisk's order.
No public member changed. Two limits stay: a value holding two line feeds in a row (or with only carriage returns
between them) ends the block at the blank line inside it, and the lines before it can be ones Asterisk writes, so the
reader cannot tell; and a line feed in the last value of the block can add a further `agi_arg_` line. See
[the migration guide](docs/guides/migration-2.12.0.md#an-agi-environment-block-asterisk-would-not-write-is-refused).

### Added: AGI `GetFullVariableAsync` expands an expression and returns its value whole (#804)

`IAgiChannel.GetFullVariableAsync` and `AgiChannel.GetFullVariableAsync` (`Verbara.Sdk`, `Verbara.Sdk.Agi`) send
`GET FULL VARIABLE`. Asterisk expands the expression (`${NAME}`, `${FUNC(args)}`, and text outside `${}` as it is) on
the script's channel, or on the channel named by its name or uniqueid. The result comes back whole: measured on
Asterisk 22, 23 and 24 up to 65536 bytes. The read returns `""` both for a variable never set and for one set to
nothing; `GetVariableAsync` tells them apart. An empty or blank channel throws `ArgumentException` before anything is
sent. A channel Asterisk does not have throws the new `AgiChannelNotFoundException`, an `AgiException` that carries
`Channel`. The interface member has a default implementation that throws `NotSupportedException`, so an
`IAgiChannel` of your own that does not declare it still compiles. The read cuts nothing, and a value holding line
feeds is returned whole, line feeds included (#812).

### Changed: AGI `GetVariableAsync` returns a long plain variable whole (#804)

`AgiChannel.GetVariableAsync` (`Verbara.Sdk.Agi`) returns a plain variable longer than 1023 bytes whole.
`GET VARIABLE` sends back at most the first 1023 bytes of a value, unmarked. When the value it returns is exactly
1023 bytes as received, line feeds included, and the name is a plain variable name, the channel reads it again with
`GET FULL VARIABLE "${name}"` and returns that. A function's value is still returned cut to its first 1023 bytes, and
so is the value of a name holding `$ { } ( ) : , \ " [ ]`, a space or a tab, or a name longer than 8167 UTF-8 bytes.
Not breaking: every value 2.11.x returned is returned the same, or longer and whole. A test peer that scripts one
reply to `GET VARIABLE` sees one more value read for a 1023-byte value (#812). See
[the migration guide](docs/guides/migration-2.12.0.md#getvariableasync-returns-null-for-a-variable-with-no-value).

### Changed — BREAKING: AGI `GetDataAsync` returns the digits and whether the read timed out (#805)

`IAgiChannel.GetDataAsync` and `AgiChannel.GetDataAsync` (`Verbara.Sdk`, `Verbara.Sdk.Agi`) return
`ValueTask<AgiDigitsResult>` instead of `ValueTask<string>`: `Digits`, the keys typed without a terminating `#`, and
`TimedOut`. On Asterisk 22.12.0, 23.6.0 and 24.0.0 `GET DATA` answers `200 result=12 (timeout)` after `1 2` and nothing
more, `200 result=1234` when the maximum is reached, `200 result=12` after `1 2 #`, `200 result=` after `#` alone and
`200 result= (timeout)` when no key came; 2.11.x returned the same string for several of them. `200 result=-1`, which
Asterisk sends for a file it cannot play and for a hang-up during the read, now throws `AgiException` where 2.11.x
returned `"-1"`; a reply of any other shape throws `AgiException` with the reply line, and `511` still throws
`AgiHangupException`. `GetDataAsync(file, 0, maxDigits)` with `maxDigits` above zero, and a `GetDataCommand` with a
positive `MaxDigits` and no `Timeout`, now send the maximum with timeout `0` (`GET DATA "file" 0 N`), which Asterisk
honours; 2.11.x dropped it. A `MaxDigits` of zero or less with no `Timeout` still sends `GET DATA "file"`. A caller
that uses the result as a string gets `CS0029` or `CS0019`, and an `IAgiChannel` of your own gets `CS0738`. See
[the migration guide](docs/guides/migration-2.12.0.md#getdataasync-returns-the-digits-and-whether-the-read-timed-out).

### Added: AGI `DatabaseGetAsync`, and `AgiReply` reads a `RECORD FILE` reply's reason and end position (#805)

`IAgiChannel.DatabaseGetAsync` and `AgiChannel.DatabaseGetAsync` (`Verbara.Sdk`, `Verbara.Sdk.Agi`) send
`DATABASE GET` with the family and key quoted and escaped, and return the value whole, up to the reply line's last
`)`, so a value holding `)` is no longer cut; a 4096-byte value was measured arriving whole on Asterisk 22, 23 and 24.
A key that does not exist returns `null`, and `200 result=-1` throws `AgiException`. A value holding line feeds is returned
whole (#812). The interface member has a default implementation that throws
`NotSupportedException`, so an `IAgiChannel` of your own that does not declare it still compiles.
`AgiReply.RecordFileReason` and `AgiReply.RecordFileEndPosition` (`Verbara.Sdk.Agi`) read a `RECORD FILE` reply's
reason (`timeout`, `dtmf`, `hangup`, `writefile`, `randomerror`) and its `endpos=`, which `Extra` loses or cuts. A
silence stop and a timeout both send `(timeout)`, and the `result=` of a `(timeout)` reply is not a code.

### Fixed: AGI `ReceiveTextCommand` sends a timeout Asterisk accepts (#805)

`ReceiveTextCommand` (`Verbara.Sdk.Agi`) always sends a timeout: `RECEIVE TEXT 0` when `Timeout` is not set, where
2.11.x sent the bare `RECEIVE TEXT`, which Asterisk refuses with a `520` usage reply. With `0` Asterisk does not wait
and replies `-1` at once (measured on 22.12.0, 23.6.0 and 24.0.0); set `Timeout` to wait for a text. Over PJSIP,
`RECEIVE TEXT` was measured returning `-1` even when a SIP `MESSAGE` reached the channel.

### Changed — BREAKING: AGI value reads send a second command and return a value holding line feeds whole (#812)

`GetVariableAsync`, `GetFullVariableAsync` and `DatabaseGetAsync` (`IAgiChannel` and `AgiChannel`, `Verbara.Sdk`
and `Verbara.Sdk.Agi`) now send two commands per read. After the value command's reply line, and before any other
command on the channel, the channel sends `GET FULL VARIABLE "N"`, where N is 32 random lower-case hexadecimal
characters, and reads up to the line that ends with Asterisk's echo `200 result=1 (N)`. Asterisk does not escape a
value, so a value holding a line feed arrives over several reply lines, and up to 2.11.x the line after the first was
read as the next command's reply. A value cannot forge the echo: N is drawn from a cryptographic random source, used
for this read alone, and sent only after the value's reply line has been read. The value is everything between
`200 result=1 (` and the last `)` before the echo, line feeds included, less the `HANGUP` notices that follow its last
line: it is returned whole, and the next command reads its own reply. A carriage return right before the line feed
that ends the reply's last line is dropped as part of the line ending; every other carriage return is kept,
including one before a line feed inside the value. A `HANGUP` notice after the value is recorded, not returned, also
when the read then ends on a closed connection or a cancel. A reply that ends before its value's closing `)` throws
`AgiException` and leaves the channel in step. A connection that closes before the echo throws `AgiHangupException`
when the reply was whole and a notice was seen, and `AgiException` otherwise. One that fails instead (a reset)
throws `AgiHangupException` carrying the failure as its inner exception in the same case, and otherwise rethrows the
failure. Each leaves the channel out of step.
A value read that is cancelled, or whose connection closes, after its command was handed to the connection leaves the
channel out of step: every later call throws `AgiException` and sends nothing, where 2.11.x sent the next command,
so a script that cancels a value read should end the session. A cancel before any byte was handed over leaves the
channel in step. `GetVariableAsync` no longer counts a long value's line feeds first, so it no longer needs the
`func_uri` or `func_strings` module, sends at most four commands for a 1023-byte value instead of three, and logs no
warning. A value command sent through raw `SendCommandAsync` is still not fenced: it throws on a reply
that does not close on its line and stops the channel, and a value whose first line closes with `)` can still forge
the next reply there. Public signatures do not change. A test peer or recorded FastAGI peer that scripts the replies
must answer each `GET FULL VARIABLE "N"` with `200 result=1 (N)`. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0:
about 0.018 ms more per read on loopback, and about 0.5 µs and 520 bytes more per read in the SDK. See
[the migration guide](docs/guides/migration-2.12.0.md#value-reads-return-a-value-holding-line-feeds-whole-raw-sendcommandasync-still-stops-on-one).

### Added: AGI `ReceiveTextAsync` and `SpeechRecognizeAsync` (#841)

`IAgiChannel` and `AgiChannel` (`Verbara.Sdk`, `Verbara.Sdk.Agi`) gain `ReceiveTextAsync(timeout, cancellationToken)`, which
returns the whole text, `""` for an empty one and `null` when none came or the channel hung up, and
`SpeechRecognizeAsync(prompt, timeout, cancellationToken)`, which returns an `AgiSpeechResult`: its `Outcome` (`Speech`,
`Digit`, `Timeout`, `Hangup`, `NotAttempted`) and the reply's `Fields`, unsplit. A zero timeout returns at once for text and
waits without limit for speech. Both interface members have a default implementation that throws `NotSupportedException`,
so an `IAgiChannel` of your own still compiles. Asterisk sends at most 4095 bytes of speech results and cuts the rest with no
error (measured on 22.12.0, 23.6.0 and 24.0.0).

### Changed — BREAKING: AGI digits, text and speech reads send a second command, and a cancelled one is handled (#841)

A `GET DATA`, `RECEIVE TEXT` or `SPEECH RECOGNIZE` reply can hold line feeds, and up to 2.11.x the line after the first was
read as the next command's reply. `GetDataAsync`, `ReceiveTextAsync`, `SpeechRecognizeAsync`, and `GetDataCommand`,
`ReceiveTextCommand` and `SpeechRecognizeCommand` sent through `SendCommandAsync`, now also send `GET FULL VARIABLE "N"`, as
the value reads do (#812), and read up to its echo. Nothing reports a compiler error. What changes:

- **Test peers.** A scripted or recorded FastAGI peer must answer each `GET FULL VARIABLE "N"` with `200 result=1 (N)`, or the
  read waits.
- **Cancelled digits read.** The cancel returns at once and the channel can go on: the next call first sends a fence of its
  own and drops every line up to its echo, waiting up to 250 ms and then, with a second fence, up to 5 seconds. If it does
  not read the echo, that call and every later one throw `AgiException`. Keys typed before the cancel are lost. In 2.11.x
  the next command could read the cancelled read's reply as its own.
- **Cancelled text or speech read.** Every later call throws `AgiException` and sends nothing, so end the session. In 2.11.x
  the next command read the cancelled one's reply.
- **Digits split by a line feed** throw `AgiException` in `GetDataAsync`, and the channel stays in step.
- **Raw replies** of the three command classes hold every line: `RawLine`, `Extra` and `Result` can contain line feeds.
- **A connection that closes during one of these reads** leaves the channel out of step.

The same commands sent as a string are not fenced and behave as before. About 0.5 µs and 336 bytes more per read than without
the fence, and one more round trip. Measured over FastAGI on Asterisk 22.12.0, 23.6.0 and 24.0.0; nothing is promised for
process AGI or AsyncAGI. See
[the migration guide](docs/guides/migration-2.12.0.md#digits-text-and-speech-reads-are-fenced-and-text-and-speech-have-methods-of-their-own).

### Changed — BREAKING: every AGI command sends the caller's text quoted and escaped (#762)

Asterisk splits an AGI command's arguments at spaces, and inside an unquoted argument it drops `"` and `\`. Up to
2.11.x only `SET VARIABLE` (#750) sent its text quoted and escaped; every other command object (`Verbara.Sdk.Agi`)
sent the caller's text as it was, and `SendTextCommand` and `VerboseCommand` escaped only `"`. A database family, key
or value, a file name, a variable name, a `GOSUB` argument, a `SAY ALPHA` text or a `SPEECH SET` value holding a space
got a usage-error block or acted on other text, and a `"` or `\` was lost. Every string argument of every command
object is now sent as `"<text>"`, with every `\` sent as `\\` and every `"` as `\"`; a required argument left `null` is
sent as `""`, and an optional one left `null` is left out as before. Numbers and keywords (`BEEP`, `s=<n>`) are sent as
before. `IAgiChannel.GetVariableAsync` sends the name quoted and escaped, `StreamFileAsync` the file and the escape
digits (the digits were quoted but not escaped), and `GetDataAsync` the file. `EXEC` and the commands built on it
have their own entry below. Not changed: `AgiCommand`, whose `Command` and `Args` are sent as given; it sends
`AGI <command>`, which Asterisk 22, 23 and 24 refuse with `510 Invalid or unknown command`. `SET CALLERID` keeps
one limit of Asterisk's: a backslash in the caller-ID name is dropped, quoted or not. No signature changes. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0 for the
database, `SAY`, `SEND TEXT`, `VERBOSE`, `GOSUB`, variable, file, caller-ID and speech commands. See
[the migration guide](docs/guides/migration-2.12.0.md#every-agi-command-sends-your-text-quoted-and-escaped).

### Changed — BREAKING: AGI `SetVariableAsync` and `SetVariableCommand` quote and escape the name and value, and a write Asterisk does not accept throws (#750)

`IAgiChannel.SetVariableAsync` and `AgiChannel.SetVariableAsync` (`Verbara.Sdk`, `Verbara.Sdk.Agi`) and
`SetVariableCommand` (`Verbara.Sdk.Agi`) now send `SET VARIABLE "<name>" "<value>"`, with every `\` sent as `\\` and
every `"` as `\"`; a `null` name or value is sent as `""`. Up to 2.11.x `SetVariableAsync` quoted the value without
escaping it and sent the name bare, and `SetVariableCommand` sent both bare, so Asterisk dropped an unescaped `"` or `\` from the stored value (`a"b` was stored as `ab`, `a\b` as
`ab`), and it refused an unquoted value holding a space, an empty unquoted value or a name holding a space with a usage
error, writing nothing, while the SDK reported no error. `SetVariableAsync` now throws `AgiException`, whose message
carries Asterisk's reply (for a usage error, the whole block), unless Asterisk answers `200 result=1`; `511` still
throws `AgiHangupException`. `200 result=1` means Asterisk accepted the write: a write to a dialplan function (for
example `CDR(x)` or `CHANNEL(...)`) can fail and still be answered that way. A `SetVariableCommand` sent through
`SendCommandAsync` still returns the reply without checking it. A name or value holding a carriage return or line feed
still throws `ArgumentException` before anything is sent. No public signature changes. Measured on Asterisk 22.12.0,
23.6.0 and 24.0.0 with values up to 1024 bytes. See
[the migration guide](docs/guides/migration-2.12.0.md#setvariableasync-quotes-and-escapes-the-name-and-value-for-you).

### Fixed: AGI `GOSUB` returns once the subroutine has finished, and the next command reads its own reply (#758)

Asterisk answers `GOSUB` with two lines: `100 result=0 Trying...` as the subroutine starts, and
`200 result=0 Gosub complete` once it returns. `FastAgiReader.ReadReplyAsync` (`Verbara.Sdk.Agi`) returned the first
line as the reply, so `SendCommandAsync` with a `GosubCommand` returned while the subroutine was still running, and
every later command on the channel read the reply meant for the one before it. The reader now skips a `100` line and
returns the reply that follows it: the call returns when the subroutine has finished, with `StatusCode` `200`. A
subroutine that hangs the channel up is answered `200 result=0 Gosub complete (abnormal exit)`, followed by the
`HANGUP` notice, which the next read records in `HangupNoticeReceived`; a context, extension or priority that does not
exist is answered `200 result=-1 Gosub label not found`, with no `100` line. Inside a usage-error block a `100` line is
text. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0; in Asterisk's source, `GOSUB` is the only AGI command that sends
a `100` line. No public API changes.

### Fixed: an AGI command Asterisk rejects as bad syntax no longer pushes the channel out of step (#749)

Asterisk answers a command whose syntax it rejects (for example `EXEC` with no application, or `SET VARIABLE` with an
unquoted value holding a space) with a usage-error block: a `520-Invalid command syntax.` line, the command's usage
text, and `520 End of proper usage.`. `FastAgiReader.ReadReplyAsync` (`Verbara.Sdk.Agi`) read only the first line, with
`StatusCode` `-1`, and left the rest for the next commands, so each later command read part of the block or the reply
meant for the one before it. The reader now reads the whole block as one reply: `StatusCode` is `520` and `RawLine`
holds every line of the block joined by a line feed. `AnswerAsync`, `GetVariableAsync`, `SetVariableAsync` and
`ExecAsync` throw `AgiException` carrying the whole usage text (since #764 an empty application name no longer reaches
Asterisk as bad syntax: `ExecAsync` throws `AgiApplicationNotFoundException`); the other helpers return as before, and
the next command reads its own reply. A consumer that checked `StatusCode == -1` for this reply now sees `520`. A one-line `520` reply is read as
before, and a connection that closes inside a block throws the usual "Connection closed while waiting for reply".
The reader's documentation now also states that a cancelled read leaves the channel out of step. Measured on
Asterisk 22.12.0, 23.6.0 and 24.0.0. No public API changes.

### Fixed: an AGI command too long for Asterisk's line buffer, or holding a NUL, is refused before it is sent (#759)

Asterisk reads an AGI command into a buffer of 8191 bytes, line feed included. A longer line is cut there and the rest
of it runs as a separate command, so text an untrusted party controls (a caller ID, a value read from a database or a
web form) could run AGI commands of its choosing on the channel, and the channel was left one reply behind. A NUL makes
Asterisk stop reading the command at the NUL and splice the next command into it, and the command is never answered.
`FastAgiWriter.SendCommandAsync` (`Verbara.Sdk.Agi`), which every command goes through (raw strings, command objects
and every `IAgiChannel` helper), now throws `ArgumentException` (`ParamName` `command`) before writing anything when
the command's UTF-8 bytes plus its line feed exceed 8191, or when it holds a NUL, as it already did for a carriage
return or line feed. The bound counts the bytes as sent, after quoting and escaping. The message carries no command
text, nothing is truncated, and the channel stays usable. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0. Not
breaking: a refused command could never reach Asterisk as one command. No public API changes.

### Changed — BREAKING: an AMI header line too long for Asterisk, or holding a NUL, is refused before it is sent (#768)

Asterisk reads each AMI header line, `Key: value`, into a buffer that holds at most 1022 bytes before the CRLF. Up to
2.11.x the AMI writer (`Verbara.Sdk.Ami`) sent a line of any length, and any text except CR and LF:

- **A NUL** made Asterisk cut the value at the NUL without warning and still run the action. An `AGI` action's
  `Command`, for example, ran with its tail missing.
- **A longer line** was refused with `Response: Error` ("line too long"), and nothing ran. At exactly 1023 bytes, and
  at 2046, Asterisk also read the headers after that line as a separate message, and answered it with an
  extra error that has no ActionID. The SDK drops that reply. A 1023-byte `ActionID` line got no reply carrying its
  ActionID, so the call waited until its timeout.

`IAmiConnection.SendActionAsync`, `SendEventGeneratingActionAsync` and `ConnectAsync` now throw `ArgumentException`
before writing any byte when the action name, the ActionID, a key or a value holds U+0000, or when a line (the key,
`": "` and the value, counted in UTF-8 bytes, `Action` and `ActionID` lines included) is longer than 1022 bytes. The
message names the field and never carries its value, and the connection stays usable. `RawAction`'s constructor and
`Add` run the same checks when the action is built. Code that sent such an action got `Response: Error`, or an action
cut at the NUL; it now gets the exception. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0, with ASCII and multi-byte
values: a 1022-byte line is read whole, a 1023-byte line is refused, and the limit counts bytes, not characters. Every
action with nine short lines takes about 5% longer to write (11 to 14 ns); no extra bytes are allocated. No signature
changes. See [the migration
guide](docs/guides/migration-2.12.0.md#an-ami-header-line-too-long-for-asterisk-or-holding-a-nul-is-refused-before-it-is-sent).

### Changed — BREAKING: an AMI action with more header lines than Asterisk reads in one message is refused before it is sent (#771)

Asterisk reads at most 128 header lines in one AMI message, counting the `Action` and `ActionID` lines but not the
blank line that ends it; Asterisk 22.12.0, 23.6.0 and 24.0.0 answer a longer message with `Response: Error` ("Too many
lines in message or allocation failure") and run nothing of it. Every send method now throws `ArgumentException` for
such an action before writing any byte of it — a `RawAction` with many fields, an `OriginateAction` with many
variables, an `UpdateConfigAction` with many operations — nothing stays registered and the connection stays usable.
`RawAction.Add` refuses the field that would take the action past 128 lines (the 127th field), so a raw action fails
where it is built. The message never includes a value. Before, the action was written and Asterisk refused it with an
error response; code that handled that response now gets the exception. To recover, send fewer header lines per action,
for example fewer variables per `Originate`. No signature changes. See [the migration
guide](docs/guides/migration-2.12.0.md#an-ami-action-with-more-than-128-header-lines-is-refused-before-it-is-sent).

### Fixed: no SDK call needs the caller's thread (#775, #784, #787, #791, #792, #797)

A thread with a single-threaded `SynchronizationContext` (desktop UI, legacy ASP.NET, a test harness) that blocks on an
SDK call with `.GetAwaiter().GetResult()`, `.Result` or `.Wait()` no longer waits for itself, in every shipped package,
and the build fails with CA2007 on an await that would bring the hang back. The entries below give each package's
details and what it changes: AMI (#775), Live (#784), ARI (#787), the hosted services and session stores (#791), AGI
and activities (#792), and the Postgres and Azure TTS disposals (#797). What a caller's own `await` resumes on is
unchanged.

### Changed — BREAKING: an AMI connect to a peer that is not AMI fails at its first line, and a blocked caller no longer hangs (#775)

`ConnectAsync` now identifies the peer by the first non-blank line it sends (`Asterisk Call Manager/<version>`, alone
on the first line of every recorded Asterisk 20.20.1 to 24.0.0 session; the rule for what counts as the identifier is
unchanged). Up to 2.11.x a peer that kept the connection open and sent lines that are not AMI headers — an SSH banner
on the port, for example — made the connect wait the whole `ConnectionTimeout` and throw `OperationCanceledException`;
the same held for a peer that sent more than 1022 bytes with no line ending. Both now throw `AmiProtocolException` as
soon as those bytes arrive, before any login is written, and with `AutoReconnect` the next attempt follows after its
backoff alone. The message gives the number of bytes read, never their text. A peer that sends nothing still times out,
and one that closes before ending a line still throws `AmiProtocolException`, now saying so. With `UseSsl` the TLS
handshake runs first, so a peer that is not a TLS server usually fails the handshake itself. Separately, none of the
AMI connection's own awaits resumes on the caller's `SynchronizationContext` any more: a thread with a single-threaded
context that blocks on `ConnectAsync`, `SendActionAsync`, `DisconnectAsync`, `DisposeAsync` or
`AmiConnectionFactory.CreateAndConnectAsync` no longer hangs. Code that caught `OperationCanceledException` to handle a
wrong endpoint now gets `AmiProtocolException` instead. No signature changes. See [the migration
guide](docs/guides/migration-2.12.0.md#a-connect-to-a-peer-that-is-not-ami-fails-at-its-first-line).

### Fixed: a caller that blocks on a live server or a server pool from a single-threaded context no longer hangs (#784)

Up to 2.11.x the awaits inside `Verbara.Sdk.Live` resumed on the caller's `SynchronizationContext`. A thread running
a single-threaded context (desktop UI, legacy ASP.NET, a test harness) that blocked on one of the package's awaitables
with `.GetAwaiter().GetResult()`, `.Result` or `.Wait()` therefore hung for good: `VerbaraServer.StartAsync`,
`RequestInitialStateAsync`, `ReconcileChannelsAsync`, `ReconcileQueuesAsync` and `OriginateAsync`, and
`VerbaraServerPool.AddServerAsync`, `RemoveServerAsync` and `DisposeAsync`, never completed. They now complete, and
CA2007 is an error for the package so no new await can bring the hang back. Disposing a server also releases an
attached ARI client off the caller's context. What a caller's own `await` resumes on is unchanged; the next entry has
the one visible side effect. No public API changes.

### Changed: a Live load's notifications can arrive off the caller's context (#784)

What a `VerbaraServer` or `VerbaraServerPool` entry point raises after its first asynchronous step (the pool's
`ServerAdded` and `ServerRemoved`, the live tables' notifications applied by a load) now runs on a pool thread when an
async caller awaits from a single-threaded context, as every notification Live raises from AMI events already did. No
API documented a thread for these. See
[the migration guide](docs/guides/migration-2.12.0.md#a-live-loads-notifications-can-arrive-off-the-callers-context).

### Changed: five packages need newer Npgsql, StackExchange.Redis and NATS client versions (#690, #691, #754, #825, #828)

Three dependency floors rose since 2.11.0:

- **Npgsql 10.0.4 or later** (#691) for `Verbara.Sdk.Data.Npgsql`, `Verbara.Sdk.Cluster.Postgres` and
  `Verbara.Sdk.Sessions.Postgres`; 2.11.0 declared 10.0.3. A patch release of the same library with no public API
  change.
- **StackExchange.Redis 3.6.0 or later** (#754, #825, #828) for `Verbara.Sdk.Sessions.Redis`; 2.11.0 declared 3.4.35.
  Two minor releases and a patch release, which also raise that package's `Microsoft.Extensions.*` floor from 10.0.13 to
  10.0.16.
- **NATS.Client.Core 3.4.1 or later** (#690) for `Verbara.Sdk.Push.Nats`; 2.11.0 declared 3.3.2. A minor release.

An application that references one of these libraries itself below the new floor fails restore with NU1605, and one
that pins it with central transitive pinning fails with NU1109, until it moves to the new floor. An application that
neither pins them nor uses them in its own code sees nothing. See
[the migration guide](docs/guides/migration-2.12.0.md#dependencies).

### Security: `Verbara.Sdk.Sessions.Redis` requires the StackExchange.Redis release that addresses two advisories (#825)

StackExchange.Redis 3.0.0 to 3.5.0 is affected by two advisories its maintainers published, both addressed in 3.5.15:

- [GHSA-xwcw-j975-4rq6](https://github.com/seredis/StackExchange.Redis/security/advisories/GHSA-xwcw-j975-4rq6)
  (high): a malicious or compromised Redis server, or anyone able to change its replies, could make the client buffer
  gigabytes for one reply. **Upgrading alone leaves a high limit:** 3.5.15 adds a maximum reply size whose default is
  2 GiB. To lower it, add `maxReplySize=<bytes>` to the configuration string you pass to `UseRedis`, above the largest
  reply your application expects.
- [GHSA-jjm8-4h9p-fx33](https://github.com/seredis/StackExchange.Redis/security/advisories/GHSA-jjm8-4h9p-fx33)
  (medium): the client could write the Redis password to structured logs when it reconnects, if it was given an
  `ILoggerFactory` whose provider serializes whole objects. `UseRedis` with a configuration string gives the client no
  logger factory; an application that passes its own multiplexer may. Upgrading does not remove a password already
  logged: the advisory says how to look for one.

The package now declares `StackExchange.Redis >= 3.6.0`, which includes both fixes (the next entry says why 3.6.0), and
`Microsoft.Extensions.* >= 10.0.16` (2.11.0 declared 10.0.13). 3.6.0 requires 10.0.16 of the logging and
dependency-injection abstractions; the package keeps one floor for all six of its `Microsoft.Extensions.*` dependencies.
An application that uses this package and pins either
lower must move the pin. Every other package keeps `Microsoft.Extensions.* >= 10.0.0`. See
[the migration guide](docs/guides/migration-2.12.0.md#stackexchangeredis-360-or-later).

### Changed: `Verbara.Sdk.Sessions.Redis` requires the StackExchange.Redis release that fixes a connection that stops sending (#828)

StackExchange.Redis 3.6.0 lists as fixed a bug that affects 3.0.7 and later: a connection can stop sending for good, and
every command on it then times out until the connection is replaced. 2.11.0's floor, 3.4.35, is in that range. The bug is
in the client; no failure of the session store from it was reproduced. The store's own code is unchanged.

3.6.0 also changes two things an application that uses the client directly may see: a `RedisValue` made from a string
such as `"1,000"` or `" 5 "` no longer equals the number, and a new analyzer warning, `SER309`, marks code that turns the
client's configuration into text that can hold the password, which fails a build that treats warnings as errors. See
[the migration guide](docs/guides/migration-2.12.0.md#stackexchangeredis-360-or-later).

### Documentation: the README performance rows name what they time (#799)

Three rows of the README Performance table timed a narrower piece than the shipped path, under a label that read as the
shipped path. They are relabelled, with no figure changed. "AMI event parse + dispatch" is now "AMI event parse alone
(bytes to raw message, no typed event or dispatch)". "ARI JSON deserialize `Channel`" is now "ARI JSON deserialize
minimal `Channel` (id, name, state only)". "Observer dispatch (copy-on-write array)", "zero-alloc", is now "Observer
fan-out loop alone (no-op observers, not `AmiConnection` dispatch)", "loop allocates nothing": `AmiConnection`'s own
dispatch allocates a frame per event. A note under the table says what the shipped path adds, and that no benchmark of
it exists yet for these rows. `docs/README-technical.md` and the benchmarks README say the same.

### Fixed: a caller that blocks on an ARI call from a single-threaded context no longer hangs (#787)

A thread with a single-threaded `SynchronizationContext`, such as a UI thread, could wait for itself forever when it
blocked on one of these:

- an ARI client's `ConnectAsync`, `DisconnectAsync`, `DisposeAsync` or `GenerateUserEventAsync`, or
  `IAriClientFactory.CreateAndConnectAsync`;
- any REST call;
- an audio stream's `ReadFrameAsync` or `WriteFrameAsync`, a WebSocket stream's control command, or an AudioSocket
  stream's `DisposeAsync`;
- an audio server's `StopAsync` or `DisposeAsync`.

None of the awaits of `Verbara.Sdk.Ari` resumes on the caller's context now, and the build fails on one that would
(CA2007). What a caller's own `await` resumes on is unchanged, and so is every public signature. Cost: 8 more bytes for
an AudioSocket frame write that has to wait, 16 for a WebSocket one and 32 for a REST `GET`; a write that completes at
once allocates what it did.

### Changed: an ARI disposal's completions can arrive off the caller's context (#787)

The completion of a client's event subscription, of an audio server's `OnStreamConnected` and of an AudioSocket stream's
`StateChanges` could arrive on the context of the thread that disposed them. With a live connection it now arrives off
it. When the disposal has nothing left to wait for, as after `DisconnectAsync` or `StopAsync`, it can still arrive on
it. No API documented a thread for these. See
[the migration guide](docs/guides/migration-2.12.0.md#do-not-count-on-the-thread-that-completes-an-ari-sequence-on-a-disposal).

### Changed — BREAKING: an ARI connect made after a lost connection no longer waits for that connection's events (#790)

With `AutoReconnect` off, `AriClient.ConnectAsync` (`Verbara.Sdk.Ari`) called after a loss used to return only once the
observers had handled every event the lost connection had buffered. It now returns when the new connection is up. The lost
connection's events are still delivered first, in order and never two at once, but awaiting `ConnectAsync` no longer means
they have been handled. Meanwhile the new connection's events wait in a 20,000-event buffer of their own, where they used to
wait in the socket. If it fills, each new event discards the oldest, counted on `ari.events.dropped` with
`reason=buffer_full`. Each connection lost behind the same unfinished event keeps its own buffer. Nothing fails to compile.
See [the migration guide](docs/guides/migration-2.12.0.md#an-ari-connect-after-a-loss-does-not-wait-for-the-lost-connections-events).

### Changed — BREAKING: an ARI client has one connection at a time (#790)

Two overlapping `AriClient.ConnectAsync` calls both returned, and one of the two connections stayed open with nobody to close
it. A `ConnectAsync` made while an earlier one has not returned (`State` reads `Connecting`) now throws
`InvalidOperationException` and dials nothing, as `AmiConnection` does; the earlier one goes on. A `ConnectAsync` made while
the client reads `Connected` or `Reconnecting` still succeeds, but takes that connection's place: it closes it first, waiting
at most 5 seconds for Asterisk's answer, or stops its redial, and delivers the events it had received before any new one. See
[the migration guide](docs/guides/migration-2.12.0.md#an-ari-client-has-one-connection-at-a-time).

### Changed: `AriClient.ConnectAsync` on a disposed client throws `ObjectDisposedException` (#790)

It used to open a connection that delivered no events and that a second disposal did not close. It now throws and dials
nothing. A client that was only disconnected can still connect again, and one with `EventsEnabled = false` still returns. See
[the migration guide](docs/guides/migration-2.12.0.md#a-connect-you-end-early-throws-and-so-does-one-on-a-disposed-ari-client).

### Changed: every ending of an ARI client waits for the event being handled (#790)

A `DisconnectAsync` or `DisposeAsync` called while an earlier one was still waiting for an observer returned at once, and a
disposal could call `OnCompleted` while that observer's `OnNext` was still running. Each ending now returns once that event has
been handled, and `OnCompleted` comes after it. It also waits for a close already under way, unless it is a `DisconnectAsync`
whose token is cancelled. A disposal no longer suppresses the close frame of a disconnect it overlaps, whichever of the two was
called first. Called from inside the event, an ending does not wait for it; a disposal called there
completes the stream once the event has returned. See
[the migration guide](docs/guides/migration-2.12.0.md#every-ending-of-an-ari-client-waits-for-the-event-being-handled).

### Fixed: ending an ARI client while it connects leaves nothing running (#790)

`AriClient` read `Connected` before its events buffer and events loop existed. A `DisconnectAsync` or `DisposeAsync` that
landed in that window could leave the buffer behind, leave the client reading `Connected`, or make `ConnectAsync` throw
`ObjectDisposedException`. A disposal that landed just as the socket opened could also leave the TCP connection open until the
garbage collector released it. The client now reads `Connected` only once the whole connection exists. A connect whose client is
ended before that throws `OperationCanceledException`, leaves the client `Disconnected` and closes the connection it had opened.

### Fixed: an ARI client reads `Disconnected` after losing its connection without a close frame (#790)

With `AutoReconnect` off, a connection that was reset or cut left `State` reading `Connected`; only one that Asterisk closed
left it `Disconnected`.

### Fixed: an ARI client connected again without waiting for `DisconnectAsync` keeps its new connection (#790)

The connection being closed could still act on the client. With `AutoReconnect` on it could dial again, close the new
connection, and make the new `ConnectAsync` throw `ObjectDisposedException` on a client nobody had disposed. With it off, the
client could read `Disconnected` while connected. A connect ended by `DisconnectAsync` could also overwrite a newer connect's
state. From the disconnect's request on, the old connection no longer dials, reads the new connection's socket or writes the
state.

### Fixed: `AriClient.DisconnectAsync` with a cancelled token does not wait for an earlier disconnect's close (#790)

Called while a new connect was dialling, with an earlier `DisconnectAsync` still waiting for Asterisk's answer, it waited for
that answer too, up to 5 seconds. It now ends the new connect and returns, and the earlier disconnect goes on waiting.

### Fixed: an ARI observer never gets two events at once, nor a lost connection's events after an ending (#790)

Connecting again while `DisconnectAsync` was still under way, or from inside an observer's `OnNext`, could deliver the new
connection's events during an event still being handled. Events left by a lost connection could also arrive after
`DisconnectAsync` had returned. Connections are now delivered one after the other, and an ending stops all of them.

### Fixed: an ARI observer that blocks on `ConnectAsync` while handling a lost connection's event no longer deadlocks (#790)

The connect waited for that event, and the event for the connect.

### Changed — BREAKING: a ConfBridge participant relieved by an `INVITE` with `Replaces` leaves its room at its `Hangup` (#726)

When a SIP phone takes over a ConfBridge participant's call with an `INVITE` with `Replaces`, Asterisk sends no
`ConfbridgeLeave` for the relieved participant, only a `Hangup` with `Cause: 0`, and the channel that takes its place
sends no `ConfbridgeJoin`. Up to 2.11.x the conference table kept the relieved participant, counted and keeping its room
alive, until the room ended or a reload, and showed its successor only at a reload. In `Verbara.Sdk.Live` a `Hangup`
with `Cause: 0` for a held participant now removes it at once (`LeaveNotObserved` `true`), and the server lists that
room alone (`ConfbridgeList`, asked once more if the first listing shows no new channel) to resolve the relief. One
relief with exactly one new channel raises the new `ConferenceManager.UserReplaced(room, relieved, successor)` instead
of `UserLeft` plus `UserJoined`. Two or more reliefs with at least one new channel, or two or more new channels, raise
`UserReplaced` with a `null` successor for each relieved participant, because nothing in the listing pairs them; a
relief whose `Hangup` arrives while another relief's listing is in flight makes the room be listed again, and both
resolve together. A
relief whose listing shows no new channel, or does not complete, raises `UserLeft`. A channel the room already holds is
never new: when a reload admitted the successor first, the relief raises `UserLeft` and the successor stays, with no
`UserJoined`. A `Hangup` with any other cause, or none, removes no participant, as before. A roster kept from
`UserJoined` and `UserLeft` alone now needs a `UserReplaced` handler. The listing needs `reporting` in the AMI user's
`write` line. Nothing reports a compiler error. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0: `Cause: 0` without a
leave in 120 of 120 reliefs and in 0 of 1,080 exits of 18 other kinds; a listing sent the moment the `Hangup` is read
listed the successor in 180 of 180 reliefs, 60 of them under load. A conference join and leave allocate the same bytes
as in 2.11.0 and take about 1.2 times as long. See
[the migration guide](docs/guides/migration-2.12.0.md#a-participant-relieved-by-an-invite-with-replaces-leaves-its-room-at-its-hangup).

### Changed: CA2007 is an error in every shipped package (#797)

`Verbara.Sdk.Data.Npgsql`, `Verbara.Sdk.Cluster.Postgres`, `Verbara.Sdk.Sessions.Postgres` and `Verbara.Sdk.VoiceAi.Tts`
disposed commands, readers, connections, transactions and the Azure response stream with an `await using` that kept the
caller's `SynchronizationContext`; no hang from them is known. They now use `ConfigureAwait(false)`, and the build fails
with CA2007 on such an await in every shipped package. Until now that held for eight: AMI, ARI, AGI, Activities, Live,
Hosting, Sessions and the Voice AI test doubles. What a caller's own `await` resumes on is unchanged, and so is every
public signature.

### Fixed: a caller that blocks on an AGI or activity call from a single-threaded context no longer hangs (#792)

Every `AgiChannel` command, the public AGI reader and writer, the stop and disposal of a `FastAgiServer`, and the
start, cancellation and disposal of an activity now complete when the caller blocks on them from a single-threaded
`SynchronizationContext`, such as a UI thread. They used to wait for the very thread that was blocked. The build fails
on an await that would bring the hang back (CA2007). A script that blocks its thread before its first `await` no longer
keeps the FastAGI server from accepting other connections, and `FastAgiServer.StopAsync` after a disposal, or
overlapping disposals of one server, no longer throw `ObjectDisposedException`. What a caller's own `await` resumes on
is unchanged, and so is every public signature. Cost: 8 more bytes for an AGI command.

### Changed: AGI scripts and an activity's late endings leave the caller's context (#792)

A `FastAgiServer` started on a thread with a `SynchronizationContext`, directly or by a generic host that you start
from such a thread, now runs `IMappingStrategy.Resolve` and its scripts on the thread pool, not on that context, so two
scripts can run at the same moment. A `Completed`, `Failed` or `Cancelled` that an activity's `StartAsync` reaches
after its first asynchronous step is announced to `StatusChanges` off that context, and so is the completion of
`StatusChanges` when an `ExternalMediaActivity` with a connected audio stream is disposed. See [the migration
guide](docs/guides/migration-2.12.0.md#agi-scripts-and-an-activitys-late-endings-leave-the-callers-context).

### Changed — BREAKING: nothing follows the `Cancelled` of an activity that was asked to stop (#792)

The documentation already said so, but a late status could still follow. In an activity of your own, `SetStatus` now
does nothing after that `Cancelled`, or once the activity is disposed; it used to announce the late status, or throw
`ObjectDisposedException`. An activity that ended `Cancelled` can therefore no longer be started again through
`SetStatus(ActivityStatus.Pending)`: `StartAsync` throws `InvalidOperationException`. A failure that loses the race
against `CancelAsync` no longer announces `Failed` after `Cancelled`, nor throws from `StartAsync`. An activity whose
work returns normally after `CancelAsync` or a disposal asked it to stop ends `Cancelled`; it could end `Completed`, or
announce both. Cancelling only the token you passed to `StartAsync` does not change: work that returns normally all the
same ends `Completed`, and the documentation now says so. An observer that blocks on the activity's `StartAsync` while it handles a status written with `SetStatus` from outside
the activity's work, such as from an event handler or another thread, now waits for good if the activity is stopped
meanwhile. One that blocks while it handles a status the work itself wrote, or a `Completed`, `Failed` or `Cancelled`
that the activity announces itself, already did: `await` the start there instead. Nothing reports a compiler error. See [the migration
guide](docs/guides/migration-2.12.0.md#nothing-follows-the-cancelled-of-an-activity-that-was-asked-to-stop).

### Fixed: an activity can be disposed while it runs, and more than once (#792)

Disposing an activity that is starting or running ends it `Cancelled`, announced once, after any status still being
announced and before `StatusChanges` completes, and the pending `StartAsync` returns after it without throwing, as
documented. When the work stopped later than the disposal, as an AGI command that is waiting for its reply does, that
start threw `ObjectDisposedException` and the `Cancelled` was lost. A second disposal, or two at the same moment, no
longer throws. `StatusChanges` now also completes when a cancellation callback throws during the disposal. Ordering the
statuses costs memory once per activity, not per command: 544 bytes over an activity's life, against 280 in 2.11.0. See
[the migration guide](docs/guides/migration-2.12.0.md#an-activity-can-be-disposed-while-it-runs-and-more-than-once).

### Fixed: an AGI channel runs one command at a time (#761)

`AgiChannel` (`Verbara.Sdk.Agi`) wrote a command and read the next reply with nothing ordering two callers, so two
calls on one channel at once could each read the other's reply, or fail in the pipe with "Concurrent reads or writes
are not supported". Asterisk runs one command at a time: a command that arrives while `STREAM FILE` plays cuts the
playback, and the file gets no result line. Both `SendCommandAsync` overloads, and every helper that goes through them,
now hold the channel from the write until the whole reply is read; a second caller waits its turn and reads its own
reply. A call cancelled while it waits for its turn, or whose token is already cancelled, throws
`OperationCanceledException` with nothing sent, and the channel stays in step; up to 2.11.x such a call left its
command buffered, to be sent with the next one. Cancelling once a command is sent keeps its documented effect: the
reply still comes, and the channel is out of step. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0; an uncontended
command takes 8 to 38 ns longer and allocates nothing more. No public API changes.

### Changed: the Voice AI AudioSocket server's stop returns after every session's hangup (#753)

In `Verbara.Sdk.VoiceAi.AudioSocket`, `AudioSocketServer.StopAsync` and its disposal returned once they had ended the
live sessions, so a session's hangup (its `audiosocket.connections.closed` count, its duration, every `OnHangup`
handler and its place under `MaxConcurrentSessions`) could still run after the stop returned, most visibly for a
session that had ended on its own just before the stop (the caller hung up or closed, or its subscriber disposed it).
The stop now waits, after ending its sessions, for the hangup of every session the server admitted, including one it
finds part-way through its release. The wait is bounded at about five seconds and ends early when the stop's token is
cancelled; a stop that gives up with hangups still running logs one Warning counting them. A stop called on a hangup
handler's own thread does not wait for that handler's session; a stop started on another thread that the handler then
blocks on waits for it up to the bound. A session-start subscriber still running is not waited for. A host whose
hangup handlers block now stops later, up to the bound. No public API changes. See
[the migration guide](docs/guides/migration-2.12.0.md#the-voice-ai-audiosocket-servers-stop-returns-after-every-sessions-hangup).

### Fixed: an AudioSocket session whose serving fails before it starts reading is released (#770)

When serving an admitted Voice AI AudioSocket session failed before the session started reading — for example because a
metric or trace listener threw while the connection was counted or its span started — the server closed the connection
but never raised the session's hangup. Its channel id and its place under `MaxConcurrentSessions` stayed held for the
life of the server, and a call coming back with the same channel id was refused after the same-id grace. Such a session
is now ended with one hangup frame and its hangup is raised once: the close is counted once, the channel id and the
place are released, its span is stopped, and the server's stop (which waits for every hangup since #753) does not wait
for it. A host logger that throws while the failure is reported no longer keeps the session from ending, and a trace
listener that throws when a kept session's span stops no longer hangs up the call. No API changes. See [the migration
guide](docs/guides/migration-2.12.0.md#a-voice-ai-audiosocket-session-whose-serving-fails-before-it-starts-reading-is-released).

### Changed — BREAKING: AGI `StreamFileAsync` returns `'\0'` when no key stopped the file (#760)

Asterisk reports a key as its character code (`result=49` for `1`, `result=48` for `0`) and sends `result=0` when no
key was pressed. `AgiReply.ResultAsChar` (`Verbara.Sdk.Agi`) read a one-character result as that character, so
`StreamFileAsync` (`IAgiChannel`, `AgiChannel`; `Verbara.Sdk`, `Verbara.Sdk.Agi`) returned `'0'` both when the caller
pressed `0` and when the file played to its end. `ResultAsChar` now reads the result only as a character code: the
character with that code, or `'\0'` when the result is `0`, negative (`-1`: an error, or the channel went away), not an
integer, or beyond `char.MaxValue`. `StreamFileAsync` therefore returns `'\0'` when no key stopped the file and the key
otherwise. `'\0'` does not tell no key from an error: `AgiReply.ResultAsInt` does. The same reading applies to every
reply read with `ResultAsChar` (`GET OPTION`, `CONTROL STREAM FILE`, `WAIT FOR DIGIT`, the `SAY` commands,
`RECEIVE CHAR`). `GetDataAsync` is unchanged: `GET DATA` sends the digits as text. No signature changes. Measured on
Asterisk 22.12.0, 23.6.0 and 24.0.0. See
[the migration guide](docs/guides/migration-2.12.0.md#streamfileasync-returns-0-when-no-key-stopped-the-file).

### Fixed: an AudioSocket session's own ending is no longer reported as a broken transport (#723)

In `Verbara.Sdk.VoiceAi.AudioSocket`, a session that ended while a read was in flight could log `ReadLoopEnded` at
Warning, as if the transport had failed, because the read reached a connection its own ending had just closed. A
connection that failed after its session had started was also reported twice: once as a connection error and again as a
broken read. The read loop now treats a failure that arrives after the session began ending as that ending and logs
nothing, and the server ends a started session through its own ending (a hangup frame, then the close), so the failure
is reported once and `AudioSocket()` returns to the dialplan. A read that fails while the session is live is still
reported once. No public API changes.

### Changed — BREAKING: an AGI value reply that does not close on its line throws, and stops the channel (#763)

Asterisk does not escape a line feed inside a value, so a variable holding `a`, a line feed and `b` is answered
`200 result=1 (a` on one line and `b)` on the next, and the second line is still on the connection ahead of the reply
to the next command. Up to 2.11.x `AgiChannel.SendCommandAsync` (`Verbara.Sdk.Agi`) returned the first line with a cut
`Extra`, and the next command read `b)` as its own reply. Both `SendCommandAsync` overloads, and every helper that goes through them, except the value reads
`GetVariableAsync`, `GetFullVariableAsync` and `DatabaseGetAsync`, which read the value whole (#812), now throw
`AgiException`, with the
command and the reply line, when a `200` reply's value in parentheses has no `)` after it on the line. From then on the
channel is out of step: every later call throws `AgiException` with nothing sent, and the script should end so the
server closes the connection. Through raw `SendCommandAsync`, a value whose text before the line feed contains a `)`
cannot be told from a whole reply: the text up to that line's last `)` is returned, the rest of the line is dropped,
and the line after it is still read as the next reply; the `IAgiChannel` documentation states that limit, the
1023-byte cut that can fall inside a UTF-8 character, and that a trailing carriage return is not kept. Measured on
Asterisk 22.12.0, 23.6.0 and 24.0.0. No signature changes. See
[the migration guide](docs/guides/migration-2.12.0.md#value-reads-return-a-value-holding-line-feeds-whole-raw-sendcommandasync-still-stops-on-one).

### Changed — BREAKING: AGI `EXEC` sends the application and its argument string quoted and escaped (#764)

`IAgiChannel.ExecAsync` (`Verbara.Sdk`, `Verbara.Sdk.Agi`) and the command objects that run a dialplan application
(`ExecCommand`, `DialCommand`, `QueueCommand`, `BridgeCommand`, `ConfbridgeCommand`) sent `EXEC <application>
<arguments>` as given. Asterisk splits an AGI command at spaces and drops `"` and `\` outside quotes, so a space cut
the argument string and the rest was lost (`ExecAsync("Set", "X=a b,c")` stored `a`), and a `"` or `\` never reached
the application. They now send `EXEC "<application>" "<arguments>"`, each part in double quotes with every `\` sent as
`\\` and every `"` as `\"`, so the application receives the argument string as given (`X=a b,c` stores `a b,c`) and
reads its commas, quotes and backslashes by its own rule, as `Application(arguments)` in the dialplan. Quotes or
backslashes added by hand for AGI now reach the application as text: `ExecAsync("Set", "\"X=a b\"")` sets a variable
named `"X` to `a b"` and leaves `X` unset, and `ExecAsync("Set", "X=\"a b\"")` stores `"a b"` in `X`, quotes included. An application name that is empty or holds a space now names no
application: Asterisk runs nothing and `ExecAsync` throws `AgiApplicationNotFoundException` (an empty name used to get
the `520` usage block, and `"Set X=1"` used to run `Set`). `ExecAsync` still leaves out empty arguments; `ExecCommand`
leaves out `null` options and sends empty options as `""`. `EXEC` does not substitute `${...}`, quoted or not. The
twelve activities that run an application send the same argument string as before; what they do changes only when a
property holds a space, `"` or `\`. Quoting adds 2 bytes for the application name, 2 more when there is an argument
string, and 1 for each `\` or `"`, so a command near the 8191-byte bound (#759) can now be refused. Measured on Asterisk 22.12.0 with `Set`, `MSet`, `Dial` and `NoOp`. No signature changes. See
[the migration guide](docs/guides/migration-2.12.0.md#agi-exec-sends-the-application-and-its-argument-string-quoted-and-escaped).

### Fixed: every package carries its licence and third-party notices (#765)

Up to 2.11.x a package held only its `README.md`, so the notices that Verbara.Sdk owes to the work it is built on did
not travel with it. Every package now also carries `LICENSE` (MIT), `NOTICE` and a new `THIRD-PARTY-NOTICES.md`, which
says what each third-party work contributes, its copyright notices and its full licence text: asterisk-java 3.42.0
(Apache License 2.0), from which the AMI action and event types of `Verbara.Sdk.Ami` were generated, and the
smart-turn v3.2 (CPU) model (BSD 2-Clause License) that `Verbara.Sdk.VoiceAi.TurnDetection` embeds. No code changes,
and the SDK's own licence is still MIT.

### Fixed: a second start or a throwing cancellation callback no longer breaks a FastAGI server or its host (#842)

All of this affects `FastAgiServer` (`Verbara.Sdk.Agi`) and was present in 2.11.0. No signature changes.

- **Starting a server that already runs changes nothing.** A second `StartAsync` used to replace the listener: with a fixed
  port it threw `SocketException` and the server soon stopped serving with its port still open; with port 0 it moved to
  another port. A later stop could wait for good. Starts that overlap now bind once, and a start made while a stop is ending
  gives a running server whose `State` says so.
- **A failed start leaves nothing open.** One that could not bind kept its socket, and a port number out of range left
  `State` at `Starting`.
- **A script's cancellation callback that throws no longer ends the process.** When `ConnectionTimeout` (5 minutes by
  default) ran out, a callback registered on the script's `CancellationToken` that threw ended the host's process and every
  call in it. The failures of one connection's callbacks are now one Error line, an `OutOfMemoryException` included, and the
  server goes on serving.
- **Nor does it break a stop.** At `StopAsync` or a disposal the same callback made the call throw `AggregateException` and
  left `State` at `Stopping`. The server now stops and the failures are one Error line; an `OutOfMemoryException` still
  reaches the caller, once the server has stopped.

An `async` callback that throws after its first `await` is not covered: .NET raises that exception on the thread pool, where
it still ends the process. Each connection allocates about 65 bytes more. The package's README quick start did not compile
and now does. See
[the migration guide](docs/guides/migration-2.12.0.md#starting-a-fastagi-server-that-already-runs-changes-nothing).

### Fixed: a host logger or metric listener that throws no longer stops an AGI, ARI or AudioSocket server (#840)

A log provider that threw while a failed accept was being reported ended the accept loop for good: the server took no
connection again and still read as running. It affected `FastAgiServer`, the ARI `AudioSocketServer`,
`WebSocketAudioServer` and `AriOutboundListener`, and the Voice AI `AudioSocketServer`, all also in 2.11.0. What the logger
throws now costs that log line only, and the start, stop and disposal of these servers no longer rethrow it.

A metric listener that throws now loses only that measurement on the counts of refused connections, unserved and closed
streams, transport failures, AudioSocket error frames, observer and subscriber failures, and the outcome and duration of
an AGI script. Such a listener used to keep a script's exception out of the log, report a completed script as a connection
error, or close a call that another `OnSessionStarted` subscriber was serving. On the count of an accepted AGI or Voice AI
connection, of an opened stream, or of frames and bytes, it can still end that one connection, never the server.

Also: an AGI connection is always closed, a `ConnectionTimeout` longer than a timer accepts closes each connection with an
error instead of leaving it open, and a null logger throws `ArgumentNullException` at construction. See
[the migration guide](docs/guides/migration-2.12.0.md#a-host-logger-or-metric-listener-that-throws-no-longer-stops-an-agi-ari-or-audiosocket-server).

### Fixed: stopping an AudioSocket server no longer logs an accept error (#719)

Stopping `AudioSocketServer` (`Verbara.Sdk.VoiceAi.AudioSocket`) could log `AcceptError` at Error for a normal
shutdown, when the stop landed between the accept loop's check and its accept. The loop now ends silently on any accept
failure that arrives once the server is stopping. A failure while the server runs is still logged and still backs off.
No public API changes.

### Changed — BREAKING: `CallFailedEvent` is removed (#714)

`CallFailedEvent`, marked obsolete under `VSDK0009` in 2.11.0, is removed from `Verbara.Sdk.Sessions`, and `VSDK0009` is
retired. The SDK never raised it: every ending is a `CallEndedEvent`, whose `FinalState` is `CallSessionState.Failed` for
a failed call and whose `Cause` carries the hangup cause. Code that names the type now reports `CS0246` (`CS0234` when
fully qualified), and a binary built against 2.11.x throws `TypeLoadException` when it reaches that code. Code that
already moved to `CallEndedEvent` in 2.11.0 needs no change, and nothing changes at run time. See
[the migration guide](docs/guides/migration-2.12.0.md#callfailedevent-is-removed).

### Fixed: a call that ends on hold stops its hold time at the ending (#734)

In `Verbara.Sdk.Sessions`, a call that ended while one of its channels was on hold kept its hold time running:
Asterisk sends no `Unhold` for such a call (measured on Asterisk 22.12.0, 23.6.0 and 24.0.0 when the held party hangs
up, the far party hangs up, or a manager `Hangup` ends the held channel), so `CallSession.HoldTime` kept growing after
`CompletedAt`, and `CallSession.TalkTime` of the ended call shrank without bound and went negative, in the session
metrics, `CallEndedEvent.TalkTime`, agent totals and stored records alike. Every route that ends a call now ends a
running hold at `CompletedAt`; a hold already ended by an `Unhold` is counted once, an `Unhold` reported after the
ending adds nothing, and a stored record written before this fix reads a fixed value. No public API changes.

### Fixed: a channel whose removal reached the session engine first no longer reopens its ended call (#710)

A `ChannelAdded` notification held by an earlier subscriber could reach the session engine after the same channel's
`ChannelRemoved`, for example when another thread hung the channel up through the public `ChannelManager.OnHangup`
while the arrival waited past its one-second turn. The engine then opened a call that never ended (announced with a
second `CallStartedEvent` and saved), or added a leg that stayed present on a live call. It now opens, announces,
joins and saves nothing for such a channel, and records the leg's departure on the call it would have joined. A
removal that is only queued behind its own arrival still ends the call normally. No public API changes. Against
2.11.0 the channel and hangup paths allocate the same bytes; a session arrival allocates the same bytes within the
benchmark's spread and measured up to 7 % slower (about 5 % and 7 % over two rounds).

### Changed: an AudioSocket session nobody serves is hung up (#709)

Up to 2.11.x, an AudioSocket session that no code ever read or wrote stayed open until Asterisk's write failed or
the caller hung up; `AudioSocket()` did not return while the caller kept sending audio. Both AudioSocket servers now hang such a session up after a deadline: they
write one hangup frame and close the connection, so `AudioSocket()` returns and the dialplan continues. Each expiry logs
one Warning that names the channel and counts once on a new counter. A session that ends any other way first is not
counted.

- **`Verbara.Sdk.VoiceAi.AudioSocket`: new `AudioSocketOptions.UnservedSessionTimeout`, default 60 s.**
  - The clock starts once every `OnSessionStarted` subscriber has returned, and the first `ReadAudioAsync`,
    `WriteAudioAsync` or `HangupAsync` stops it for good.
  - `VoiceAiPipeline` reads before its subscriber returns, so it never starts the clock. `OpenAiRealtimeBridge` reads
    once its vendor connection is up, so the clock runs until then.
  - Counter: `audiosocket.sessions.unserved`.
  - A server with no `OnSessionStarted` subscriber now ends every session at once, even with the deadline off.
- **`Verbara.Sdk.Ari`: new `AudioServerOptions.UnservedStreamTimeout`, default 30 s.**
  - It applies to `AudioSocketServer` only; `WebSocketAudioServer` ignores it.
  - The clock starts when the stream is announced, and the first `ReadFrameAsync` or `WriteFrameAsync` stops it.
  - Counter: `audio.streams.unserved`, tagged `audio.transport=audiosocket`.
  - A write that loses the race to the expiry throws `ObjectDisposedException`.
- **`IdleTimeout` documentation corrected.** The documentation no longer says it closes idle streams: it only bounds
  the identification wait and the WebSocket upgrade read. Its behaviour is unchanged.

Accepted values are greater than zero and up to 4,294,967,294 ms, or `Timeout.InfiniteTimeSpan` to turn the deadline
off. Each default is at least ten times the 99th-percentile time from identification to first read or write, measured on Asterisk 22,
23 and 24. The [2.12.0 migration guide](docs/guides/migration-2.12.0.md#an-audiosocket-session-nobody-serves-is-hung-up)
covers both servers.

### Changed — BREAKING: the circuit breaker changes phase in one atomic step, and two overlapping-call races end differently (#705)

`CircuitBreakerState` now keeps a circuit's phase, opening time and probe admission time in one value, and every phase
change swaps that value in one compare-exchange from the exact value the call read. A call can no longer act on a phase
that changed under it or read a phase without its time. Two narrow races between calls to the same key change outcome;
no public signature changes and nothing reports a compiler error:

- **A probe whose circuit a failure re-opened is rejected.** In 2.11.x it could still run, so two calls reached the
  failing dependency in one open window. Expect, in that race only, one more `CircuitBreakerOpenException` (or skipped
  webhook delivery) and one fewer real call.
- **A failure that overlaps the taking of the probe re-opens the circuit** for a full window and counts one opening on
  `circuit.opened` (and `asterisk.push.webhooks.circuit.opened`); in 2.11.x it was ignored.

Every other outcome is what 2.11.x does. The closed path, every call on a healthy circuit, takes about 4 ns instead of
15 ns and still allocates nothing; one open-close cycle allocates 120 bytes. The
[2.12.0 migration guide](docs/guides/migration-2.12.0.md#circuit-breaker) covers both races.

### Documentation: `SECURITY.md` states which release lines receive security fixes (#700)

A security fix ships as a patch on the latest minor line and contains only the fix. A High or Critical fix also
reaches the previous minor line when that line was superseded less than 30 days ago. Older lines get no backports,
and each advisory names the first patched version of every line it covers.

### Fixed: a caller that blocks on an SDK hosted service or a batch save from a single-threaded context no longer hangs (#791)

A thread with a single-threaded `SynchronizationContext`, such as a UI thread, could wait for itself forever when it
blocked on one of these:

- the start or the stop of the AMI, ARI or ARI outbound hosted service, or the start of the Live server's;
- the stop of the ARI audio hosted service, with or without a live stream;
- `SessionStoreBase.SaveBatchAsync` over a store that saves asynchronously;
- `FakeSpeechSynthesizer.SynthesizeAsync` of `Verbara.Sdk.VoiceAi.Testing`.

They now complete, as long as a connection, client, listener, server or store of your own does not need that thread
either. The session manager also reports a failed save without waiting for the thread that raised the change. CA2007 is
now an error for `Verbara.Sdk.Hosting`, `Verbara.Sdk.Sessions` and `Verbara.Sdk.VoiceAi.Testing`. What a caller's own
`await` resumes on is unchanged. No public API changes.

### Changed: after a save that waited, a batch's later saves start off the caller's context (#791)

The default `SessionStoreBase.SaveBatchAsync` calls a custom store's `SaveAsync` once per session. The first save still
starts on the caller's `SynchronizationContext`, or on its `TaskScheduler` if it runs on a custom one, and so does each
one that follows only saves that completed at once. Once a save has really waited, the later ones start off it. Stores
that override the method, the Redis and Postgres ones included, are not affected. No document promised a context or a
scheduler. See [the migration
guide](docs/guides/migration-2.12.0.md#a-batchs-later-saves-can-start-off-the-callers-context).

### Fixed: in Redis, ending an older session no longer hides the newer live session with the same linkedid (#699)

The engine can open a second session for the same `linkedid` on one server (a leg that outlives its ended call opens
its own). When the older session's ending was saved after the newer session's live save (a save resent after Redis
restarted, a store that wraps the SDK's and waits before writing, or two processes watching one server), it overwrote
the server's entry in the `linkedid` index, so `GetByLinkedIdAsync` returned the ended session in place of the live
one until the live session was saved again. An ended save now leaves another session's live entry alone, with or
without `ActiveRecordTtl`; it still writes its own record, and `GetAsync` finds it. If the live session's process died
without ending it, the `linkedid` lookups answer `null` with `ActiveRecordTtl` set, and keep answering the dead live
session without it, as they did before for a session nobody ended. Each process needs 2.12.0: a 2.11.x process still
writes the entry when it ends a session. No public API changes; the save costs the same against 2.11.0. See
[the migration guide](docs/guides/migration-2.12.0.md#in-redis-an-older-sessions-ending-no-longer-hides-the-live-session-with-the-same-linkedid).

### Fixed: a Postgres batch save that fails throws the database's error (#836)

- **`PostgresSessionStore.SaveBatchAsync` throws what ended the batch.** When the connection was lost in the middle of a
  batch (Postgres restarted, for example) it threw an `ObjectDisposedException` about its transaction; when Postgres
  refused the commit, an `InvalidOperationException`. Both are now the `NpgsqlException` that `SaveAsync` already throws,
  usually a `PostgresException` with its `SqlState`. Refused statements and cancellations throw what they threw.
- **Code that catches either of the two old types around a batch save must catch `NpgsqlException`.** See
  [the migration guide](docs/guides/migration-2.12.0.md#in-postgres-a-batch-save-that-fails-throws-the-databases-error).

### Changed — BREAKING: a provider reply missing a field its contract requires is rejected, not read as empty (#698)

Twelve reply fields that the providers' published contracts require are now checked on arrival. An absent, renamed or
recased key used to take an empty default, so the SDK reported an empty transcript, an empty audio chunk, an empty tool
call or an empty error message as if the provider had sent it.

- **Whisper and Azure Whisper**, `text`: `StreamAsync` throws `SpeechProviderFailureException` (see the next entry).
- **Deepgram**, a `Results` frame whose channel lacks `alternatives` or whose alternative lacks `transcript`: the frame is
  counted as unparseable and skipped; the session continues.
- **Speechmatics**, a `RecognitionStarted` greeting whose language pack lacks `word_delimiter`: counted and skipped; the
  session still starts with a space as the delimiter. A missing pack or an explicit `null` behaves as before.
- **OpenAI Realtime**, audio and transcript deltas and the transcript `done` event without their payload: counted on
  `openai_realtime.frames.unparseable`, logged at Warning and skipped. A `response.function_call_arguments.done` without
  `call_id`, `name` or `arguments` runs no handler and sends nothing back; until now it ran the handler with empty
  values. An `error` event without `error` or `error.message` publishes a `RealtimeErrorEvent` carrying the raw frame.

Fields a provider adds, values that were already nullable and other messages on the same connection are unchanged. No
public API changes. Watch the unparseable counters: a rising count means replies are missing a required key, from a
provider format change or from a proxy or test double that drops it. Most fields are still unchecked (below), so a
steady count does not prove the format is unchanged.

Only these twelve fields are checked. The other 61 reply fields the SDK reads (35 speech-to-text, 20 text-to-speech, 6
Realtime) still take their default when a key is absent, renamed or recased, because either the vendor publishes no
required set for them or the field belongs to a message whose type is decided first. A rename there still passes
unnoticed when the reply is read. AssemblyAI, Cartesia, ElevenLabs and LMNT have no openly licensed machine-readable
contract to check against, so none of their fields is checked. See
[the migration guide](docs/guides/migration-2.12.0.md#a-reply-missing-a-field-its-contract-requires-is-rejected).

### Changed — BREAKING: an unreadable Whisper, Azure Whisper or Google reply throws `SpeechProviderFailureException` (#698)

When one of these three recognizers cannot read its reply body (a missing `text`, the `{"text":null}` reply 2.11.0
already rejected, a wrong shape, or a body that is not JSON), `StreamAsync` throws `SpeechProviderFailureException` with
`Signal = ErrorFrame`, the provider name and the reply body in the message, and the original `JsonException` as
`InnerException`. In 2.11.x it threw a bare `JsonException` that named an internal type and dropped the body, which the
documented `StreamAsync` contract did not list. A caller that catches `JsonException` must catch
`SpeechProviderFailureException` instead; nothing reports a compiler error. `VoiceAiPipeline` behaves as before. The
[2.12.0 migration guide](docs/guides/migration-2.12.0.md#an-unreadable-whisper-azure-whisper-or-google-reply-throws-speechproviderfailureexception)
has both changes.

### Changed — BREAKING: an HTTP speech provider reports every HTTP failure as `SpeechProviderFailureException` (#736)

The six providers that call their vendor over HTTP (`WhisperSpeechRecognizer`, `AzureWhisperSpeechRecognizer` and
`GoogleSpeechRecognizer` in `Verbara.Sdk.VoiceAi.Stt`; `AzureTtsSpeechSynthesizer`, `SpeechmaticsSpeechSynthesizer` and
`LmntSpeechSynthesizer` on its HTTP transport in `Verbara.Sdk.VoiceAi.Tts`) threw types no `StreamAsync` or
`SynthesizeAsync` contract listed. A status outside 2xx now throws `SpeechProviderFailureException` with the new
`SpeechProviderFailureSignal.HttpStatus`, the status in `Code`, the start of the reply body in the message (at most 512
characters, with the provider's own API key replaced by `[redacted]`) and an `HttpRequestException` with the same
`StatusCode` inside; it was the raw `HttpRequestException` of `EnsureSuccessStatusCode`. A request that gets no complete
answer (a refused or reset connection, a name that does not resolve, a TLS failure, or the `HttpClient` timeout while
your token is not cancelled) throws `SpeechProviderFailureException` with `Signal` `Transport`, `Code` `null` and the
client's exception inside; it was `HttpRequestException`, or `TaskCanceledException` for the timeout, which read as your
own cancellation. A reply body cut off mid-stream is the same `Transport` failure: on Azure TTS, Speechmatics and LMNT
over HTTP it was a raw `HttpIOException`, and it now arrives after the audio that did arrive; on Whisper, Azure Whisper
and Google, which read the whole reply first, that includes a 4xx or 5xx whose body was cut off. A token you cancelled
still throws `OperationCanceledException`. The streaming synthesizers' `HttpClient` timeout covers only the wait for
the headers, so a body that stalls after them ends only when you cancel. Nothing reports a compiler error: a
`catch (HttpRequestException)` or `catch (OperationCanceledException)` around these providers no longer runs for a
rejection, an unreachable vendor or a vendor timeout, and a `switch` over `SpeechProviderFailureSignal` without a
default arm misses `HttpStatus`. Through `VoiceAiPipeline` nothing changes. See
[the migration guide](docs/guides/migration-2.12.0.md#a-rejected-or-unanswered-request-to-an-http-speech-provider-throws-speechproviderfailureexception).

### Added: an AMI connection's state and session number in one read (#813)

`IAmiConnection.StateAndSession` (`Verbara.Sdk`, `Verbara.Sdk.Ami`) returns an `AmiConnectionSnapshot`: the
connection's `State` and the `SessionNumber` of its most recent AMI session to reach `Connected`, read together at one
instant. The number is 0 before the first connect, 1 once the first session connects, and one more at each later
session, whether `ConnectAsync` or the reconnect loop started it; it does not move on a loss, during the reconnect's
attempts or on the caller's ending. `StateChanged` and `Reconnected` are delivered later, one handler at a time, so
behind a slow handler a loss and a reconnect can both happen while `State` reads `Connected` again; comparing the
snapshot taken at a load with a later one through `IsSameLiveSessionAs` tells the same session from a new one at the
moment of the read. It is `true` only when both read `Connected` with the same number; snapshots of two connection
objects are not comparable, since every connection numbers its first session 1. `AmiConnection` reads the pair from one
atomic value, so a read never pairs `Connected` with an earlier session's number. The interface member has a default
that answers the implementation's `State` with a `SessionNumber` of `null`, so an `IAmiConnection` of your own keeps
compiling; a wrapper whose inner connection never changes should forward it, and one that can switch to another
connection keeps the default, since its numbers would restart. Not breaking. See
[the migration guide](docs/guides/migration-2.12.0.md#an-ami-connection-tells-you-which-session-it-is-on) and
[troubleshooting](docs/guides/troubleshooting.md#detecting-an-ami-loss).

### Added: a Postgres session row whose process died is ended, and ended rows can be deleted (#697)

`PostgresSessionStoreOptions` gains `ActiveRecordTtl` (at least 30 seconds) and `CompletedRetention` (greater than
zero), both unset by default. Until now an active Postgres row whose process died stayed active for ever, and ended rows
were never deleted. With `ActiveRecordTtl` set and the SDK sessions host running, each process refreshes an owner row
every third of the ttl, and any process ends the rows whose owner stopped refreshing: `Completed` when the call was
connected, on hold or in a conference, `Failed` otherwise, with metadata `cause = expired`. A process that was taken
for dead, or whose refresh came late, writes its held calls again; that write never reopens a call that really ended,
never overwrites a newer save, and leaves alone a row that another process still refreshing has saved. With `CompletedRetention` set, ended rows older than it are deleted, 1,000 per
statement. A value out of range throws `OptionsValidationException` when the store resolves. With both options unset
the store sends the same SQL as 2.11.x. Turning either on needs the new `002_add_session_owners.sql` migration first;
the [2.12.0 migration guide](docs/guides/migration-2.12.0.md#postgres-migration-002) says how to apply it while the
running processes keep saving. Save time and bytes are unchanged against 2.11.0 with the options unset.

### Fixed: stopping the NATS bridge during its first connect closes the socket before any handshake (#694)

`NatsBridge` stopped while its default connection was still connecting could leave behind a socket the TCP connect
had opened but the NATS client had not taken yet. The client then finished the handshake on that abandoned connection
and only closed it afterwards. Now a socket that arrives after the stop gave up on the connect is closed before the
client reads from it, and one that arrived earlier is closed as part of giving up. NATS.Client.Core 3.4.1 still has the
gap, so the fix applies to it too. No public API changes.

### Fixed: a stopping NATS bridge sends the events it holds, or reports how many it gave up (#839)

When its host stopped, `NatsBridge` dropped the events still waiting for the broker, with no log line and no count. With the
broker up it could also close its connection before the last events were written, after counting them as published. The stop
now sends what the bridge holds while it is connected and asks the broker to confirm, for at most two seconds and never past
the host's shutdown token. If the broker is away, it does not wait. In 2 000 stops against a real broker, the bridge without
the fix lost 56 events it had counted as published; with it, none.

What a host can notice:

- Events a stop gives up are added to `asterisk.push.nats.events.failed`, and one Warning (event id 13) gives their number.
  An alert on that counter can now fire when a host stops during a broker outage: those events were lost before too,
  uncounted. The number can be 0 when only the broker's confirmation is missing.
- A stop can take up to two seconds longer when the broker is connected but does not answer.
- A stopped bridge can be started again, on a new connection. A second start used to reuse the closed connection, and every
  event failed.
- An event lost to an `OutOfMemoryException` is still counted at once, but the bridge no longer logs or swallows the
  exception: it reaches `TaskScheduler.UnobservedTaskException`.
- A metric listener that throws no longer makes one event count as both published and failed, and a stop that lands while
  the bridge is subscribing no longer logs a failure.

`asterisk.push.nats.events.published` counts events handed to the NATS client, not events the broker received; its
description now says so. An event published while the host stops is normally neither sent nor counted. See
[the migration guide](docs/guides/migration-2.12.0.md#a-stopping-nats-bridge-sends-or-reports-the-events-it-holds).

### Fixed: a queue listing read before `QueueManager.Clear` does not bring the queues back (#684)

`QueueManager.Clear` called while a queue listing was being read let the rows read before the clear put the emptied
queues back, with their members and waiting callers. It now behaves as `RemoveQueue` already did: those rows are
dropped, and a listing asked for after the clear admits the queues again. When a listing's barrier timed out, the
callers it admitted are announced later; a `RemoveQueue` or `Clear` in between used to let that late announcement raise
`CallerJoined` for a caller already taken out, with no `CallerLeft` to follow. Those callers are no longer announced.
No public API changes.

### Documentation: `HasUnreconciledLoss` reads `false` while a load of the server runs (#695)

The remarks of `VerbaraServer.HasUnreconciledLoss` and `UnreconciledLossDelivered`, and the high-load tuning guide,
said that a channel reconciliation which did not cover the loss, an overlapped one included, leaves the reading `true`.
While any load of the server runs (the start, the reload after a reconnect, or `RequestInitialStateAsync`) the reading
is `false`, also when the overlapping read was that load's own; once the load ends it reads `true` again unless the
load covered the loss. A caller that retries should read it again once no load runs. The text now says so, and a test
pins the behaviour. No behaviour or public API changes.

### Changed — BREAKING: the MeetMe names and the `live.server` span tag are removed, and `ConferenceManager` is sealed (#683)

The `Verbara.Sdk.Live` surface whose 2.11.0 warning said "Removed in Verbara.Sdk 2.12.0." is gone, and its id
`VSDK0008` is retired. The [2.12.0 migration guide](docs/guides/migration-2.12.0.md#deprecated-surface-removed) has the
details and the replacement for each.

- **`MeetMeManager`, `MeetMeRoom`, `MeetMeUser`, `MeetMeUserState` and `VerbaraServer.MeetMe`** (`VSDK0008`). Use
  `ConferenceManager`, `ConferenceRoom`, `ConferenceUser`, `ConferenceUserState` and `VerbaraServer.Conferences`,
  which track the same rooms, participants and events. Code that still names the old types reports `CS0246`,
  `CS0234` when it qualifies them, and `CS1061` for `server.MeetMe`.
- **`ConferenceManager` is sealed.** A class that derives from it reports `CS0509`; a binary built against 2.11.x
  that derives from it fails to load. Wrap the manager or add extension methods instead. `ConferenceRoom` and
  `ConferenceUser` are sealed too (#735); neither has a public or protected constructor, so no class outside the SDK
  could derive from them, and such a class now reports `CS0509` instead of `CS1729`.
- **The `live.server` span tag.** No Live span carries it. A server in a `VerbaraServerPool` tags `server.id`, its
  pool id; a standalone server's spans carry neither tag. A dashboard or trace query that filters on `live.server`
  matches nothing until it filters on `server.id`. The counter `live.server.subscriber_faults` keeps its name. See
  [the migration guide](docs/guides/migration-2.12.0.md#the-liveserver-span-tag-is-removed).

Bytes allocated and time per event of the conference paths are unchanged against 2.11.0. The conference benchmark is
renamed `ConferenceManagerBenchmark` and runs without a band until it has its own baseline.

### Changed — BREAKING: AGI `ExecAsync` returns Asterisk's reply, a missing application throws, and the `HANGUP` notice is no longer read as a reply (#737)

`IAgiChannel.ExecAsync` and `AgiChannel.ExecAsync` (`Verbara.Sdk`, `Verbara.Sdk.Agi`) return `ValueTask<int>`: the integer of Asterisk's
`200 result=` reply to `EXEC`, which is the dialplan application's own value. Up to 2.11.x the reply was read and
dropped, so an `EXEC` of an application Asterisk does not have looked like a success. `200 result=-2` (no such
application; nothing ran) now throws the new `AgiApplicationNotFoundException`, an `AgiException` whose `Application`
names it; any other reply that is not `200`, or carries no integer, throws `AgiException` with the raw reply line, and
`511` still throws `AgiHangupException`. `0` says only that the application ran: a `Dial` that reaches no one returns
`0`, and its outcome is in `DIALSTATUS`. `-1` is returned, never thrown, and does not by itself mean the channel hung
up: `Dial` without its `g` option, and `Queue`, return `-1` when the party who answered hangs up first, with the caller
still connected. The AGI reader no longer reads Asterisk's `HANGUP` notice as a reply: up to 2.11.x
`FastAgiReader.ReadReplyAsync` returned it as the reply to the next command (status `-1`, empty result), and every later
reply was one line off. The reader now returns the command's own reply and reports the notice in the new
`HangupNoticeReceived` on `FastAgiReader`, `AgiChannel` and `IAgiChannel` (a default interface member returning
`false`), which turns `true` once the first reply read after the notice is read. In `Verbara.Sdk.Activities`, the twelve
AGI activities that run `EXEC` fail when the application does not exist (`StartAsync` throws
`AgiApplicationNotFoundException`, status `Failed`), and any other value completes them; `DialActivity` and
`QueueActivity` read `DIALSTATUS`/`QUEUESTATUS` after `EXEC` returns unless the channel had already read the `HANGUP`
notice, so an answered call whose called party hung up first gives `DialStatus` `ANSWER`. Code that implements
`IAgiChannel` reports `CS0738` until its `ExecAsync` returns `ValueTask<int>`, and a method-group conversion to a
delegate returning `ValueTask` reports `CS0407`; code that only awaits `ExecAsync` compiles unchanged, and a binary
built against 2.11.x that calls it fails with `MissingMethodException`. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0
over three capture runs (570 sessions): `-2` for a missing application in 30 of 30 sessions; `-1` with the caller still
up after an answered `Dial` or `Queue` whose called party hung up first, in 60 of 60; after a hang-up inside the
application the notice never preceded the `-1` reply, and Asterisk answered every command sent after it; a status read
sent at once after the `-1` reply got its value in 150 of 150. See
[the migration guide](docs/guides/migration-2.12.0.md#execasync-returns-the-applications-value-and-a-missing-application-throws).

### Added: Live passes on every dial's destination, each dialplan step and the transfer's channel ids (#814)

`ChannelManager.DialBegan` and `ChannelManager.DialEnded` (`Verbara.Sdk.Live`) are raised for every `DialBegin` and
`DialEnd` that names a destination channel. Each carries `ChannelDialInfo`: the dialing channel's `Uniqueid`, the
destination's `DestUniqueid` and, on the end, the `DialStatus`, as Asterisk reported them. A dial that names no dialing
channel, which is the shape of every AMI `Originate`, is passed on with `CallerUniqueId` null instead of being dropped.
A dial is identified by the pair of ids, so a `Dial` of several endpoints or a queue that rings several members reports
one dial per destination. `ChannelDialBegin` and `ChannelDialEnd` are raised exactly as before, first.
`ChannelManager.ChannelDialplanStep` is raised for each `Newexten` the channel table applies, after the channel's
context, extension and priority have moved; Asterisk sends `Newexten` only to a manager user that reads the
`dialplan` class. `BridgeTransferInfo` gains `TransfererUniqueId`, `SecondTransfererUniqueId` and
`TransfereeUniqueId`, filled from the `AttendedTransfer` and `BlindTransfer` events (the second is always null on a
blind transfer); its constructor and `Deconstruct` are unchanged, and the new `BridgeManager.OnAttendedTransfer` and
`OnBlindTransfer` overloads take the ids. With no subscriber, none of the new notifications allocates or queues
anything. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0 captures of originates, blind and attended transfers.

### Added: `ConfBridgeActivity` joins a conference with ConfBridge's own arguments; `MeetmeActivity` is deprecated (#688)

`MeetmeActivity` always ran ConfBridge, not app_meetme. `ConfBridgeActivity`, in the same namespace, is named for the
application it runs and takes its arguments: `RoomNumber`, then the optional `BridgeProfile`, `UserProfile` and
`Menu`. An unset slot is sent empty, or not at all when nothing after it is set. `MeetmeActivity` is marked
`[Obsolete]` with `VSDK0010` and is removed in 2.13.0; until then it behaves as in 2.11.x. Its `Options` property was
sent as ConfBridge's second argument, which ConfBridge reads as a bridge profile name: MeetMe-style letters such as
`q` or `M` failed the join, measured on Asterisk 20, 22 and 24. The
[2.12.0 migration guide](docs/guides/migration-2.12.0.md#vsdk0010) has the mapping.

### Changed — BREAKING: the conference subscriber-fault counter is named `live.conferences.subscriber_faults` (#688)

The Live counter of conference subscribers that throw was published in 2.11.0 as `live.meetme.subscriber_faults`. It
is renamed in one step, with no release that emits both names, so a sum over every `.subscriber_faults` instrument
counts each fault once. An alert or dashboard on the old name reads 0 until it moves to the new one; nothing fails to
compile. The number of instruments is unchanged. See
[the migration guide](docs/guides/migration-2.12.0.md#the-conference-subscriber-fault-counter-is-renamed).

### Changed: `Verbara.Sdk.OpenTelemetry` moves to OpenTelemetry 1.22 (#826)

`Verbara.Sdk.OpenTelemetry` now declares `OpenTelemetry`, `OpenTelemetry.Extensions.Hosting`,
`OpenTelemetry.Exporter.OpenTelemetryProtocol` and `OpenTelemetry.Exporter.Console` at `>= 1.22.0` instead of
`>= 1.21.0`, and `OpenTelemetry.Exporter.Prometheus.AspNetCore` at `>= 1.22.0-beta.1` instead of `>= 1.21.0-beta.1`, so
the five packages move together. An application that references one of them itself below the new floor, or
pins another OpenTelemetry package they need (such as `OpenTelemetry.Api`) below 1.22 with central transitive pinning,
fails restore until it moves. Upstream changes an application can see, breaking ones first:

- **OTLP cookies (upstream breaking):** the `HttpClient` the exporter creates no longer keeps a cookie the endpoint sets
  and sends it back. This reaches `WithOtlpExporter` with its defaults. A `Cookie` set through `Headers` is still sent.
  Over HTTP/protobuf in a host that registers `IHttpClientFactory`, the exporter uses the host's client, which keeps
  cookies as before.
- **OTLP `ExportProcessorType.Simple` (upstream breaking):** a span is exported by a thread of the processor, not by the
  thread that ended it, so it may not have been sent when the call that ended it returns, and at most 2048 wait before
  further ones are dropped. `ForceFlush()` waits for them. The default, `Batch`, is what `WithOtlpExporter` uses.
- **`Baggage.Current` (upstream breaking):** a change made inside an awaited method no longer reaches its caller, and the
  static `Baggage` helpers honour an empty baggage passed to them. The SDK does not use baggage.
- **Experimental OTLP disk retry, on non-Windows (upstream breaking):** a retry directory under one that its group or
  other users can write to, `/tmp` included, makes creating the exporter throw `UnauthorizedAccessException`.
  `OTEL_DOTNET_EXPERIMENTAL_OTLP_DISK_RETRY_CHECK_PERMISSIONS=false` turns the check off. Disk retry is off unless an
  application turns it on.
- **`ForceFlush()` with batch export:** it waits for exports still in progress, where it could report success before they
  ended. With the default, `Batch`, it can now take longer or return `false`.
- **OTLP fixes:** a metrics batch above `MaxRequestSizeBytes` is sent as several requests instead of being dropped,
  which with cumulative temporality stopped every metric until a restart; and a gRPC export over `https` recovers after
  a connection that did not negotiate HTTP/2.
- **Prometheus scrape:** metrics that do not fit in `MaxScrapeResponseSizeBytes` are left out, with an error event,
  instead of failing the whole scrape with HTTP 500, which still happens when none of them fits; counter and histogram points that end up as the same series are
  added together, where only the first was served; and a tag named `__name__` is not written.

The default endpoint (`http://localhost:4317`), protocol (gRPC), headers and timeout are unchanged, and so are the
`OTEL_EXPORTER_OTLP_*` settings and the names the SDK's metrics are served under. New tests pin the exporter defaults,
those settings, the cookie handling and the `Simple` export. No public API change. See
[the migration guide](docs/guides/migration-2.12.0.md#opentelemetry-122).

### Changed: Dependabot no longer proposes Microsoft.Extensions version updates, or Npgsql and Microsoft.Bcl majors (#686, #739, #796)

The daily NuGet update job ran out of time in most runs since October. Its Microsoft.Extensions group retried a version
it can never write, because shipped packages declare that band through a floor property, and spent 25 to 38 minutes on
it. #686 removed the group, and #739 stops version updates for those packages: the band is raised by hand in
`Directory.Packages.props`. Security updates still come through. The remaining `System.*` and
`Microsoft.CodeAnalysis.*` group is renamed `runtime-band`. #796 stops major updates of Npgsql and the
`Microsoft.Bcl.*` packages, as for `Microsoft.AspNetCore.*`: a new major of those is planned by hand, while their
patches, minors and security updates still come through. No package changes.

### Fixed: disposing the session reconciliation service cancels the sweep in flight (#681)

`SessionReconciliationService.Dispose()` released its cancellation source without cancelling it, so a sweep that was
still running kept going on a token nothing could cancel. It now cancels the sweep, then releases the source. A disposal
that races `StopAsync`, or comes twice, still throws nothing to either caller. No public API changes.

### Changed: CI fails when a provider capture or a vendored contract has no provenance sidecar (#815)

A new check, `scripts/check-provenance-sidecars.py`, runs over the repository in the Audit Test Asserts job beside the
recording redaction scan. Every capture under a `Recordings/` directory and every vendored file under `contracts/`
needs a sibling `*.provenance.json` that parses and carries the keys its class requires; a key recorded as null, an
empty or a blank string counts as missing. A contract's sidecar names its upstream commit and a licence file, and the
check fails when that file's licence is not the one the sidecar declares. Two Asterisk recording trees, whose
provenance is recorded per directory, are excluded by exact path. The check runs a built-in valid tree and three broken
ones first, so a check that finds nothing fails. The provider recording guide adds a third sidecar class,
`spec-derived`, for a fixture whose field set comes from a vendor's published contract and whose values are written
locally, and whose terms verdict must read `not-applicable`, because it holds no provider output; it also lists the
licence of each provider's published contract beside the verdict on its output. No package changes.

### Changed: test runs that share one Docker daemon keep their networks and containers apart (#773)

Every Docker network and container a functional, integration or realtime test run creates is now named
`{prefix}{purpose}-{8 hex}` and labelled `org.verbara.test.prefix={prefix}`, so a run can list and remove only what it
created. Two optional environment variables keep concurrent runs apart: `VERBARA_FUNCTIONAL_DOCKER_PREFIX` (default
`verbara-`) and `VERBARA_FUNCTIONAL_DOCKER_SUBNET`, an IPv4 range from which each network takes a free `/24` instead of
drawing on the daemon's default address pool. A malformed value of either fails the run before anything is created.
The test helper that stops, starts, pauses or kills the Asterisk container no longer falls back to a fixed container
name, which could reach a container of a manual compose stack. `CONTRIBUTING.md` documents both variables. No package
changes.

### Changed: provider contracts are vendored and the SDK's use of them is checked (#816)

The repository now keeps, at pinned upstream commits, the API contracts that Deepgram, Speechmatics (realtime), Google
Speech-to-Text v1, OpenAI (the Realtime events and the transcription response) and Azure OpenAI (api-version
2024-02-01) publish, each with its licence and a provenance record, under `contracts/`. A governance test fails when a
provider model, a text frame the SDK sends or a message kind it receives has no entry saying which part of a contract
it depends on or why it is not watched. `contracts/` is repository-only material under its publishers' licences (one is
CC BY 4.0), and the pack job now fails if any package carries a file from it. CI installs PyYAML pinned to the version
that generated the checked-in normalized forms. No code or API change: the only package change is that every package's
`NOTICE` and `THIRD-PARTY-NOTICES.md` now state that `contracts/` is outside the MIT License and ships in no package,
and list each contract with its source, licence and the normalized form derived from it.

### Changed: the coverage lane fails when a shipped assembly is not measured (#774)

The coverage lane read only the aggregate rates, so any shipped assembly smaller than the margin over the
`lines_valid_min` floor could drop out of the measurement with the check still green. A new check,
`scripts/check-coverage-assemblies.py`, fails the lane unless every assembly under `src/` is in the merged report and
nothing that is not shipped is measured; a missing or unreadable input fails it too. The coverage settings now exclude
every `*.TestInfrastructure.*` helper, which was counted as shipped code: the measured line rate moves from 94.34% to
about 94.2% because the denominator is smaller, not because coverage was lost, and the floor stays at 94%. No package
changes.

### Changed: the AOT check no longer fails with exit 143 from .NET CLI telemetry (#756)

On a fresh runner the first `dotnet` command with telemetry on started a background probe that the CLI ended on exit,
and the AOT check reported the probe's exit code 143 as its own. The AOT check job of the CI workflow, the AOT validation
workflow and `tools/verify-aot.sh` itself now opt out of .NET CLI telemetry, and the script checks each stage's exit code separately and names the stage of any failure,
including one ended by a signal. Every existing check is unchanged. No package changes.

### Changed — BREAKING: a connected inbound call ends on its caller's own hang-up cause (#818)

`Verbara.Sdk.Sessions`: a connected inbound call that the session engine observed whole, from its creating channel,
over the SDK's own `AmiConnection`, now ends on the caller's own cause: `Completed` with normal clearing when the
caller hangs up with 16, whatever the last leg's cause, and `Failed` with the caller's cause otherwise (2.11 read the
last departure). A cause of 0 decides nothing. Every other call ends as in 2.11: a call that arrived over a wrapped or
custom `IAmiConnection`, an originated call, a call after any attended transfer other than an agent's transfer of the
caller, a call whose conversation goes on without its caller, a call joined from a snapshot or by an attach walk, and
a call open across a reconnect, a dropped event, a detach or re-attach, a server instance replacement, a failed
session handler or connection observer, or an `Events`/`Filter` action on that AMI session. A call waiting in a queue
or left alone still ends on the waiting caller's cause. The final state still follows the state table: a call still reported
transferring ends `Failed`, as before.

### Changed — BREAKING: a call with two overlapping holds stays on hold until its last held channel is resumed (#818)

`Verbara.Sdk.Sessions`: `HoldTime` is the union of the hold intervals of the call's channels. A second hold while
one runs joins it, an unhold of a channel that is not held ends nothing, and `CallResumedEvent` is raised once, at the
end of hold of the last held channel (2.11 resumed the call, and stopped the clock, at the first unhold). A held
channel that hangs up while the call goes on ends its own hold, with no `CallResumedEvent`. Measured on
Asterisk 22.12.0, 23.6.0 and 24.0.0 with the SDK as the AMI observer, in both orders of the two ends of hold.

### Added: `QueueSession.CallsLeftByKey` (#818)

`Verbara.Sdk.Sessions`: queue visits the caller left by pressing the queue's exit key, which app_queue counts neither
answered nor abandoned. A visit is counted once, at the leave, when no abandon was reported, the leave's dialplan
location (context, extension or priority) differs from the join's, and no event may have been lost since the visit
opened (no reconnect and no event dropped by the connection's full event buffer). `CallsOffered` equals answered +
abandoned + left by key + waiting only for a settled set of visits within one metrics window, and not for a visit first
seen in a queue snapshot.

### Changed — BREAKING: a call only the PBX answered is not connected (#829)

`Verbara.Sdk.Sessions`: a call answered only by the dialplan (an IVR, an announcement, an `Answer()` after a `Dial()`
nobody answered) no longer counts as connected. The answer is kept in the new `CallSession.PbxAnsweredAt`, in UTC, and
moves no state. An IVR call that hangs up normally still ends `Completed`, now with no `ConnectedAt`, `WaitTime` or
`TalkTime`; a call whose dial nobody answered and whose dialplan then answered stays `Dialing` (`Ringing` if the dialed
party rang) and ends `Failed`, with no `CallConnectedEvent` (2.11.x connected it and ended it `Completed`). The rule
applies only when the engine saw the call whole up to that answer; any other call is handled as in 2.11.x. Read
`PbxAnsweredAt` for "the PBX picked up" and `ConnectedAt` for "a person answered". See
[the migration guide](docs/guides/migration-2.12.0.md#a-call-only-the-pbx-answered-is-not-connected).

### Changed — BREAKING: an answered call whose hang-up reports no cause ends completed (#PRNUM)

`Verbara.Sdk.Sessions`: a call answered while still in its initial state (an IVR, an announcement, a voice bot, an originate
whose far end answers) that no dial or queue reached now ends `Completed` when its last channel hangs up with cause 0, "not
defined", as it already did on cause 16. Asterisk reports 0 on some ordinary endings: the application of an originate that
returns, an AMI `Hangup` with no `Cause` on a channel in no bridge. Up to 2.11.x such a call ended `Failed`. `HangupCause` stays
`NotDefined`, any other cause still ends the call `Failed`, and so does cause 0 on a call that was dialed, queued, left alone or
connected. Failed counts drop and completed counts rise by the same number. An application that fails, such as an
`AudioSocket()` with no audio for 2 seconds, can also leave cause 0: to keep seeing those calls, read the ones that ended
`Completed` with `HangupCause.NotDefined`. See
[the migration guide](docs/guides/migration-2.12.0.md#an-answered-call-whose-hang-up-reports-no-cause-ends-completed).

### Added — BREAKING: `CallSessionState.LeftAlone` and `CallLeftAloneEvent` (#829)

`Verbara.Sdk.Sessions`: a connected call whose caller goes on in the dialplan with nobody else is now `LeftAlone` (value
11; no other value moves) and raises one `CallLeftAloneEvent`. A call enters it when the caller leaves a bridge empty and
its dialplan carries on, or when a later queue visit ends unanswered while the caller is still up. Dialplan steps that
belong to the caller's own hang-up (the `h` extension, a hang-up handler) do not count, and a caller who hangs up while
waiting in that queue is not left alone. Up to 2.11.x such a call stayed `Connected`, or `Queued`, until something else
moved it. It leaves the state when a dial answers, when it enters a bridge where someone is, at a queue join or at its
ending: `Completed` on the caller's cause 16, `Failed` on any other. Code that switches over the state needs the new
value or a `default`. A store keeps the call as `Connected` plus a mark, so a 2.11.x process still reads it. See
[the migration guide](docs/guides/migration-2.12.0.md#a-call-whose-other-party-leaves-is-left-alone).

### Added: `ICallSessionManager.GetDialplanStepReception` says whether dialplan steps arrive (#829)

The left-alone state after a bridge empties needs the `Newexten` events, which Asterisk sends only to an AMI user with
the `dialplan` read class and a filter that lets them through. `GetDialplanStepReception(serverId)` returns a
`DialplanStepReceptionInfo` whose `Reception` is `NotYetObserved`, `Receiving` or `NotReceiving`, judged from what
arrives and without sending anything to the PBX, or `null` for a server the engine was never attached to. A server's
`NotReceiving` is logged at `Warning` (EventId 22, `DialplanStepsMissing`) once, and again only if steps had arrived in
between; a later step is logged once at
`Information` (EventId 23, `DialplanStepsArrive`). The interface member has a default body that returns `null`, so an
implementation of your own keeps compiling. See
[the migration guide](docs/guides/migration-2.12.0.md#the-entry-after-a-bridge-empties-needs-the-dialplan-class).

### Changed — BREAKING: a successful attended transfer into a bridge returns the call to connected (#829)

`Verbara.Sdk.Sessions`, `Verbara.Sdk.Live`: when Asterisk reports a successful attended transfer of a connected call into
a bridge that already holds two or more of its channels, the call returns to `Connected` at that report, with one
`CallTransferredEvent` and then one `CallConnectedEvent`. Up to 2.11.x it stayed `Transferring` and ended `Failed`,
normally with cause 16; it now ends as a connected call does. Every other transfer keeps the 2.11.x behaviour.
`BridgeTransferInfo` gains `DestinationBridgeId`, and the `BridgeManager.OnAttendedTransfer` overload that takes the
three channel ids takes the destination bridge too. See
[the migration guide](docs/guides/migration-2.12.0.md#a-successful-attended-transfer-into-a-bridge-returns-the-call-to-connected).

### Changed — BREAKING: a held channel's hold ends at its hang-up while the call goes on (#829)

`Verbara.Sdk.Sessions`: Asterisk sends no `Unhold` for a held channel that hangs up, so up to 2.11.x `HoldTime` kept
growing through the conversation that followed, most often after a transfer by a party that had put the call on hold. It
now stops at that channel's `Hangup`, and `TalkTime` grows by the difference; while another channel is still held, the
hold goes on. The hang-up moves no state and raises no `CallResumedEvent`. A hold starts and ends on the SDK's own clock
when it handles the report, as before, so a pause of the process or its host while one is pending shows in `HoldTime`.
See
[the migration guide](docs/guides/migration-2.12.0.md#a-held-channels-hold-ends-at-its-hang-up-while-the-call-goes-on).

### Changed: a stored session that cannot be read no longer stops a list read or the maintenance (#829)

`Verbara.Sdk.Sessions.Redis`, `Verbara.Sdk.Sessions.Postgres`: `GetActiveAsync`, the Redis maintenance and the Postgres
sweep skip a record they cannot read, log its session id at `Warning` (EventId 2) and go on; up to 2.11.x one such record
could fail the whole read. A read of one session (`GetAsync`, either `GetByLinkedIdAsync`) still throws on it, and now
also refuses records 2.11.x returned incomplete, such as one with a null participant. The Redis `DeleteAsync` now removes
a session whose record cannot be read. These checks add 805 to 897 bytes per record read against 2.11.0 (4.6 to 6.2 %).
Reading the active calls took about 2 % more time from Postgres and 3 to 5 % more from Redis; reading one session showed no
measurable difference from Redis and 0.5 % from Postgres. See
[the migration guide](docs/guides/migration-2.12.0.md#a-stored-session-that-cannot-be-read-is-skipped-by-a-list-read-and-by-the-maintenance).

### Fixed: a call's saves reach Postgres in the order they were made (#829)

The session manager starts a call's next save without waiting for the previous one, and on two pooled connections they
could commit out of order and leave the older record, so a restored call came back in an earlier state. The saves of one
call now run one after another; saves of different calls still run at once. `SaveBatchAsync` is not ordered against a
`SaveAsync` of the same session.

### Fixed: a restored call keeps what it knew of its queue visit, its holds and its answers (#829)

`Verbara.Sdk.Sessions`: the stored record gains optional members for the queue visit, the held channels, the PBX's answer
and the left-alone state, each written only when it holds something, and a queue leave, an abandon report and an answer
in the call's initial state now save the call. A 2.11.x process reads a 2.12.0 record, and the other way round. A save to
Postgres allocates about 312 bytes (4 %) more than in 2.11.0, the ordering of the previous entry included.

### Changed: the release provenance gate sets aside performance runs (#680)

The publish job's check that the tagged commit shipped through main now ignores the check runs of
`.github/workflows/perf-regression.yml`, matched by workflow path as it already does for release hygiene and
Dependabot's updates. That workflow judges benchmarks against a baseline and runs only on a schedule or by hand, so it
never shows whether a commit was built. A hand-dispatched red performance run on the 2.11.0 candidate, already reviewed
and accepted, had refused the publish. A performance regression on a candidate is now read from the performance
workflow and its breach issue. No package changes.

### Changed: the release provenance gate sets aside the .NET 11 canary (#807)

The publish job's check that the tagged commit shipped through main now also ignores the check runs of
`.github/workflows/dotnet11-canary.yml`, matched by workflow path as it already does for release hygiene, the
performance workflow and Dependabot's updates. The canary builds, tests and publishes the tree on the next .NET major,
a toolchain no package ships with, fails by design when a preview breaks it, and is not a required check; its weekly
run attaches to whatever commit is main's HEAD, so a red canary on a release commit would have refused the publish of
a green build. No package changes.

## [2.11.0] - 2026-11-26

### Changed — BREAKING: six `StatusEvent` members and seven AMI types deprecated for 2.11.0 are removed (#621)

The symbols whose 2.10.0 warning said "Removed in Verbara.Sdk 2.11.0." are gone from `Verbara.Sdk.Ami`, and their ids
`VSDK0002` and `VSDK0007` are retired. The [2.11.0 migration guide](docs/guides/migration-2.11.0.md) has, for each one,
who is affected, the compiler error and what to write instead.

- **`StatusEvent.State`, `CallerId`, `Account`, `BridgedChannel`, `Link` and `BridgedUniqueId`** (`VSDK0002`). Each
  bound a header no supported Asterisk sends on a `Status` frame, so each was always null; re-measured on the pinned
  22.12.0, 23.6.0 and 24.0.0 images before the removal. Read `ChannelStateDesc`, `CallerIdNum`, `AccountCode` or
  `BridgeId` instead. A frame that did carry one of the headers keeps it in `RawFields`.
- **`DbPrefixGetAction`, `ExecAction`, `JitterBufStatsEvent`, `MasqueradeEvent`, `PriEventEvent`,
  `RtpReceiverStatEvent` and `RtpSenderStatEvent`** (`VSDK0007`). No Asterisk registers the two actions, and no
  supported Asterisk emits the five events. Use `DbGetTreeAction` or `CommandAction`/`RawAction` for the actions. An
  event of one of the five names still reaches every subscriber, as a base `ManagerEvent` with its headers in
  `RawFields`.

A binary built against 2.10.x that names one of these symbols fails with `MissingMethodException` or
`TypeLoadException` when it reaches it, until it is recompiled against 2.11.0.

### Changed — BREAKING: the chan_websocket and meter surface deprecated for 2.11.0 is removed (#622)

The symbols of `Verbara.Sdk.Ari` and `Verbara.Sdk.Sessions` whose 2.10.0 warning said "Removed in Verbara.Sdk 2.11.0."
are gone, and their ids `VSDK0003`, `VSDK0004` and `VSDK0006` are retired. The
[2.11.0 migration guide](docs/guides/migration-2.11.0.md) has the details and the replacement for each.

- **`IChanWebSocketSession.SendXonAsync` and `SendXoffAsync`** (`VSDK0004`). Both threw `NotSupportedException`:
  chan_websocket has no XON/XOFF command. Flow control arrives from Asterisk as `ChanWebSocketMediaXoff` and
  `ChanWebSocketMediaXon` on `ControlMessages`. A class that implements the interface explicitly reports `CS0539` on
  the two members until they are deleted.
- **`ChanWebSocketHangup` and `ChanWebSocketMediaBuffering`** (`VSDK0004`), with their `kind` rows and their
  `ChanWebSocketJsonContext` getters. No session ever published either. JSON an application stored through the context
  with `"kind":"hangup"` or `"kind":"media_buffering"` no longer deserializes.
- **`ChanWebSocketDtmf.DurationMs`** (`VSDK0004`). It was always 0: `DTMF_END` carries no duration on any supported
  version, re-measured on the GA images.
- **The `ChanWebSocketDtmf` constructor and `Deconstruct` change, with no earlier warning:**
  `ChanWebSocketDtmf(string Digit, int DurationMs)` becomes `ChanWebSocketDtmf(string Digit)`, and
  `Deconstruct(out string Digit, out int DurationMs)` becomes `Deconstruct(out string Digit)`.
- **`AudioStreamMetrics.BufferUnderruns`** (`VSDK0003`) and **`SessionMetrics.SessionsTimedOut` and
  `SessionsOrphaned`** (`VSDK0006`). **The instruments `audio.buffer.underruns`, `sessions.timed_out` and
  `sessions.orphaned` leave their meters.** None has recorded a measurement since 2.7.0, and `audio.buffer.underruns`
  never did.

A binary built against 2.10.x that names one of these symbols fails with `MissingMethodException`,
`MissingFieldException` (the three meter fields) or `TypeLoadException` when it reaches it, until it is recompiled.

### Changed — BREAKING: the bridge format arguments are named for what they format (#624)

`Bridges.PlayAsync(…, format:)` becomes `announcerFormat:` and `Bridges.RecordAsync(…, format:)` becomes
`recorderFormat:`, on `IAriBridgesResource` and `AriBridgesResource`. They are the audio formats of the Announcer and
Recorder channels, sent as `announcer_format` and `recorder_format`. Under the old name one `RecordAsync` call carried
two "formats" whose names inverted their wire keys: `RecordAsync(id, "rec", "slin16", format: "wav")` compiled and
asked for a `slin16` file recorded through a `wav` channel. `recordingFormat`, the file format (`format` on the wire),
keeps its name, and the channel `Channels.RecordAsync` is not renamed.

Only a call site that names `format:` on either member is affected: it reports `CS1739` until the argument is
renamed. Each argument keeps its position, type and default, the request is the same byte for byte, and a binary built
against 2.10.x keeps running. The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#the-bridge-format-arguments-are-named-for-what-they-format) has the before and after.

### Fixed: a queue member's missed ring raises `CallRingNoAnswerEvent`, and `AgentSession.CallsMissed` counts it (#646)

`CallRingNoAnswerEvent` was declared, and `IAgentSessionTracker` counted it into `AgentSession.CallsMissed`, but the
SDK never raised it: Asterisk's `AgentRingNoAnswer` was read and dropped. So every consumer that counts missed offers
from the event counted 0, and `CallsMissed` stayed 0. Now the session manager raises one `CallRingNoAnswerEvent` for
each `AgentRingNoAnswer` Asterisk reports for a call it holds and has not ended. That is, app_queue rang a member and
the member did not answer, because the ring timed out or the member answered busy. The call is found on the server
that reported the frame. `QueueName` is the queue the frame names, else the call's. `AgentId` is the agent the frame
names, else the member's interface. On every capture, from 20.20.1 to 24.0.0, app_queue names no agent, so for an
ordinary member `AgentId` is its interface. A member rung and missed twice is reported twice.

What a consumer sees change: subscribers to `CallRingNoAnswerEvent` start receiving it. `IAgentSessionTracker` now
holds a session keyed by the member's interface for a member that missed a call, and lists it in `ActiveAgents`. Its
`CallsMissed` counts the misses, and its other statistics stay at zero, because the tracker still counts a connected
call only for an agent known by name. Filtering `CallRingNoAnswerEvent` in your own subscription changes only your
handlers: the tracker still receives the event, so `CallsMissed` and `ActiveAgents` cannot be turned back from there.

The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#callringnoanswerevent-is-raised-and-iagentsessiontracker-lists-members-that-only-missed-calls) has who is affected and what to do.

### Added: `CallRingNoAnswerEvent.AgentInterface` names the member that did not answer (#646)

`CallRingNoAnswerEvent` gains `string? AgentInterface { get; init; }`: the interface of the member that did not answer,
exactly as Asterisk reported it, and `null` when the report named none. It is an init-only member, as on
`CallConnectedEvent`, so the record's constructor and `Deconstruct` are as before. Comparing whole values is affected:
an event built positionally with the same other values is no longer equal to a published one.

### Added: `SendFlashAction.Receive` asks for the flash on the named channel (#646)

`SendFlashAction` gains `bool? Receive { get; set; }`, written as `Receive: true` or `Receive: false` after `Channel`
when set, and not written when null, so an existing action is unchanged on the wire. With `true`, measured on Asterisk
20.20.1, 22.12.0, 23.6.0 and 24.0.0, the flash is raised on the named channel itself. Without the field, it is raised
on the other leg of the call. What Asterisk does with `false` was not measured.

### Added: every session notification names the Asterisk instance it came from (#659)

`SessionDomainEvent` gains `Instance`, an `AsteriskInstanceIdentity?` carrying the `SystemName` the Asterisk instance
gives itself in `asterisk.conf`. It is not a positional parameter, so existing constructors, `Deconstruct` and pattern
matches are unchanged, and `ServerId` keeps its meaning: the pool key the host chose. The value is read once per AMI
session, at login, from the `CoreSettings` reply the connection already requests, and is set before any subscriber
sees the notification. After a reconnect, a notification carries the identity read for the AMI session it belongs to,
so a buffered event of the lost session keeps the old name. `null` means unknown: no `systemname` configured (an empty
value), an AMI user that may not read `CoreSettings`, a read that failed or timed out, a connection that has no AMI
session (a fake `IAmiConnection`), or a notification built by the caller. Two notifications that both carry `null`
are not known to come from the same instance. `AsteriskInstanceIdentity` refuses an empty name and compares by value;
`IAgentSessionTracker` copies the identity of the notification that caused each agent state change. `Instance` is
part of a notification's value, so two notifications that differ only by it are no longer equal.

### Changed — BREAKING: a call is connected each time someone answers it (#661)

"Connected" now means one thing for the notification, the state and the connection time: the call is in conversation
with someone now. Code that counts answered calls, starts assistance or reserves capacity from `CallConnectedEvent`
should read the [2.11.0 migration guide](docs/guides/migration-2.11.0.md#what-a-connected-call-means).

- **One `CallConnectedEvent` each time the call enters `Connected`** from `Dialing`, `Ringing`, `Queued` or
  `Transferring`, whatever report made it: a leg's answer, the dial outcome, a bridge entry, an agent's connect or the
  queue's report. A re-queued call and a call back from a transfer now raise one more. None is raised on a return from
  hold (that is `CallResumedEvent`), after a reload or an admission, or for a call the dialplan answers with no dial or
  queue. `CallSession.ConnectedAt` is the first connection the SDK observed and never moves after it.
- **A connected or transferring call that joins a queue waits in `Queued`.** It used to stay `Connected` or
  `Transferring`. The enum's ordinals do not move. A call that hangs up while waiting ends on the cause of the channel
  that waited: `Completed` on a normal hangup if it was ever connected, `Failed` otherwise.
- **`CallConnectedEvent.WaitTime` is the wait of that connection:** from the start of the queue visit it answers, from
  creation for a first connection with no queue, or from the instant the call became `Transferring` for a return from a
  transfer. `CallSession.WaitTime` does not change.
- **The event's `QueueName`, `AgentId` and `AgentInterface` are those of its own connection.** `QueueName` is `null`
  unless the connection answers a queue visit. `CallSession.AgentInterface` and `CallSession.AgentId` follow the most
  recent connection (they kept the first), `null` after a connection that names none; `CallSession.QueueName` keeps the
  last queue.
- **`CallEndedEvent.FinalState`** (new, not positional) says whether the call ended `Completed` or `Failed`, so a stored
  notification carries its outcome; it is `null` when the event is built with the positional constructor.
- **A queue visit that ends unanswered returns the call to where it was.** When the caller abandons the queue
  (`QueueCallerAbandon` then `QueueCallerLeave`) or leaves by the queue's exit key (a leave whose `Context`, `Exten` or
  `Priority` differ from the join's), the call returns, on the next report of the channel that waited, to the state it
  had before the queue: `Connected`, `Transferring` or the never-connected state it came from. A call that never talked
  to anyone ends `Failed` with no `ConnectedAt`, even when the dialplan answered it, unless someone else answers it
  afterwards (an overflow `Dial` that answers, another channel of the call answering, or its own entry into a bridge
  where someone already is); that raises `CallConnectedEvent` with no queue and no member. Its own answer or a bridge
  entry alone connects nothing. The guide lists the known limits, among them that what the call knows about its visit is
  not saved in a session store.
- **An unhold resumes only a call that is on hold.** From any other state it moves nothing and raises no
  `CallResumedEvent`. The held channel's own unhold ends the hold time even after the call left `OnHold` (a held call
  that is transferred); another channel's unhold does not.

### Fixed: a call answered before a reconnect reload ends `Completed` whichever order its legs reach the SDK (#673, #674)

A call answered before a reconnect reload, or before the manager's first attach, and waiting in a queue could end
`Failed` with `NormalClearing` when the caller hung up normally. The `Status` snapshot opens the call from the first leg
it lists, and when a queue member's new or ringing leg came first, the call opened as never connected and stayed so.
The same happened when the member's leg arrived live while the snapshot was being read and the caller's answered leg
came from the snapshot. Now a leg the snapshot reports, joining the call as a new leg, raises the call to that leg's
state when it is further along. A call the snapshot opened is raised to ringing or connected; a call the manager
watched open is raised only to connected, so a ringing leg changes nothing it watched, and a leg that arrived live
raises nothing. The raise publishes no `CallConnectedEvent` and stamps no `ConnectedAt`, as the opening does not, and
moves no call that is queued, on hold or further along. The
[2.11.0 migration guide](docs/guides/migration-2.11.0.md#a-call-is-announced-connected-each-time-someone-answers-it)
lists the two cases whose ending or `ConnectedAt` this changes.

### Added: `CallConnectedEvent.AgentInterface` names the member whose connection the event announces (#615)

`CallConnectedEvent` gains `string? AgentInterface { get; init; }`: the interface of the member whose connect the event
announces, exactly as Asterisk reported it in that connect (`PJSIP/agent1`, or the `Local` interface of a member that
is a `Local` channel), and `null` when the SDK has none. It is taken from the connect being announced: app_queue's
connect report, the connect of an agent known by name, or, for a call that never joined a queue, the interface the
call recorded. So a call answered in a queue, transferred into a second queue and answered there by another member is
announced twice, and the second announcement names the second member. `CallSession.AgentInterface` is unchanged: it
keeps the call's first member, so a consumer that needs the member of a given connection reads it from the event.

An init-only member, not a positional one: the record's constructor and `Deconstruct` are as before, and a
notification built with the positional constructor alone names no member. A consumer that compares whole
`CallConnectedEvent` values sees that the published ones now carry the member, so they are no longer equal to one built
positionally with the same other values.

To roll back, keep the property and stop setting it (it then reads `null`), or revert together with every consumer
that reads it: a consumer compiled against the property does not build, or fails to bind at run time, against a
package that lacks it.

### Changed — BREAKING: a Whisper or Azure Whisper reply with `"text": null` makes `StreamAsync` throw (#636)

The Whisper and Azure Whisper recognizers (HTTP) now throw `JsonException` from `StreamAsync` when the vendor replies
`{"text":null}`. Before, they returned no result and no error, silently. Both vendor contracts require `text`.
Nothing reports a compiler error.

`VoiceAiPipeline` absorbs the exception: it counts the transcription as failed, publishes a `PipelineErrorEvent` and
goes back to listening. A caller that drives `StreamAsync` directly sees the exception and must handle it; the
[2.11.0 migration guide](docs/guides/migration-2.11.0.md#a-whisper-or-azure-whisper-reply-with-a-null-text-makes-streamasync-throw) shows how.

### Fixed: an STT provider reply with `null` in a required field is skipped and counted, not passed on (#636)

The STT recognizers now check, when they read a provider reply, that a field the vendor contract says is never `null`
is not `null`. Before, an explicit `null` there was read without an error and reached the caller as a result with no
text or no kind. Whisper and Azure Whisper, which now throw, have their own entry above.

- **Deepgram and Speechmatics (WebSocket).** A frame with `null` in a required field is skipped. It counts once on
  `stt.frames.unparseable`, and the stream goes on with the next frame. The fields are Deepgram's `type` and
  `transcript`, and Speechmatics' `message` and `content`.
- **Speechmatics.** A `null` entry in `results`, or a `null` first alternative, is skipped. The entries left keep
  their text and their confidence. Before, it threw `NullReferenceException` and ended the stream.

### Changed: STT transcript and kind fields with no vendor guarantee accept `null` (#636)

Google's `transcript`, Cartesia's `type` and `text`, and AssemblyAI's `type` and `transcript` have no vendor contract
that says they are never `null`. So these fields accept `null`:

- A `null` transcript is read as empty text. The result does not tell a missing transcript from an empty one.
- A `null` kind is read as an empty kind. The frame is ignored, as a frame of an unknown kind is, and is not counted.

Two read sites go through the same check but cannot reject anything today, by design: the Google reply, because it has
no field left that must not be `null`, and Speechmatics' second read of the `RecognitionStarted` greeting, because the
first read already rejects a `null` kind. They use the check so that a field added later is held to its contract.

The requests the SDK sends do not change: every request type serializes to the same bytes as before. No public API
changes.

### Fixed: an OpenAI Realtime event with `null` in a required field is skipped and counted, not passed on (#640)

The OpenAI Realtime bridge now checks, when it reads a vendor event, that a field the vendor contract says is never
`null` is not `null`. Before, an explicit `null` there was read without an error and reached the caller, a function
handler or the bridge's own dispatch. Such an event is now skipped: it is logged once at Warning with the
`JsonException`, counted once on `openai_realtime.frames.unparseable` (meter `Verbara.Sdk.VoiceAi.OpenAiRealtime`,
tagged `voiceai.provider`), and the call goes on with the next event.

- **`type: null`, on any event.** Before, the event was dropped without being counted or logged.
- **A transcript delta or a final transcript with `delta` or `transcript` `null`.** Before, it was published as a
  `RealtimeTranscriptEvent` whose `Transcript` is `null`.
- **A function call with `call_id`, `name` or `arguments` `null`.** Before, a `null` `name` threw
  `ArgumentNullException` and ended the bridge's session while the caller was on the line; a `null` `call_id` or `arguments` ran the registered handler and
  published a `RealtimeFunctionCalledEvent` with the `null` value. Now no handler runs, no `RealtimeFunctionCalledEvent`
  is published and nothing is sent back to the vendor.
- **An audio delta with `delta: null`** was already skipped and counted. Its Warning now carries the `JsonException`;
  before, it carried no exception.

An `error` event whose `error.message` is `null` still publishes one `RealtimeErrorEvent` with the message
`unknown error`, uncounted, as before: the vendor names a failure, so the bridge reports it rather than skipping it. A
`null` event root is still ignored without being counted.

The messages the bridge sends do not change: every request type serializes to the same bytes as before. No public API
changes.

### Changed: the TTS synthesizers read provider replies through the null check, which rejects nothing today (#641)

The Cartesia, Deepgram, ElevenLabs and LMNT synthesizers now read each provider reply with the same check the STT
recognizers use (#636): a reply field declared never `null` is rejected when it arrives as `null`. No reply is rejected
by it today, by design. No vendor contract that the SDK can check says that any TTS reply field is never `null`, so
every reply field is declared nullable, and an explicit `null` reads exactly as it did before. The check is wired in so
that a field added later is held to its contract. Azure and Speechmatics return raw audio and have no JSON reply to
check.

- **Cartesia's `type`.** It is now declared nullable. A frame whose `type` is `null` or absent is ignored, as a frame
  of an unknown kind is, and is not counted. Its `data` is not played, and the audio after it still arrives. This was
  already the behaviour before; tests now pin it.
- **A `null` reply root** (the frame `null`) is still ignored without being counted, for all four providers.

The requests the SDK sends do not change: every request type serializes to the same bytes as before. No public API
changes.

### Fixed: an ElevenLabs or LMNT reply whose `error` is `false`, `0`, `{}` or `[]` no longer ends the synthesis (#653)

The ElevenLabs and LMNT synthesizers look for a bare `error` member in a reply they cannot otherwise read, because that
member is how these vendors mark a failure. Any `error` that was not a string, `false`, `0`, `{}` and `[]` included, was
taken as the vendor's failure: `SynthesizeAsync` threw `SpeechProviderFailureException` with the `ErrorFrame` signal and
the synthesis ended. Such a value says that no error occurred. The reply is now counted once on
`tts.frames.unparseable` and skipped, like any other reply the synthesizer cannot read, and the audio around it still
arrives. An `error` that holds a value (a non-empty string, object or array, a number other than zero, or `true`)
still ends the synthesis with the vendor's failure, as before. No public API changes.

### Changed: `Verbara.Sdk.OpenTelemetry` moves to OpenTelemetry 1.21 (#618)

`Verbara.Sdk.OpenTelemetry` now declares `OpenTelemetry`, `OpenTelemetry.Extensions.Hosting`,
`OpenTelemetry.Exporter.OpenTelemetryProtocol` and `OpenTelemetry.Exporter.Console` at `>= 1.21.0` instead of
`>= 1.20.1`, and `OpenTelemetry.Exporter.Prometheus.AspNetCore` at `>= 1.21.0-beta.1` instead of `>= 1.20.1-beta.1`, so
the five packages move together. One consequence reaches every application that references the package:
`OpenTelemetry.Api` 1.21.0 declares `System.Diagnostics.DiagnosticSource >= 11.0.0` for `net10.0` (1.20.1 declared
10.0.0), so a `net10.0` application now restores that package and ships its own `System.Diagnostics.DiagnosticSource.dll`
11.0.0 instead of using the shared framework's copy. Upstream changes an application can see:

- **Prometheus scrape:** a metric whose unit is not an underscore-separated suffix of its name is served without its
  `# UNIT` line (Prometheus rejected the whole response); array- and map-valued attributes are JSON-encoded, and
  `byte[]` Base64-encoded, instead of written as the .NET type name; a series that appears twice in one response is
  dropped instead of making Prometheus reject the response.
- **Configuration:** `OpenTelemetryLoggerOptions` is bound from `Logging:OpenTelemetry` by the configuration binding
  source generator, and an empty boolean value there is ignored; `SelfDiagnosticsOptions` is bound from
  `OpenTelemetry:SelfDiagnostics` when that section is present.
- **Experimental OTLP disk retry, on non-Windows:** creating the exporter throws `UnauthorizedAccessException` when
  another user could change the retry directory. Set
  `OTEL_DOTNET_EXPERIMENTAL_OTLP_DISK_RETRY_CHECK_PERMISSIONS=false` to turn the check off.

The SDK's own meters and activity sources are unaffected: the scrape and OTLP export tests pass unchanged. No public API change.

### Added: `VerbaraServer.HasUnreconciledLoss` and `UnreconciledLossDelivered` say, per server, when a lost event is due for reconciliation (#630)

A host that runs `Verbara.Sdk.Live` without the session sweep can now tell which server lost an event and when a
reconciliation can cover it, without a `MeterListener` and without attributing spans by parent.

- **`VerbaraServer.HasUnreconciledLoss`** is `true` when an event the full buffer dropped has been delivered through
  (every event received before it has been dispatched) and no covering channel read has covered it since. It is the
  reading the session sweep acts on since 2.10.0, now public. `false` means "nothing to reconcile now", not "nothing
  lost": it also reads `false` while the drop is behind the backlog, while a reconnect is pending, while a load of the
  server is running (its start's, the reload after a reconnect, or `RequestInitialStateAsync`, which reads the
  channels itself), and over a connection that is not the SDK's own `AmiConnection`.
- **`VerbaraServer.UnreconciledLossDelivered`** (`Action<VerbaraServer>`) is raised once for each loss, when that
  reading first reads true for it: when delivery passes a drop (drops passed together give one notice), or, when a
  load of the server or a pending reconnect was holding the reading `false` then, when it ends without having covered
  the loss. One notice per loss: none is repeated when a reconciliation or a later load does not cover it. A reconnect whose reload covers raises none, so a handler
  never starts a reconciliation that would overlap the reload. Subscribe before `StartAsync`, or read the property once
  after subscribing: a handler added later hears nothing for a loss already announced. It runs on a thread-pool
  thread, outside the AMI reader and any event dispatch, so a `ReconcileChannelsAsync` started from it can cover the
  drop. A notice can be stale by the time a handler runs (a load started, or another read covered the loss), so read the
  property before reconciling as well; a reconciliation that does not cover leaves the reading `true`, so read it
  after the call and retry. A subscriber that throws is logged at Warning
  and counted on the new `live.server.subscriber_faults`; the others still run.
- The [high-load guide](docs/guides/high-load-tuning.md#session-reconciliation)'s *Live without Hosting* section now
  starts from this route; the counter route stays, unchanged, for versions before 2.11.0.

### Added: Live's spans of a pooled server carry `server.id` (#630)

`live channel-reconcile`, `live state-load` and `live originate` carry `server.id`, the pool id, when the server is in
a `VerbaraServerPool` (read when the span starts); a standalone server's spans carry none.

### Changed: `live.server` is documented obsolete; it is removed in 2.12.0 (#630)

`live.server` on `live channel-reconcile` and `live state-load` holds the Asterisk version, not a server identity. It
keeps that value through 2.11.x; a dashboard that wants the server should read `server.id` before 2.12.0, which
removes the tag. `VerbaraSemanticConventions.Resource.ServerName`'s documentation no longer cites a
`VerbaraServer.Name` that does not exist: the SDK does not set that Resource attribute. See the
[2.11.0 migration guide](docs/guides/migration-2.11.0.md#the-liveserver-span-tag-is-obsolete).

### Fixed: a covered lost event could read pending again and cost one extra `Status` (#630)

A channel read took its loss sample before it took its opening number, so a read that sampled before another read's
whole run and opened after it published the older sample over the newer one: a loss the other read had covered read
pending again, and the session sweep (or a host's own loop) sent one more `Status` than it needed. The sample is now
taken in the same step as the opening, so a read opened later never carries an older sample. It never read an
uncovered loss as covered.

### Fixed: a queue listing being read when the host calls `RemoveQueue` no longer brings the queue back (#638)

`QueueManager.RemoveQueue` took the queue out of the table but left no mark in the queue listings being read at that
moment. A load applies the rows of a `QueueStatus` answer only once the answer is complete, so a row read before the
removal was applied after it: the queue was recreated and marked listed, its members were added back to
`GetQueueObjectsForMember`, and its waiting callers were admitted again and counted joined on
`live.queue.calls.joined`. This applied to a start, a reconnect reload, `ReconcileQueuesAsync` and a targeted discovery
listing.

`RemoveQueue` now records the removal in every listing being read, the way a caller's `Hangup` already is, and that
listing's rows for the removed queue are not applied. A listing asked for after the removal still admits the queue
again, with the members and waiting callers Asterisk lists, as the next event that names it already did. No public API
changes.

### Added: the AMI capture driver can hold a load on Asterisk while it measures room exits (#648)

`scripts/capture-ami-recording.py` has a `confbridge-exits-under-load` workload. It walks a ladder of background
load levels (`--load-levels 0,150,400`, where `0` is the control). Each level is held on a second manager session
with `Events: off`, so the measured connection carries no control traffic. The load is ConfBridge participants
hearing a tone, plus bridged loopback calls with RTP both ways, restarted on a staggered schedule. At each level the
workload runs normal ConfBridge exits, then reliefs by an INVITE with `Replaces`, alone in the room and beside a
participant who stays. The room's `ConfbridgeList` is requested the moment a participant hangs up before its
`ConfbridgeLeave` arrives. Load samples (channel counts, the container's CPU time) enter the measured stream as
`UserEvent: CaptureLoad`. Each level ends with an outcome line reporting whether the load stayed within 10 % and
how far the reader fell behind Asterisk's `Timestamp`. `--tap-only` streams the unredacted tap to disk without
reducing it, for takes over the recording cap, and `--cpus` caps the container's CPUs. The workload raises the container's open-files limit, since the
image's 1024 caps Asterisk near 280 such channels. Existing workloads are
unchanged. The tests run in the `Coverage Script Tests` job. No package changes.

### Fixed: a reconnect reload no longer drops the events dispatched while it replaces its subscription (#600)

On every reconnect, on the reconnect loop and on the caller's own `ConnectAsync`, `VerbaraServer` released its event
subscription and then took a new one. `AmiConnection` keeps its observers across sessions and was already dispatching
the new session's events while the reload ran, so an event dispatched between the two steps reached no observer and
was recorded nowhere. A `Hangup` lost there had two outcomes:

- **A hung-up channel could come back.** When an older channel snapshot (from `RequestInitialStateAsync`,
  `ReconcileChannelsAsync` or `RequestChannelSnapshotAsync`, read before the hangup) was applied after it, the table
  had no record of the departure and admitted the channel again. It stayed in `Channels`, with its call held open,
  until a later full reload removed it.
- **Otherwise the channel lost its cause.** The reload's own `Status` removed it as `RemovedByReload`, with no
  `HangupCause`, instead of ending it with the real one.

Any other event in that window (`Newchannel`, a queue or conference leave, an agent or bridge event) was lost the same
way. The window was a few microseconds, longer on a loaded host.

Now the server keeps the subscription it took at start for as long as that subscription's stream has not ended, so
nothing falls between two subscriptions. It subscribes again only after the connection completed or failed the
previous stream, which `AmiConnection` never does. A custom `IAmiConnection` that ends its observers' streams with
each session keeps being subscribed again on each reconnect, as before; it must end them before it raises
`Reconnected`.

### Changed — BREAKING: an `OnStreamConnected` observer that throws loses no connection (#631)

`AudioSocketServer` and `WebSocketAudioServer` now guard each `OnStreamConnected` subscription on its own, and
`CompositeAudioServer`, which `AddVerbara` registers and which forwards from both, inherits that guard with its code
unchanged. An observer that throws on a new stream loses nothing but its own call: the connection stays open and
registered (`GetStream` finds it, `ActiveStreamCount` counts it, its audio flows), and every observer subscribed after
it still receives that stream. An observer that throws on the completion a server's disposal raises no longer stops the
disposal: `DisposeAsync` returns normally and every other observer is completed. The failure is counted on
`audio.stream_connected.subscriber_faults` (meter `Verbara.Sdk.Ari.Audio`, tagged `audio.transport` with `audiosocket`
or `websocket`), then logged once at Warning with the exception: `[AudioSocket] OnStreamConnected observer failed; the
connection and the other observers go on: channel_id=<id>` (or `[WebSocketAudio] …`, and `… failed on the completion;
…`). The fault is counted before the line is written, and a logger that throws on that line is ignored. The observer
that threw stays subscribed; one composed through an Rx operator (`Where`, `Select`, …) is ended by that operator on
its first exception. `OutOfMemoryException` is not caught. What breaks: up to 2.10.x, a throwing observer lost that
connection (the server logged `Connection error` at Error, then closed and deregistered it), the observers after it
never received the stream, and a throw on the completion made `DisposeAsync` throw; an observer that threw `ObjectDisposedException` while the server was stopping was dropped with no trace, and is now counted and logged at Warning like any other observer failure. An observer that threw to refuse a
stream must now dispose that `IAudioStream` itself. Why: one observer's bug should not drop a caller's audio or hide
the stream from the other observers. The `IAudioServer.OnStreamConnected` and `CompositeAudioServer` XML documentation
now states this. See the [troubleshooting guide](docs/guides/troubleshooting.md#an-onstreamconnected-observer-that-throws-ari-audio-servers).

The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#an-onstreamconnected-observer-that-throws-loses-no-connection) has who is affected and what to write.

### Changed: an AudioSocket stream's `Disconnected` is documented as the stream's end, not the call's outcome (#649)

Asterisk ends an AudioSocket connection the same way for a hangup, for its own shutdown and for most of its failures,
and a stalled Asterisk ends nothing, so an AudioSocket stream cannot tell them apart: it ends as `Disconnected` alone
for all of them, and `Error` only for an error frame from the peer. The `IAudioStream.StateChanges` and
`AudioStreamState` XML documentation now says so and points to the AMI or ARI connection's loss as the way to learn that
Asterisk failed. The Warning and `audio.transport.failures` record the transport failures the SDK saw, never a count of failed
calls: Asterisk resets only some of its failures, and a server that writes audio faster than real time can also see a
reset on an orderly ending. See the
[troubleshooting guide](docs/guides/troubleshooting.md#an-ari-audiosocket-stream-ended-as-disconnected-a-hangup-or-a-failure).
No behaviour or public API changes.

### Added: an AudioSocket stream counts the frames its full buffer drops (#631)

When its consumer falls behind, an ARI AudioSocket stream's full receive buffer discards the oldest frame, as before;
each discarded frame now adds one to `audio.frames.dropped` (meter `Verbara.Sdk.Ari.Audio`, tagged
`audio.transport=audiosocket`), the counter WebSocket streams have recorded their drops on since 2.10.0, so the two
transports report loss alike. The frame is still counted in `audio.frames.received`. No public API change. See the
[troubleshooting guide](docs/guides/troubleshooting.md#audioframesdropped-an-ari-audio-streams-consumer-fell-behind).

### Changed — BREAKING: an activity, voice pipeline or realtime bridge subscriber that throws stops nothing else (#633)

A subscriber of an activity's `StatusChanges` (`ActivityBase`, `AmiActivityBase`, `AriActivityBase` and every shipped
activity), of `VoiceAiPipeline.Events` or of `OpenAiRealtimeBridge.Events` now has its own guard, put in place when it
subscribes. If it throws from `OnNext`, `OnError` or `OnCompleted`, every other subscriber still gets the notification,
in subscription order. Nothing is thrown from the call that raised it. For an activity that call is `Subscribe` (for the
replay of the current status), `StartAsync`, `CancelAsync` or `DisposeAsync`. For the pipeline and the bridge it is the
session loop or `DisposeAsync`. An activity ends as it would with no failing subscriber and runs its cancellation work:
an ARI activity whose subscriber throws on `Cancelled` still runs `OnCancellingAsync`. A voice session goes on serving
the call and is not counted failed.

The pipeline and the bridge count each failure first and then log one Warning with the exception:
- the pipeline counts on `voiceai.pipeline.subscriber_faults` (meter `Verbara.Sdk.VoiceAi`) and logs
  `VoiceAi pipeline event subscriber threw on <EventType>; …`;
- the bridge counts on `openai_realtime.subscriber_faults` (meter `Verbara.Sdk.VoiceAi.OpenAiRealtime`) and logs
  `[<ChannelId>] A Realtime event subscriber threw on <EventType>; …`, with the channel id of the call whose event it
  was.

The event type reads `completion` for a failure at the disposal. That line belongs to no call, so the bridge's reads
`[00000000-0000-0000-0000-000000000000]`. If the logger throws on that line, the exception is ignored.

An activity's failure is **counted, not logged**, because the activity bases hold no logger. It is counted on
`activities.status.subscriber_faults`, tagged `activity.type` with the activity's type name, on a new meter
`Verbara.Sdk.Activities`. `VerbaraTelemetry.MeterNames` now lists that meter, so a host that registers the SDK's
meters sees it: the list has 16 meters, where it had 15.

A subscriber subscribed directly stays subscribed. One composed through an Rx operator (`Where`, `Select`, `OfType`, …)
is ended by that operator on its first failure; that failure is counted once, and the other subscribers go on.
`OutOfMemoryException` is not caught. No public symbol is added or removed.
`StatusChanges` is still typed `IObservable<ActivityStatus>`, but it is no longer the
activity's `BehaviorSubject`: a cast of it to `BehaviorSubject<ActivityStatus>` or `ISubject<ActivityStatus>` now
fails.

What breaks: up to 2.10.x, a throwing subscriber kept the later subscribers from that notification. Its exception also
left the call that raised it:
- an activity could be left in `Starting`, with `StartAsync`, `CancelAsync` or `DisposeAsync` throwing the
  subscriber's exception, and an ARI activity skipped `OnCancellingAsync`;
- an activity whose subscriber threw on `InProgress` ended `Failed` without executing, and `StartAsync` threw the
  subscriber's exception; one that threw on `Completed` turned a completed activity into a `Failed` one. From 2.11.0
  the activity executes, so its side effects happen (a dial dials), and it ends `Completed`;
- the pipeline's or the bridge's session ended as failed (`voiceai.sessions.failed`, `openai_realtime.sessions.failed`).
  The realtime bridge README documented this ("still ends the session");
- not so for a pipeline subscriber that threw on `TranscriptReceivedEvent`, `ResponseGeneratedEvent` or
  `SynthesisEndedEvent`. The pipeline publishes them inside its recognition, handler and synthesis steps, and the step
  took the exception for its own failure. It logged `VoiceAi pipeline error [<Stt|Handler|Tts>] …` at Warning, raised a
  `PipelineErrorEvent` naming that step, counted `stt.transcriptions.failed` or `tts.syntheses.failed`, and dropped
  the rest of the turn. On a transcript no reply was generated, on a reply none was spoken, and on the synthesis's end
  the turn was left out of the conversation history and its synthesis was counted both completed and failed. The
  session ended only if the subscriber also threw on that `PipelineErrorEvent`. From 2.11.0 none of these appear for a
  subscriber's failure: a dashboard or alert on those two counters, on `PipelineErrorEvent` or on that log line sees
  fewer, and the turn finishes.

Code that ended a session by throwing from a subscriber has to end it another way. Cancel the token passed to
`HandleSessionAsync`, or let the conversation handler return. Read the counter, or the Warning where the publisher logs.
Why: one subscriber's bug should not silence the others, nor end a call or an activity that did nothing wrong. See the
[troubleshooting guide](docs/guides/troubleshooting.md#missing-events), items 14 and 15.

The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#an-activity-voice-pipeline-or-realtime-bridge-subscriber-that-throws-stops-nothing-else) has who is affected and what to write.

### Fixed: a logger that throws on an audio stream's observer report no longer stops the stream's notifications (#633)

When a `StateChanges` observer of an ARI audio stream threw, the stream reported it on one Error line. If the logger
threw on that line, its exception left the report. The observers after it then missed the state, and the party that
published it threw: the session's read loop as the stream connected or ended, or the stream's disposal. That exception
is now ignored, and the
notification goes on to the next observer. As with every other subscriber report since #620, an `OutOfMemoryException`
is not caught.

### Added: Live's conference table is named for what it tracks: `VerbaraServer.Conferences` and the `Conference*` types (#650)

The conference table tracks ConfBridge, from the `Confbridge*` events and, on each load, Asterisk's conference
listing, but was published under MeetMe names. `Verbara.Sdk.Live` adds `VerbaraServer.Conferences`
(`Verbara.Sdk.Live.Conferences.ConferenceManager`), `ConferenceRoom`, `ConferenceUser` and
`Verbara.Sdk.Live.ConferenceUserState` (`Joined`, `Left`). They are the same objects as the former names: the server
builds one manager, `Conferences` and `MeetMe` return it, every room and participant is one instance under both names,
and a handler subscribed under either name is raised once per event, in one subscription order, in its own fault guard.

The new rooms and participants are read-only to a consumer: `ConferenceRoom.Users` is an `IReadOnlyDictionary<string, ConferenceUser>`
view of the room's participants, and `ConferenceUser` has no public setter. `ConferenceRoom` and `ConferenceUser` have
no public constructor. `ConferenceManager` keeps its public constructor and its `OnUserJoined`, `OnUserLeft`,
`OnConferenceEnded` and `Clear`, for a table fed by hand. The events, the `[CONFERENCE]` log lines and the
`live.meetme.subscriber_faults` counter are unchanged.

### Changed: the MeetMe names of the conference table are deprecated (`VSDK0008`); they are removed in 2.12.0 (#650)

`VerbaraServer.MeetMe`, `MeetMeManager`, `MeetMeRoom`, `MeetMeUser` and `MeetMeUserState` are marked `[Obsolete]` with
`VSDK0008`, a warning that says what each was renamed to and links to the
[2.11.0 migration guide](docs/guides/migration-2.11.0.md#vsdk0008). They keep working, unchanged, as the same objects
as the new names, and a binary built against 2.10.x runs unchanged; a build with TreatWarningsAsErrors fails on the
warning until it moves or suppresses the id. `MeetMeUserState.Talking`, never assigned, leaves with them: whether a
participant is talking is `ConferenceUser.Talking`. The mutable `MeetMeRoom.Users` and the `MeetMeUser` setters have no
replacement: they changed the table outside the manager's synchronization.

### Changed: `CallFailedEvent`, never raised, is deprecated (`VSDK0009`); it is removed in 2.12.0 (#658)

The session manager raises every ending of a call as `CallEndedEvent`, a failed call included, with its hangup cause
in `Cause`; it has never raised `CallFailedEvent`, so a handler for it never ran. The record is marked `[Obsolete]`
with `VSDK0009`, a warning that says to read `CallEndedEvent` instead and links to the
[2.11.0 migration guide](docs/guides/migration-2.11.0.md#vsdk0009). It keeps its shape until 2.12.0 removes it, and a
binary built against 2.10.x runs unchanged; a build with TreatWarningsAsErrors fails on the warning until it moves to
`CallEndedEvent` or suppresses the id.

### Changed — BREAKING: a `QueueManager` or `MeetMeManager` subscriber that throws stops nothing else (#625)

`QueueManager` (`QueueUpdated`, `MemberAdded`, `MemberRemoved`, `MemberStatusChanged`, `MemberPaused`, `CallerJoined`,
`CallerLeft`) and `MeetMeManager` (`UserJoined`, `UserLeft`, `UserStateChanged`) now raise each event subscriber by
subscriber, as `ChannelManager` does: every subscriber receives the event in subscription order, whatever an earlier one
threw. The failure is counted on `live.queues.subscriber_faults` or `live.meetme.subscriber_faults` (meter
`Verbara.Sdk.Live`) and logged once at Warning, with the exception:
`[QUEUE] Subscriber failed: event=<Event> queue=<Queue> subject=<Subject>; …` or
`[CONFERENCE] Subscriber failed: event=<Event> room=<Room> channel=<Channel>; …`. The fault is counted before the line is
written, and a logger that throws on that line is ignored. Nothing is thrown from any call: the live AMI event that made
the change, `StartAsync`, a reconnect's reload and `ReconcileQueuesAsync` all finish their work. A subscriber stays
subscribed, and `OutOfMemoryException` is not caught. The SDK's own subscribers, including the session engine, are isolated
the same way. The last-resort Error line of the three managers' notification queues now reads
`[CHANNEL|QUEUE|CONFERENCE] Event notification failed outside its subscribers; nothing was thrown from the call`.
What breaks: up to 2.10.x, a throwing subscriber kept the later subscribers of that notification from running. The first
exception was also rethrown from the manager call that made the change, as the troubleshooting guide documented. A live
event's failure therefore surfaced as `[AMI_EVENT] Observer threw on <EventType>`, and a load or a reload failed with it.
Code that relied on that exception to stop a start or a reload has to make that decision itself: read the counter or the
Warning instead. Why: one subscriber's bug should not silence the others, and it should not fail a start or a reload that
did nothing wrong. See the
[troubleshooting guide](docs/guides/troubleshooting.md#what-a-live-event-handler-may-do).

The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#a-queuemanager-or-meetmemanager-subscriber-that-throws-stops-nothing-else) has who is affected and what to write.

### Changed — BREAKING: an ARI outbound observer that throws keeps its connection (#632)

`AriOutboundListener.OnConnectionAccepted` and `AriOutboundConnection.Events` now guard each subscription on its own,
as `IAriClient` does: an observer that throws from `OnNext`, `OnCompleted` or `OnError` loses only that call. The
connection it was told about stays open, tracked (`ActiveConnectionCount`, `GetByApplication`) and read; the later
observers are still told about the connection, the event or the end of the stream; an observer subscribed directly
stays subscribed; and an observer that throws on the listener's completion no longer keeps `DisposeAsync` from
finishing. The failure is counted on `ari.outbound.subscriber_faults` (meter `Verbara.Sdk.Ari`, tag `surface`:
`connection_accepted` or `events`) and logged once at Warning, with the exception:
`[AriOutbound] OnConnectionAccepted observer threw on <Notification>: remote=<RemoteEndpoint> app=<Application>; …` or
`[AriOutbound] Events observer threw on <EventType>: remote=<RemoteEndpoint> app=<Application>; …`. The fault is counted
before the line is written, and a logger that throws on that line is ignored. `OutOfMemoryException` is not caught, and
a subscription composed through an Rx operator (`Where`, `Select`, …) is ended by that operator on its first failure,
which is still counted and logged. No public symbol is added or removed.
What breaks: up to 2.10.x, an `OnConnectionAccepted` observer that threw closed the connection it was told about, kept
the later observers from it and was logged as `[AriOutbound] Connection error` at Error (the 2.6.1 entry "no longer
counts a connection an observer rejected" described that release); an `Events` observer that threw on an event ended
the read pump and closed the connection; and one that threw on a completion kept the later observers from it. Code that
threw from an observer to refuse a connection has to refuse it itself: call `DisconnectAsync` on the connection, or
restrict `AllowedApplications`. Why: one observer's bug should not cost a connection that did nothing wrong, nor
silence the other observers. See the
[troubleshooting guide](docs/guides/troubleshooting.md#missing-events).

The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#an-ari-outbound-observer-that-throws-keeps-its-connection) has who is affected and what to write.

### Changed — BREAKING: an `OnSessionStarted` subscriber that fails ends the AudioSocket call only when every subscriber did (#635)

The VoiceAi `AudioSocketServer` now raises `OnSessionStarted` subscriber by subscriber. It invokes every subscriber,
in subscription order, whatever an earlier one threw, and only then awaits all of their tasks together, so no
subscriber's start waits for another's completion. A subscriber that throws, or whose task faults, is counted on
`audiosocket.subscriber_faults` (meter `Verbara.Sdk.VoiceAi.AudioSocket`) and then logged once at Warning
with the exception, `[AudioSocket] An OnSessionStarted subscriber failed for channel <uuid>`, at the moment it fails,
not when the other subscribers finish. The count comes before the line, and a logger that throws on that line is
ignored. `OutOfMemoryException` is not caught. The connection is then closed only when **every** subscriber failed,
and it is closed with a hangup frame first (as the server's refusals and its stop already do), so on Asterisk 20 and
later the call goes on in the dialplan after `AudioSocket()`. When at least one subscriber completed, the connection
stays open for it.

What breaks, for a server with **two or more** subscribers (for example a session broker from `AddVoiceAiPipeline` or
`AddOpenAiRealtimeBridge` next to a handler of your own): up to 2.10.x only the last subscriber's task was awaited. A
synchronous throw skipped every later subscriber and closed the connection; an earlier subscriber's faulted task was
lost with no line and no count; and a failure of the last subscriber closed the connection even when another
subscriber was serving the call, so a side handler's bug cut the broker's live call. Now the later subscribers run, the
earlier fault is reported, and the call another subscriber completed on stays up. If your code threw from a subscriber
to end the call, call `session.HangupAsync()` and return instead.

For a server with **one** subscriber, its failure still closes the connection, now with a hangup frame before the
close, and it is reported as the Warning above plus the counter instead of `[AudioSocket] Error handling connection`
at Error (`HandleConnectionError`), which a subscriber's failure no longer produces. A subscriber that owns the call
and fails next to another that completes (a passive observer) leaves the connection open until the far end hangs up;
have the owner catch its failure and hang up. No public symbol is added or removed. Why: one subscriber's bug should
not take the call from another subscriber that is serving it, nor skip the subscribers after it, nor disappear without
a trace. The `OnSessionStarted` XML documentation now states this. See the
[troubleshooting guide](docs/guides/troubleshooting.md#sessionstartedsubscriberfailed-an-onsessionstarted-subscriber-failed).

The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#an-onsessionstarted-subscriber-that-fails-ends-the-audiosocket-call-only-when-every-subscriber-did) has who is affected and what to write.

### Changed — BREAKING: an `AgentManager` or `BridgeManager` subscriber that throws stops nothing else (#626)

`AgentManager` (`AgentLoggedIn`, `AgentLoggedOff`, `AgentStateChanged`, `AgentConnected`) and `BridgeManager`
(`BridgeCreated`, `BridgeDestroyed`, `ChannelEntered`, `ChannelLeft`, `TransferOccurred`) now raise each event subscriber
by subscriber, as `ChannelManager`, `QueueManager` and `MeetMeManager` do: every subscriber receives the event in
subscription order, whatever an earlier one threw. The failure is counted on `live.agents.subscriber_faults` or
`live.bridges.subscriber_faults` (meter `Verbara.Sdk.Live`) and logged once at Warning, with the exception:
`[AGENT] Subscriber failed: event=<Event> subject=<AgentId>; …` or
`[BRIDGE] Subscriber failed: event=<Event> bridge_id=<BridgeId> channel=<Channel>; …`. The fault is counted before the
line is written, and a logger that throws on that line is ignored. The events that follow in the same report are still
raised: a throwing `AgentStateChanged` subscriber no longer skips the `AgentConnected` after it, and a throwing
`ChannelEntered` subscriber no longer leaves the bridge's two channels unlinked. Nothing is thrown from any call: the live
AMI event that made the change, `StartAsync`, a reconnect's reload (its `AgentLoggedIn` announcements and its bridge
reconciliation) and `ReconcileQueuesAsync` all finish their work. A subscriber stays subscribed, and
`OutOfMemoryException` is not caught. The SDK's own subscribers, the session engine included, are isolated the same way.
What breaks: up to 2.10.x, a throwing subscriber kept the later subscribers and the events after it in the same report
from running, and its exception left the manager call: a live event's surfaced as `[AMI_EVENT] Observer threw on
<EventType>`, a load or a reload failed with it, and `ReconcileQueuesAsync` rethrew it after settling the other agents.
Code that relied on that exception has to make that decision itself: read the counter or the Warning instead. Why: one
subscriber's bug should not silence the others, skip the events after it, or fail a start or a reload that did nothing
wrong. See the [troubleshooting guide](docs/guides/troubleshooting.md#what-a-live-event-handler-may-do).

The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#an-agentmanager-or-bridgemanager-subscriber-that-throws-stops-nothing-else) has who is affected and what to write.

### Added: the cluster lock row says since when its owner holds the lock, in `acquired_at` (#647)

`Verbara.Sdk.Cluster.Postgres` adds the column `acquired_at TIMESTAMPTZ` to `cluster_distributed_lock`, through a new
migration V002 that `MigrationRunner.EnsureSchemaAsync` runs after V001. V001 is unchanged, byte for byte. The column
holds the server time at which the current `owner` took the lock:

- It measures how long the **owner name** (usually the machine or pod name) has held the lock, not the process. A
  renewal by the same owner before `expires_at` keeps the value, so a process that crashed and restarts under the same
  name before expiry inherits the dead process's time.
- Taking a free row, or winning an expired one, stamps `NOW()`.
- A row that existed before the upgrade, or that a node still on an earlier SDK wrote, reads `NULL`, which means
  unknown. No time is invented for it. A node on an earlier SDK that takes an expired row leaves the previous owner's
  value in place.

A reader that needs the tenure of what it is watching uses `max(acquired_at, the time it first saw this owner)` and
reads `NULL` as unknown. There is no new API: read the table. The package README describes this. `EnsureSchemaAsync` must still run as the role that owns the table,
as on 2.10.x, where V001's `COMMENT ON TABLE` already required it. Once the column exists, the migration issues no
`ALTER TABLE`, so a host's start takes no `ACCESS EXCLUSIVE` lock on the table and does not wait behind an open reader
of the table, or make lock renewals wait.

The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#the-cluster-lock-row-says-since-when-its-owner-holds-it) has who is affected and what to do.

### Fixed: hosts that create the cluster lock schema at the same time on a fresh database no longer fail (#647)

When several hosts called `MigrationRunner.EnsureSchemaAsync` at the same moment against a database with no
`cluster_distributed_lock` table yet, Postgres let them all into `CREATE TABLE IF NOT EXISTS`, and all but one failed
with `23505` on `pg_type_typname_nsp_index`. Measured on `postgres:18-alpine`: 349 and 350 of 400 statements failed with
eight hosts at once, and the new eight-host test failed 10 of 10 runs before the fix. Now the migrations run in one
transaction behind a transaction-scoped advisory lock with a constant key, so concurrent runs wait for each other, and
the eight-host test passes 10 of 10. The lock is released with its transaction, so it also holds when hosts
connect through PgBouncer in transaction mode (checked with PgBouncer 1.26.1; other poolers are untested). The cluster
lock is still a row with an expiry, not an advisory lock. The root
README no longer says it is "advisory-lock-backed" and gives the DI method its real name, `AddPostgresDistributedLock`.

### Changed: `Verbara.Sdk.Sessions.Redis` requires StackExchange.Redis 3.4.35 (#619)

`Verbara.Sdk.Sessions.Redis` now declares `StackExchange.Redis >= 3.4.35` instead of `>= 3.4.31`. A patch release of
the same library, with the same `Microsoft.Extensions.*` floors. The upstream change an application can see: on a
server that announces a `MOVING` handoff, new commands wait in the backlog while the in-flight ones drain, so the
connection is recycled within a round trip instead of at the end of the handoff window. No public API change.

### Fixed: a logger that throws while reporting a subscriber's failure no longer stops the dispatch (#620)

When a handler or observer failed, the SDK caught the failure and logged it, but the log call itself was not guarded.
If the application's logger threw on that line, its exception left the catch meant to contain the subscriber, with these
effects:

- **AMI:** the handlers and observers after the failing one did not receive the event, and the event pump stopped
  for good. A `StateChanged`, `Reconnected` or `Lost` handler's report faulted the notification queue. The warning for a
  handler stuck on a notification runs on a timer thread, and a throw there ended the process.
- **Live:** the `ConnectionLost` handlers after the failing one were skipped, and so were all of them when the logger
  threw on the loss line written before them. `VerbaraServerPool.AddServerAsync` and `RemoveServerAsync` threw the logger's
  exception to their caller. A queue, conference or channel notification whose report threw left the notifications
  queued after it unraised, so every later delivery waited out its turn behind them.
- **ARI:** the `WebSocketAudioSession.ControlMessages` reader stopped, and the subscriber fault was not counted.
- **VoiceAi AudioSocket:** the `OnHangup` handlers after the failing one were skipped.
- **Push:** the observers after the failing one missed the event, and the dispatch loop ended.

Now every one of these reports writes its line inside its own guard. The dispatch goes on, and where the site has a fault
counter (`ami.events.handler_faults`, `ami.events.observer_faults`, `audio.control_messages.subscriber_faults`), the
fault is counted before the line, so it is counted even when the line is lost. The line the logger throws on is
dropped, and nothing else records it. With `Microsoft.Extensions.Logging`, the other logging providers have already
written it by then. `OutOfMemoryException` is not caught.

### Changed: an `OutOfMemoryException` from a push observer now ends `RxPushEventBus`'s dispatch (#620)

The push bus caught every exception an observer threw, `OutOfMemoryException` included, and went on. It now lets
`OutOfMemoryException` through, as every other notification surface of the SDK already did: the dispatch loop ends and
completes its observers. Any other exception from an observer is still caught, logged and counted as a dropped
delivery.

### Added: `RedisSessionStoreOptions.ActiveRecordTtl` lets the Redis session store retire the calls of a process that is gone (#655)

Until now a shared Redis session store kept the active record of a call whose process crashed or restarted active
forever: `GetActiveAsync` kept listing it, and the live entry of its `linkedid` index kept that small hash without an
expiry. `RedisSessionStoreOptions.ActiveRecordTtl` (`TimeSpan?`, off by default, from 30 seconds to 24 hours, both
included; five minutes is a reasonable value) makes an active record last only while a live process vouches for it.
`UseRedis` fails the store's resolution with an `OptionsValidationException` outside that range. The
[session store guide](docs/guides/session-store-backends.md#records-of-a-process-that-is-gone-activerecordttl) has the
details and the limits.

- **Under the SDK's sessions host.** Every sessions registration adds one internal hosted service. With the option set
  it arms the store before any hosted service starts and, every third of the value, hands the store the calls the
  session manager holds. A store built and used without that host ignores the option.
- **What expires.** A live record and its `linkedid` index key carry an expiry that the host renews with two expiry
  commands per held call; a record nobody renews expires and no lookup returns it. Its `linkedid` index entry is not
  removed on its own: the index key leaves no later than the longer of the value and `CompletedRetention` after the
  last save, refresh or ending under that `linkedid`. The active set is cleaned of members whose record expired, and
  live records written before the option get an expiry.
- **Set it on every process that shares the store, in the same deploy.** A process without it does not refresh its
  records, and a quiet call of that process can lose its record until its next save.

With the option unset, the store sends exactly the commands it sent before. Every sessions host now lists one more
internal hosted service, `SessionStoreMaintenanceService`, which stays idle unless the store asks for it.

### Changed — BREAKING: a session store's `linkedid` lookup that names no server answers only when one server holds the id (#642)

`ISessionStore.GetByLinkedIdAsync(linkedId, ct)` returns `null` when two or more servers have a session stored under
that `linkedid`, in the default, Redis and Postgres stores, where it returned one of them: the last saved in Redis,
the newest row in Postgres, whichever it enumerated first in the default store. With one server and one session under
the id nothing changes. When one server holds two sessions under the id, the default store now answers with the
newest (by `CreatedAt`) where it returned whichever it enumerated first; Postgres already answered with the newest, and
Redis answers with the last saved. It is the same rule the session manager's unscoped lookups follow since 2.10.0;
name the server with the new scoped lookup (below). A session counts while the store keeps it — in Postgres until its
row is deleted, so a `linkedid` two servers ever used stays ambiguous there for as long as both rows are kept.

**The Redis index the README documents changes key and type:** `{prefix}idx:linked:{linkedId}` (a string) becomes
`{prefix}idx:linked-by-server:{linkedId}` (a hash, one field per server id, value `<expiryUnixMs>|<sessionId>`). There
is no migration: the store still reads the old string, so sessions written by 2.10.x stay findable, and never writes
it again. Tools of your own that read `idx:linked:` must read the hash. **Redis 5.0 or later is required, and the
connection's user must be allowed to run scripts** (`EVALSHA`/`EVAL` and `SCRIPT LOAD`, ACL category `@scripting`,
plus the commands the scripts call): a live save writes its index entry with plain commands, but ending or deleting a
session runs a single-key Lua script, so a deployment or proxy that refuses scripting is not supported. A lookup only
reads and removes no index entry. Every script names one key, so none is refused with `CROSSSLOT` on Redis Cluster.
**Measured cost:** a live save writes two index commands (`HSET` + `PERSIST`) where it wrote one `SET` —
`SaveBatchAsync` of 100 live sessions ×1.22 the time of 2.10.x (allocation 258 → 292 KB), a single `SaveAsync`
×1.05, `GetByLinkedIdAsync` ×1.01; ending or deleting a session runs one script per session (a batch of ended
sessions was not timed). During a rolling upgrade a 2.10.x node does not find by `linkedid` a session a 2.11.0 node
created. The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#a-session-stores-linkedid-lookup-with-several-servers) has who is affected and what to write.

### Added: a session store lookup by `linkedid` that names the server (#642)

`GetByLinkedIdAsync(serverId, linkedId, ct)` on `ISessionStore` (a default interface member) and `SessionStoreBase`
(`virtual`), overridden by `RedisSessionStore` and `PostgresSessionStore` and by the default store, returns the named
server's session whatever another server holds under the same id. A store of your own compiles unchanged: its default
keeps the unscoped answer only when it belongs to the named server, so it can return `null` for an id two servers hold
until you override it.

### Fixed: in Redis, ending or deleting one server's session no longer hides another server's session with the same `linkedid` (#642)

The Redis store kept one index entry per `linkedid` that the last writer overwrote: when two servers reported the same
`linkedid`, the first server's terminal save gave the shared entry its retention, and its delete removed the entry, so
the other server's live session was no longer found by `linkedid`. Each server's entry is now written, removed (only
while it still names the deleted session) and expired on its own, and the index key expires only when every server's
session under it has ended. The store does not order two concurrent saves of the same session: save a session from one
place at a time, as the session manager does.

### Fixed: a decorated session manager keeps its attach, its persistence token, its sweep and its queue counters (#628)

The hosting services that act on the session manager tested the resolved `ICallSessionManager` for the concrete
`CallSessionManager` and skipped anything else. A host that registered its own manager over the SDK's engine — a
logging or metrics decorator, the shape the Sessions README already supported — therefore lost five things an
undecorated host has:

- **The attach.** `AddVerbaraSessions` never attached the DI server, so the decorated host opened no session at all.
- **The persistence token.** The engine saved under a token the host's stop never cancelled, so a stop that was no
  longer graceful did not cut an in-flight save short and the teardown did not end it.
- **The reconciliation sweep.** The single-server and pool sweeps took the custom-manager path, so a young call
  reconstructed on an incomplete table got no `Status` and was never ended with cause `reload`.
- **The queue counters.** `IQueueSessionTracker` read Asterisk's leave, abandon report and timeout only off the
  resolved manager, so behind a decorator it counted from the domain events alone: a caller that left a queue by key
  was counted abandoned, a `Queue()` timeout was never counted in `CallsTimedOut`, and every caller kept counting in
  `CallsWaiting` until it hung up or was connected instead of at its leave.
- **The teardown.** A decorator that forwarded its disposal to an engine the container also disposed made
  `CallSessionManager.DisposeAsync` run twice, and the second run threw `ObjectDisposedException`.

Now the single-server attach and detach go through the registered `ICallSessionManager`, whatever its type. The token
and both sweeps go to the engine the SDK finds behind it: the resolved interface when it is a `CallSessionManager`,
else a `CallSessionManager` the host registered as itself. The queue tracker takes its domain events from the
resolved manager and its visit signals from that engine, on the single-server and the multi-server registrations. The
SDK never builds an engine of its own to reach.
`CallSessionManager.DisposeAsync` returns at once on a second call. The Sessions README has a recipe: register the
engine as `CallSessionManager` and your wrapper as `ICallSessionManager` over that registered instance. No public API
changes.

**Behaviour change:** an undecorated host sees no difference. For other hosts:

- The single-server registrations now call `AttachToServer` and `DetachFromServer` on any registered manager, a test
  substitute included, so a manager whose `AttachToServer` throws now fails the host's start.
- A decorated host that also attaches the DI server by hand under another id now gets two sessions and two saves per
  call. Remove the hand attach.
- A hand attach of another server under `default` now throws `InvalidOperationException` at start.
- A host whose token reaches no engine logs one Warning at start: EventId 1 in the
  `Verbara.Sdk.Hosting.SessionPersistenceTokenService` category, naming the manager's type. This happens when the
  wrapper builds its engine with `new` or `ActivatorUtilities`, or when the manager wraps no engine.
- Behind a decorator over a registered engine, the sweep now sends `Status` and ends calls, and the queue counters now
  count key exits, timeouts and the end of the wait, as they do for an undecorated host. `CallsAbandoned` drops by the
  key exits and `CallsTimedOut` rises from 0.
- A host that registers a `CallSessionManager` as itself beside a manager of its own that does not wrap it now hands
  the token and the sweep to that idle instance. Do not register an engine you never attach.

To roll back, revert the package. A decorated single-server host then opens no session until it attaches the server by
hand, its saves again run under a token that cannot be cancelled, and its queue counters again count key exits as
abandoned and no timeouts.

The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#a-host-that-attaches-the-server-by-hand-or-decorates-the-session-manager) has who is affected and what to do.

### Fixed: the single-server stop detaches only the attachment its own start installed (#629)

`AddVerbaraSessions` and `AddVerbaraSessionsBuilder` attach the DI server under `default` at start, and called
`DetachFromServer("default")` at stop without checking who had installed that attachment. Three kinds of undecorated
host lost an attachment the SDK never made (a released SDK neither attached nor detached a manager that is not its
engine):

- **A host that attached the DI server under `default` before the start.** The start's attach added
  nothing to the engine, and the stop then released the host's attachment: after the stop no new channel opened a
  session, and the call in flight stayed `Created` when it hung up.
- **A host whose start's attach threw** because its code had attached another server under `default`. The stop
  released that other server's attachment.
- **A host whose start failed before the SDK's attach ran** because an earlier hosted service threw. The stop released
  the host's own attachment.

Now the stop detaches only an attachment its start installed. The attachment is the host's when the SDK engine the host
reaches already held `default` for the DI server before the start, and the start's own attach call reached that engine
within the call, directly or through a decorator that forwards it; another attach landing on the engine meanwhile does
not count. A start whose attach threw or never ran detaches nothing. The start still calls
`AttachToServer` on the registered `ICallSessionManager` every time, so a decorator still sees one attach per start. No
public API changes.

**Behaviour change:** nothing changes for a host that attaches nothing by hand. For other hosts:

- On an undecorated host, a `default` attachment of the DI server made before the start now survives the stop. New
  channels keep opening sessions, and calls in flight keep ending, until the host detaches it. Saves started after the
  stop still run under the token the host's stop cancels. A decorated host already kept such an attachment in released
  versions, where the SDK neither attached nor detached a manager that is not its engine; it still keeps it, and its
  decorator sees the SDK's attach (decorated-manager entry) and no detach.
- A start whose attach threw or never ran now leaves every attachment in place at stop.
- A `default` attachment made after the start still belongs to the SDK, and the stop still releases it. Attach again
  after the stop if you need it.
- A host's own `ICallSessionManager` received neither an attach nor a detach from the SDK in released versions. It is
  now attached at start (decorated-manager entry) and detached at stop, also beside an SDK engine the host attached by
  hand, which stays attached.
- A decorator that does not forward `AttachToServer` to the engine it wraps within the call (it does not forward it,
  forwards it later, or forwards it from a thread that was already running) is treated as a manager of the host's own:
  it is attached at start and detached at stop, so a `default` attached through it before the start is released at
  the stop. In released versions the SDK did not touch it.

To roll back, revert the package. An undecorated host that attached `default` by hand before the start then loses that
attachment at the SDK's stop again.

The [2.11.0 migration guide](docs/guides/migration-2.11.0.md#a-host-that-attaches-the-server-by-hand-or-decorates-the-session-manager) has who is affected and what to do.

### Fixed: a multi-server sessions host ends its session saves with the stop phase (#623)

`AddVerbaraSessionsMultiServer` and `AddVerbaraSessionsMultiServerBuilder` never handed the session manager a
persistence token, so on a pool host every session save ran under a token nothing could cancel. When a stop was no
longer graceful, it did not cut an in-flight save short. The host's teardown did not end that save either. Every
sessions registration now has one internal hosted service that owns that token, single-server and multi-server alike.
A host that calls more than one registration still has exactly one owner. The token is handed before any hosted
service starts. The host's stop token is wired on only after every hosted service's `StopAsync` has returned, so a
pool host that detaches its servers in its own stop finishes the detach before any save is cancelled. The token is
cancelled before it is released at teardown, so a save that outlived the stop ends there.

A graceful stop still cancels nothing. On a single-server host, the cut-short of a non-graceful stop now runs after
every hosted service's stop has returned rather than inside the SDK's own stop. Every sessions host has one more
internal hosted service. No public API changes.

To roll back, revert the package. A pool host then saves under a token that cannot be cancelled again.

### Changed: release hygiene asks about a release that has waited, and fails only near the release-body cap (#664)

`scripts/ci/check-publish-liveness.sh` no longer fails when shipped content has waited past its budget (`STALE_DAYS`,
still 14 days by default). The run stays green and carries a `Release cadence` notice: how many shipped paths are
waiting, for how many days since the last tag, and whether to cut a release. A date is an estimate, not a deadline;
when to cut is the maintainer's call. An `[Unreleased]` section past 90% of the release-body cap still fails, because
past the cap GitHub refuses the release itself. A version staged but never tagged still fails too. No package changes.

### Changed: a release whose notes exceed GitHub's limit publishes a shortened description instead of failing (#666)

GitHub caps a release description at 125,000 characters. A release whose CHANGELOG section did not fit used to stop
before anything was published. It now publishes, and its release page carries a shortened description: a link to the
full notes in `CHANGELOG.md` at the tag, every BREAKING entry in full, and the heading of every other entry. If even
that does not fit, the page lists only the headings. A release whose notes fit gets the same description as before,
byte for byte. The packages are unaffected.

### Changed: release hygiene reports a staged release and a large changelog as notices (#667)

`scripts/ci/check-publish-liveness.sh` no longer fails when a version is staged in `Directory.Build.props` but its tag
is not pushed yet, or when the `[Unreleased]` CHANGELOG section passes 90% of GitHub's release-body cap. Both print a
notice (`Release staged`, `Release notes size`) and the run stays green. The first went red on every release cut and
stayed red through the testing between the version bump and the tag; the second no longer guards a blocker, because a
release whose notes do not fit now publishes a shortened description. The check fails only when it cannot tell: no
`<PackageVersion>`, no git repository, a shallow clone, or no `v*` tags. No package changes.

### Changed: build, CI and test fixes that leave the packages as they were (#589, #590, #612, #665, #670)

None of these changes what a package does; they are listed so the release cites every change it shipped.

- The docs-only fast path's drift guard reads the real list of documentation snippet sources (#589).
- The weekly performance gate fails when a benchmark with no band measured nothing, instead of reading it as a
  pass (#590).
- The AMI writer and its tests build clean under the .NET 11 SDK's new analyzers (#612).
- The publish liveness check no longer fails when a long list of paths closes its pipe early (#665).
- A threaded time provider in the tests checks a nested hold once instead of twice (#670).

## [2.10.1] - 2026-11-16

### Fixed: `CompositeAudioServer.OnStreamConnected` announces each stream as the server that accepted it does (#584)

`AddVerbara` always registers `CompositeAudioServer`, and its `OnStreamConnected` merged the servers' announcements
through one lock and one safe-observer wrapper per subscription. That broke two promises `IAudioServer` makes:

- **An observer that blocked held back every other connection.** While it worked on one stream, a stream accepted on
  any other connection, on the same server or the other one, was registered, counted and carried audio, but was not
  announced to subscribers after it until the blocked call returned. A stream whose far end hung up meanwhile stayed
  registered, counted in `ActiveStreamCount` and holding its place under `MaxConcurrentStreams`, so at that limit new
  connections were refused until the blocked observer returned.
- **An observer that threw was unsubscribed for good.** It received no later stream from any server, where an
  observer subscribed to one server directly stays subscribed.

Now each subscription is made on every server's own announcement, and each stream reaches the observer from the handler
of the connection that carries it. An observer that blocks holds only its own connection, and one that throws loses
that connection and stays subscribed.

**Behaviour change:** a handler subscribed through `AddVerbara` may now be invoked concurrently for different
connections, as it already could be when subscribed to one server directly. An observer that keeps shared state must
make it thread-safe. Completion, the first error and an empty composite keep their meaning; a server that cannot be
subscribed to (one already disposed) fails the subscription with its error, as before.

### Fixed: a snoop channel is no longer treated as a call leg (#582)

`CallSessionManager` treated a snoop channel (`Snoop/<target uniqueid>-<n>`, the channel Asterisk creates for an ARI
snoop or `app_snoop` tap) as a call leg. A snoop carries a linkedid of its own, so each one opened a call session of its
own, both from a live `Newchannel` and from the reload snapshot after a reconnect, and its hangup was decided against
any live call whose linkedid it carried. A call reconstructed after a reload could also take in a held snoop as a
participant, and `AdmitExistingCalls` opened a call for each snoop the server held, or joined it to the call whose
linkedid it carried; such a call then ended only at the snoop's hangup, after its real legs had gone. Now a `Snoop/`
channel opens no call and joins none on any of these routes, its hangup decides no call by linkedid, and a snoop still
held does not keep the call it taps open: the call ends when its last real leg hangs up. Every other channel is handled
as before.

**Note:** the `sessions.created`, `sessions.active`, `sessions.completed` and `sessions.failed` meters, and
`ICallSessionManager.Events`, no longer count snoop channels, so a host that snoops calls reads lower figures after
upgrading. Sessions a store already holds for snoop channels from earlier versions are not removed; one a host restores
with `RegisterReconstructedSession` still ends when its snoop hangs up, and a restored call stored with a joined snoop
among its legs still ends at its last participant, snoop or leg.

## [2.10.0] - 2026-11-16

### Fixed: a write to a WebSocket audio stream that has ended throws `ObjectDisposedException` (#576)

A write or chan_websocket command on a WebSocket audio stream that had already ended could throw
`WebSocketException` (`InvalidState`) or `ObjectDisposedException`, depending on how far the ending had got, and a write
that Asterisk's hangup cut short in a burst of audio threw `WebSocketException` (`ConnectionClosedPrematurely`) on an
ending the stream itself reported as orderly. Now:

- A write or command that finds the stream ended or disposed throws `ObjectDisposedException`, decided under the send
  lock. In 2.9.0 a write right after the peer's close, while the close was still unanswered, was sent and lost; it now
  throws `ObjectDisposedException` too.
- A write whose send fails takes the type of the ending the stream declares: after the peer's close,
  `ObjectDisposedException` with the transport's failure as `InnerException`; after a failed connection, the
  transport's own type. Such a write waits at most 50 ms per stream, counted from its first failed send, for the stream
  to read how it ended.
- A caller that cancels that wait gets `OperationCanceledException` with the transport's failure inside.
- A write waiting behind a blocked write when the stream is disposed throws `ObjectDisposedException`; it used to never
  complete. The exception names the stream, not an internal semaphore.

Measured against Asterisk 22, 23 and 24 with a writer that floods audio while the call hangs up: `ObjectDisposedException`
60 of 60. Before this fix the same writer got `WebSocketException` in 16 of 20 takes on Asterisk 24, and 2.9.0 in 0 of
20. AudioSocket streams are
unchanged. See the [migration guide](docs/guides/migration-2.10.0.md).

### Added: refresh the queues without reconnecting, and find a queue an event names (#569)

Asterisk sends no event when it creates a queue after Live's load (a `queue reload` that adds one, or a realtime
insert), so such a queue, its members and its waiting callers were held only after the next reconnect. Two ways now
find it.

**`VerbaraServer.ReconcileQueuesAsync()`** asks Asterisk for its queue snapshot (`QueueStatus`) and reconciles the queue
table against it: the queue part of a state load and nothing else, with no `Status`, `BridgeList`,
`ConfbridgeListRooms` or `Agents` and no reconnect. A caller already held and still listed keeps its entry, its
`JoinedAt` and its one counted join. One the completed snapshot no longer lists leaves as after a reload (counted left,
no wait sample, `LeaveNotObserved`). A refused, cancelled or cut-short read removes nothing. A read cancelled before its
snapshot was applied throws `OperationCanceledException`, a lost session throws `AmiNotConnectedException`, and a token
cancelled once the snapshot was applied changes nothing.

**Live asks on its own**, over the SDK's own `AmiConnection`. A queue event (a caller's join, leave or abandonment, or a
member's addition, removal, pause or device state) that names a queue Live holds no listing of sends `QueueStatus` for
that queue alone, outside the event's handler. That listing only admits the queue's parameters, members and waiting
callers: it removes nothing, and a caller whose join asked for it is held and counted once.

- It is asked only after the AMI session's listing of every queue (the start's load, a reconnect's reload or the
  refresh) has ended, however it ended, and never while one is being read. A start or reconnect whose listing was
  applied in full therefore sends no extra `QueueStatus` for the queues it listed.
- One request per queue is in flight on an AMI session. It is asked again after a request that did not complete or was
  refused (Asterisk refuses `QueueStatus` only while `app_queue` is not loaded), and again once the queue has left the
  table, for example after `Queues.RemoveQueue` or `Queues.Clear`. It is not asked again after a request that listed no
  row of the queue, until a new session or a refresh.
- A queue no event names is found only by the explicit refresh: nothing polls.

Both settle the state of an agent whose `Agent/<id>` membership they add, remove or change, as a live member event
does: one `AgentStateChanged` when the state changes, an agent on a call left alone, and no `Agents` listing. This
holds also when a queue-table handler throws. `AgentStateChanged` can therefore be raised from inside
`ReconcileQueuesAsync` or from the discovery's own task. See
[the Live README](src/Verbara.Sdk.Live/README.md#refreshing-the-queues).

### Changed: the `VSDK0002`, `VSDK0003`, `VSDK0004` and `VSDK0006` warnings link to their migration-guide section (#560)

The 14 members marked obsolete under these ids carry a documentation link: the warning a consumer's build reports,
and the rule's help link in a SARIF log, open that id's heading in the
[2.10.0 migration guide](docs/guides/migration-2.10.0.md#vsdk0002) instead of the compiler's generic `CS0618` page. No
message, id, signature or removal release changes: the members still leave in 2.11.0.

### Changed — BREAKING: a half-open circuit admits one probe (#568)

Once a circuit's open window has elapsed, `CircuitBreakerState.ShouldAllow` admits one call as the probe and rejects every
other until that probe's result is recorded, or until a further open window has passed since it was admitted. It used to
reset the circuit and admit every call. The probe is admitted at the clock reading `ShouldAllow` takes once the call holds
the probe's slot, so a call admitted as the probe reads the injected `TimeProvider` twice. A failed probe re-opens the circuit
at once, whatever the threshold, for a full window from the latest such failure, and counts on `circuit.opened`; a successful
probe closes it and now counts on `circuit.closed`. A failure recorded before the probe is admitted moves nothing. This
applies to `ResiliencePolicy.ExecuteAsync`, to webhook delivery (a rejected delivery is skipped,
`asterisk.push.webhooks.circuit.skipped`) and to direct callers of `ShouldAllow`. What breaks: during an outage a key sees
one attempt per window and `CircuitBreakerOpenException` for the rest; a policy with retries ends a failed probe's retries
with `CircuitBreakerOpenException` instead of the probe's exception (a retry whose backoff outlasts the window is admitted as
the next probe); the `circuit.closed` rate rises to one per recovery; `circuit.state` reads `1` for the whole probe, so `1` no
longer implies the next call is admitted, and a failed probe reads `2` for a full window whatever the threshold; a direct
caller of `ShouldAllow` that does not record the admitted call's result holds the circuit shut for up to one more window.
Why: the package documented the closed → open → half-open → closed cycle, and admitting the whole backlog to a dependency
that is still down is what a breaker exists to prevent. `CircuitBreakerState.RecordFailureReportingTrip` is new: it records
a failure and returns `true` to the one call that opened the circuit. See the
[migration guide](docs/guides/migration-2.10.0.md#a-half-open-circuit-admits-one-probe).

### Fixed: a webhook circuit opening is counted and logged once (#568)

`asterisk.push.webhooks.circuit.opened` was decided by reading `IsOpen` before and after each failure, so deliveries to one
URL failing together could count one opening several times, or not at all, and repeat or miss its Warning. Webhook delivery
now counts and logs on `CircuitBreakerState.RecordFailureReportingTrip`, once per opening, and a failed probe counts as an
opening.

### Fixed: an out-of-memory no longer leaves a client, a reload or a session ending unreported (#554)

`AriClient`: an out-of-memory in the events loop, while receiving or in a reconnect attempt, ends the client
`Faulted` with one `Error` line (`[ARI] Out of memory in the events loop…`) and releases its socket. A reconnect attempt
that runs out of memory is no longer retried: connect again. Before, the client could stay `Connected` with no events
loop, or `Reconnecting` for good, and a later `DisposeAsync` threw that exception and left its clean-up half done. An
ARI event frame that cannot be read is skipped with its warning whatever exception it fails with. `VerbaraServer`: an
out-of-memory in the reload after a reconnect is logged as a failed reload and no longer ends the process.
AudioSocket: an out-of-memory in a session's read loop is logged once at `Error`. `NatsBridge`: an out-of-memory raised
while releasing the subscriber or the publisher now surfaces from `StopAsync` and `Dispose`, after both are released.

### Added: every session notification says whether its server's events may have been lost before it (#553)

Every session notification (`SessionDomainEvent`, and each change on `IAgentSessionTracker.StateChanges`) carries
`Epoch`, a `SessionEventEpoch?`: the identity of the AMI connection it came from, that connection's session ordinal,
how many events that session had dropped before the point the notification reflects, and the attachment of the server
it was raised under. `SessionEventEpoch.LossBetween(earlier, later)` compares two marks of the same server and answers
`NoneKnown` when they are equal, `Possible` when a reconnect, a dropped event or a detach lies between them, and
`Unknown` when either is `null`. Compare each notification of a call with the previous one of the same call to tell
whether its stored history is complete. `SessionEventLoss` is `Unknown = 0`, `NoneKnown = 1`, `Possible = 2`, so a
verdict nobody computed never reads as complete; the values have no order. The mark is a position in the server's
event stream, not a time, and is compared for equality only. See the
[migration guide](docs/guides/migration-2.10.0.md#knowing-whether-a-calls-events-are-complete).

### Changed: record equality and `ToString` of session notifications include `Epoch` (#553)

Two session notifications that were equal in 2.9.0 differ when their `Epoch` differs, and their `ToString` prints it.
A consumer that deduplicates notifications by record equality, or keys them by `ToString`, compares
`notification with { Epoch = null }` instead. The notifications of a custom `ICallSessionManager` carry `null`
unless it sets `Epoch`, so a consumer reads `Unknown` for them.

### Fixed: a waiting caller that leaves a queue with no leave event leaves Live's queue table at its hangup (#567)

A waiting caller that leaves a queue without a `QueueCallerLeave` (relieved by an attended transfer or an `INVITE`
with `Replaces`, or taken out by `Action: Bridge`) now leaves Live's queue table when Asterisk reports its `Hangup`,
instead of staying counted as waiting until the next reload. `CallerLeft` is raised for it with
`LeaveNotObserved == true`; no wait sample is recorded and `CallerLeaveReported` is not raised. A queue leave Asterisk
sent after the caller's `Hangup` would now read as not observed: none of 640 did on Asterisk 20.20.1, 22.11.0, 23.5.0
and 24.0.0-rc2, not measured under load. A conference participant's `Hangup` still removes nothing.
`AsteriskQueue.Entries` is read-only by contract: Live keeps an index of the callers it holds next to it, so a caller
removed there directly costs each later hangup of its `Uniqueid` one look through every queue and keeps its key until
`QueueManager.Clear`, and a caller added there directly is not removed by its hangup.

### Changed: a queue join no longer copies its queue, and a hangup no queue holds looks through none (#567)

A caller joining a queue no longer copies that queue's entries to look for itself: with 1,000 callers waiting a join
allocates 208 B instead of 2,248 B and takes about 0.19 µs instead of about 4.6 µs. A hangup of a call no queue holds
no longer looks through the queues: 0 B and about 6 ns at 200 queues.

### Fixed: a queue report nobody is subscribed to allocates nothing (#555)

`QueueManager`: a queue params report, a member added or a caller's join on a queue the table already holds no longer
allocates a capturing factory (88 B per params report, 96 B per member added or caller joined). A report no handler is
subscribed to allocates nothing beyond the member or entry it stores, and a caller's join and leave costs 168 B with no
subscriber and 520 B with one, down from 264 B and 616 B.

### Added: an AMI action the SDK does not type is sent by name with `RawAction` (#561)

`new RawAction("DAHDIDNDon").Add("DAHDIChannel", "1")` is sent through any `IAmiConnection` send method as
`Action: DAHDIDNDon`, its `ActionID` and its fields in the order they were added, repeated keys kept. The name must be
ASCII letters and digits; a key ASCII letters, digits, `-`, `_`, `(` or `)`, and not `Action` or `ActionID`; a value
holds no CR or LF. Each is checked where the action is built and throws `ArgumentException`, which never echoes the
value. The response is read as the typed action of the same name would be, or as a base `ManagerResponse` with
`RawFields`. This makes the 2.9.0 `Zap*` migration instruction ("send the DAHDI… action") one you can follow.

### Changed — BREAKING: an action the SDK cannot write is refused instead of being sent under its class name (#561)

A `ManagerAction` subclass of your own used to be written as its class name without `Action`, with none of its
properties or extra fields. It now throws `ArgumentException` naming its type and `RawAction`, before any byte is
written; the connection stays usable. No signature changed, but code that ran in 2.9.0 throws in 2.10.0. Migration:
replace `new MyAction { Foo = "x" }` with `new RawAction("<ActionName>").Add("Foo", "x")`. See
[the migration guide](docs/guides/migration-2.10.0.md#an-action-the-sdk-does-not-type-is-sent-with-rawaction).

### Changed — BREAKING: the types of dead Asterisk modules deprecated with `VSDK0005` in 2.9.0 are removed (#558)

The 49 types and one member that 2.9.0 marked `[Obsolete]` with `VSDK0005` are removed, as that release
announced. From `Verbara.Sdk.Ami`: the 28 actions and 3 responses of chan_sip, res_monitor, app_meetme, Skype for
Asterisk, the Zaptel names, chan_agent and app_setcdruserfield; `MeetMeEventBase` and `MeetmeCompatibility`;
`ChannelReloadEvent` (chan_sip), `AgentCallbackLoginEvent` and `AgentCallbackLogoffEvent` (chan_agent); and the
event types whose wire names Asterisk 10 or 12 renamed or removed (`QueueMemberPausedEvent`, `MusicOnHoldEvent`,
`FaxReceivedEvent`, `DtmfEvent`, `TransferEvent`, `ChannelUpdateEvent`, `JabberEventEvent`, `AgiExecEvent`,
`AsyncAgiEvent`, `SendFaxStatusEvent`, `BridgeExecEvent`, `ModuleLoadReportEvent`). From `Verbara.Sdk.Agi`:
`MeetmeCommand`. From `Verbara.Sdk.Activities`: `MeetmeActivity.UseConfBridge`; the activity now always runs
ConfBridge. No pinned image of a supported Asterisk registers the removed actions or sends the removed events. An
event whose type was removed still reaches every subscriber, as a base `ManagerEvent` with its name in `EventType` and every header in
`RawFields`; `AsyncAGI` is no longer a `ResponseEvent`. `VerbaraServer` no longer reads `QueueMemberPaused`, which
only Asterisk 11 and earlier send; `QueueMemberPause` is unchanged. Recompile against 2.10.0, and move every
`Verbara.Sdk.*` package to 2.10.0 together: a 2.9.0 package next to a 2.10.0 `Verbara.Sdk.Ami` fails to load the
removed types. The `VSDK0005` warning's link still opens the replacement for each symbol; the migration guide has
the rest ([The types deprecated with `VSDK0005` are removed](docs/guides/migration-2.10.0.md#the-types-deprecated-with-vsdk0005-are-removed)).

### Changed — BREAKING: seven AMI types whose wire name no Asterisk knows are deprecated with `VSDK0007` (#563)

`DbPrefixGetAction` and `ExecAction` name actions no Asterisk registers (`DBPrefixGet`, `exec`): use
`DbGetTreeAction`, and `CommandAction` or `RawAction`. `JitterBufStatsEvent`, `MasqueradeEvent`, `PriEventEvent`,
`RtpReceiverStatEvent` and `RtpSenderStatEvent` name events no supported Asterisk emits, read in the whole upstream
source of 22.12.0, 23.6.0 and 24.0.0. Each warning names its replacement where one exists, links to its heading in
the migration guide and says the type is removed in 2.11.0. A warning, not an error: a build with
TreatWarningsAsErrors that names one of them fails until it moves or suppresses `VSDK0007`. Nothing changes at run
time ([guide](docs/guides/migration-2.10.0.md#vsdk0007)).

### Changed: `VSDK0002`, `VSDK0003`, `VSDK0004` and `VSDK0006` name their removal release, 2.11.0 (#558)

The warning message of the six `StatusEvent` members (`VSDK0002`), `AudioStreamMetrics.BufferUnderruns`
(`VSDK0003`), `SendXonAsync`, `SendXoffAsync`, `ChanWebSocketHangup`, `ChanWebSocketMediaBuffering` and
`ChanWebSocketDtmf.DurationMs` (`VSDK0004`), and `SessionMetrics.SessionsTimedOut` and `SessionsOrphaned`
(`VSDK0006`) now ends "Removed in Verbara.Sdk 2.11.0." Nothing is removed in 2.10.0, and nothing else changes: the
ids, the replacements the messages name, and the published instruments are as in 2.9.0. In 2.11.0 the three
`VSDK0003`/`VSDK0006` fields leave, and with them their instruments leave the meter. `audio.buffer.underruns` never
recorded a measurement; the SDK has recorded nothing on `sessions.timed_out` or `sessions.orphaned` since 2.7.0
(through 2.6.x the reconciliation sweep added to both, so a stored series keeps that history)
([guide](docs/guides/migration-2.10.0.md#vsdk0002-vsdk0003-vsdk0004-and-vsdk0006-name-their-removal-release)).

### Changed — BREAKING: `AriRtpStats` reads a real `rtp_statistics` reply (#566)

`Channels.GetRtpStatisticsAsync` threw `JsonException` on every reply a real Asterisk sends. `AriRtpStats.Rtt`,
`LocalMaxrxploss` and `LocalMinrxploss` are now `double?` (Asterisk writes them as reals; `Rtt` is in seconds), and
`LocalSsrc` and `RemoteSsrc` are `uint?` (a far end may pick an SSRC from 2^31 up). Code that reads these members into
an `int` no longer compiles; code that reads `Rtt` into `var` or a `double` compiles and gets seconds. See the
[migration guide](docs/guides/migration-2.10.0.md#arirtpstats-reads-a-real-reply-and-a-channel-state-never-drops-an-event).

### Added: the 26 RTP statistics Asterisk sends and `AriRtpStats` lacked (#566)

`Txoctetcount` and `Rxoctetcount` (`uint?`), the `Remote*jitter` and `Remote*rxploss` figures,
`LocalNormdevrxploss`, `LocalStdevrxploss`, `Maxrtt`, `Minrtt`, `Normdevrtt`, `Stdevrtt`, and the media experience
scores `Txmes`, `Rxmes`, `Remote*mes` and `Local*mes` (`double?`).

### Added: `AriChannelStateConverter` (#566)

The reader and writer of `AriChannelState`, public in `Verbara.Sdk` and declared on the enum with `[JsonConverter]`, so
the SDK's serializer and a consumer's own source-generated context or `JsonSerializerOptions` read Asterisk's state
spellings and write them, as a property and as a dictionary key. Options whose `Converters` list an enum converter of
their own, such as a global `JsonStringEnumConverter`, keep using it: a converter in the options wins over one declared
on the type, so they write the member name (`"PreRing"`) as in 2.9.0 and cannot read `"Pre-ring"`; remove that
converter, or insert `new AriChannelStateConverter()` ahead of it. The SDK's own serializer now writes `"Pre-ring"` and
`"Dialing Offhook"` where 2.9.0 wrote `"PreRing"` and `"DialingOffhook"`. Code that serializes an `AriChannel` with its
own options and no enum converter now writes the state as Asterisk's text (`"state": "Up"`) where 2.9.0 wrote its
number (`"state": 6`); a stored number from 0 to 11 still reads as its member. See the
[migration guide](docs/guides/migration-2.10.0.md#arirtpstats-reads-a-real-reply-and-a-channel-state-never-drops-an-event).

### Fixed: a channel state never drops an ARI event, and five members carry what Asterisk sends (#566)

A channel whose `state` is `"Dialing Offhook"`, `"Pre-ring"`, `"Mute"`, `"Rsrved"` or `"Unknown (N)"` no longer drops
the whole event, nor makes a REST call that returns it throw: the first two read as `DialingOffhook` and `PreRing`,
`"Mute"` as the new `AriChannelState.Mute` (appended, value 11; no existing value changes), `"Rsrved"` as `Rsrvd`, and
any state the SDK has no member for as `Unknown`; a number from 0 to 11 reads as that member, any other number as
`Unknown`. `AriChannel.Protocol` reads `protocol_id`, `AriChannel.ChannelVars`
reads `channelvars`, `ChannelHoldEvent.MusicClass` reads `musicclass`, `AriConfigInfo.SetId` reads `setid`, and
`BridgeBlindTransferEvent.Transferer` reads the transferring channel from `channel`; each was always empty before.

### Changed — BREAKING: a call is found on the server that reported it (#533)

`CallSessionManager` keeps its channel-id, `linkedid` and bridge indexes per server id, where it kept one of each for
every server attached to it. A channel event of one server is correlated only with calls of that server: two Asterisk
servers without their own `systemname`, which issue the same ids in the same second, no longer have a `Hangup` on one
end a call of the other or their calls share a session. The same channel id, `linkedid` or bridge id on two servers is
two calls, and one Asterisk attached under two server ids yields two sessions per call. The unscoped lookups
`GetByChannelId(uniqueId)`, `GetByLinkedId(linkedId)` and `GetByBridgeId(bridgeId)` stay and are not obsolete, but
answer only when the id is unambiguous: the call of the one server that holds it, and `null` when two or more servers
do, where they returned whichever call last wrote the shared index. BREAKING because such a lookup now returns `null`
where it returned a call. Use the scoped lookups below where you know the server, and give every Asterisk its own
`systemname`: a consumer keyed by `linkedid` alone still cannot tell two servers' calls apart. See the
[migration guide](docs/guides/migration-2.10.0.md#a-call-is-found-on-the-server-that-reported-it).

### Changed — BREAKING: a server is never attached from inside a session notification (#533)

`AttachToServer` asked for from inside a notification of a session engine (a subscriber of `Events`) or from an
attachment handler throws `InvalidOperationException` naming the server id before it installs anything, an attach of
the instance already attached under that id included. In 2.9.0 only an attach that had to wait for a release in
progress of its id was refused there. An attach now takes the lock of each call the server left, and a subscriber holds
one. A `DetachFromServer(id)` the subscriber already made stands, so a detach followed by an attach in the same callback
leaves the server detached. Attach from another thread and do not wait for it inside the subscriber. See the
[migration guide](docs/guides/migration-2.10.0.md#a-server-is-never-attached-from-inside-a-session-notification).

### Added: scoped session lookups and the admission of calls already up (#533)

`GetByChannelId(serverId, uniqueId)`, `GetByLinkedId(serverId, linkedId)` and `GetByBridgeId(serverId, bridgeId)` on
`CallSessionManager` and `ICallSessionManager` return the call that server's index holds for the id, or `null`. The
interface members have a default implementation, which keeps the unscoped answer only when it belongs to the named
server, so no implementer breaks. `AdmitExistingCalls(serverId)`, on both, opens a session as a reload does for each
call the server's channel table holds that no session holds, raising its `CallStartedEvent`, and joins the legs of calls
already held, so a reconstructed call gains its legs: call it after `AttachToServer` and after registering
reconstructed calls. A channel another call of that server owns keeps its owner, a repeated admission adds nothing, its
walk never runs on the caller's thread, a table that is not complete is first asked for one `Status`, and a detach stops
it without an error; an id with no instance attached throws `InvalidOperationException`. The interface's default admits
nothing.

### Added: a refused `Status` is counted and visible (#533)

Each `Status` that Asterisk refuses on a load, a reload or a reconciliation adds one to `live.status.refused` (meter
`Verbara.Sdk.Live`), tagged `live.status.reader` (`load` or `reconciliation`) and `server.id` when the server is in a
pool; a refusal before the server joins a pool is counted without the id. `VerbaraServer.LastStatusRefusal` returns the
last refusal as a `StatusRefusal` (`Message`, UTC `OccurredAt`), or `null`; a later `Status` read in full clears it.

### Fixed: a call ends only when its server's channel table holds none of its channels (#533)

A call the engine did not observe from its start (a reconstructed call, a call a reload or an admission opened, a call
a server left behind) is decided against its server's channel table by its `linkedid`, once that table is complete on
its current AMI session: it ends when the table holds none of its channels and is kept while it holds one. It is
decided at each departure of one of its channels, each completed snapshot, the attach, the end of an admission, its
registration and each sweep tick, under the call's lock. Such a call is no longer ended while a leg is still up, split in
two when a leg hangs up between two visits of an admission, or kept open after its channels are gone; two departures
announced at once end it once. A call the engine observed from its start ends as before. On a server whose `Status` is
refused the table never completes, so such calls wait, counted `sessions.unverifiable`, until a `Status` completes or
`DetachFromServer(id, DetachedCalls.Release)` releases them; 2.9.0 ended a left call there by its legs' observed
hangups.

### Fixed: a server that comes back under the same id reconciles the calls it left (#533)

A server detached with `DetachFromServer(id)` and attached again under that id, as the same instance or a new one, used
to keep the calls it left open for the life of the process, counted `sessions.unverifiable` on every tick. Those calls
are now decided once its channel table is complete, at the attach if it already is, otherwise at the next completed
`Status`: a call of which the table holds no channel ends as a reload ends it (`Metadata["cause"] == "reload"`), and
one with a channel still up is kept and ends by its own hangup; legs the table no longer holds are retired, so a call
that lost one leg while its server was away still ends. The pool sweep asks for a `Status` from a server whose calls
wait for a complete table.

### Changed: the pool health check reports a refused `Status` (#533)

The `verbara-pool` health check reads `Degraded`, where it read `Healthy`, while every server is connected and at least
one has a last `Status` refusal. Its data gains one reserved `status-refused` entry, `serverId: message` per refused
server joined by `; ` in ordinal server-id order; each server's own entry still holds its connection state.

### Changed: reconstruction is scoped to its server, refuses visibly and decides at once (#533)

`RegisterReconstructedSession` maps the call into its own server's indexes only. It refuses, and logs at Information,
a session id already held, a null or empty `linkedid`, a `linkedid` its server already holds, and a call carrying a
leg its server maps to another call; a refusal leaves every index as it was, and a bridge its server already maps is
kept and logged at Debug. An accepted call joins the legs its server's channel table holds for its `linkedid` and is
decided at once, so a call reconstructed after its channels hung up ends at its registration. Do not call it
synchronously from a session subscriber.

### Changed: the cross-server collision Warning and `sessions.unverifiable` (#533)

The Warning logged when two servers report the same channel id or `linkedid` now says that the calls are kept apart,
and that a lookup naming no server and a consumer keyed only by `linkedid` cannot tell them apart. The sweep's
`sessions.unverifiable` counts the held calls it can neither verify nor decide; a call waiting on a table a `Status` can
complete makes its server a candidate instead, and one on a server whose last `Status` was refused is counted on every
tick.

### Changed: the sweep verifies a dropped event once it is delivered, whatever the call's age (#546)

When the full event buffer drops an event the server would have read, the reconciliation sweep now verifies that
server's calls once the drop has been delivered through: the connection has dispatched every event it received up to
the drop. Every held call with a channel the table holds is a candidate whatever its age, so a short call whose `Hangup`
was dropped no longer stays open until it is `DialingTimeout` old. While the drop is still behind the event backlog the
sweep adds no candidate and sends no `Status`, so the answer never lands in a full buffer; one verification per tick per
server stays the ceiling. On a short-call workload (calls held 5–15 s, a burst of drops into a 22,000-event buffer) a
call whose `Hangup` was dropped ended at a median of 12–32 s after its hangup, against 72–92 s before, on Asterisk 22,
23 and 24. Under sustained overload the sweep sent snapshots only by age and none for a drop under the backlog; Live's
drops differed by −0.65 % on average (95 % interval −2.1 % to +0.8 %, nine pairs). The `session reconciliation` span
gains `sessions.trigger` (`age`, `table`, `event-loss` or `none`, in that precedence), and the tick's `Debug` line gains
`trigger=` and `loss=` (`loss=pending-undelivered` while a drop is still behind the backlog). See
[Session Reconciliation](docs/guides/high-load-tuning.md#session-reconciliation).

### Fixed: a call not observed in full is decided only on a channel table no dropped event made untrusted (#546, #559)

A call the session engine has not observed in full — registered as reconstructed, admitted after a manual attach, or
kept across a re-attach — was decided on a complete channel table even when a dropped `Newchannel` meant the table
lacked one of its channels: a leg could be retired, or the call ended, from a table that could not see it. Such a call
is now kept, with no leg retired, no ending and no promotion, until a channel read covers the drop. No `Status` is
requested for it while the drop is behind the backlog, the admission of calls already up included. When the covering
read finds none of its channels, the call ends once with `Metadata["cause"] = "reload"` and no hangup cause, even if
another of its legs' hangups was observed before the read: the SDK did not observe that ending. A host that runs no
sweep decides these calls through its own `ReconcileChannelsAsync` once the drop is delivered; until then they wait,
with no time bound. A call waiting on the read that follows a reconnect is decided once the reconnect's handlers
have returned, without waiting for the sweep, even when an application's `Reconnected` handler outlives that read; and
a call waiting while two channel reads overlap is decided when the last of them leaves the table covered (#559). See
[Sessions without the sweep](docs/guides/high-load-tuning.md#session-reconciliation).

### Added: a channel reconciliation says whether it covered the events lost before it (#546)

The `live channel-reconcile` span gains `live.reconcile.covered`: `true` when the read's snapshot completed, its wait
for every event received before its `Status` was reached, it kept no channel created before that `Status` and no other
channel read of the server overlapped it. Beside a `false` it carries the reason — `live.reconcile.kept_stale`,
`live.reconcile.overlapped`, `live.reconcile.deferred` or `live.status.refused`. A Live-only host reconciles after a
drop by waiting until the drop is delivered and settles a server only on its own covered read; the guide's sample shows
how.

### Fixed: a released server is let go of (#540)

Once `DetachFromServer(id, DetachedCalls.Release)` leaves no call of that id held, the session manager no longer
references the released `VerbaraServer`. Before, the manager kept the last server attached under each id reachable —
its channel and agent tables and its connection — until that id was attached again, so a host that retires server
ids over its lifetime kept one such server per retired id. `DetachFromServer(id)` and `DetachedCalls.Keep` are
unchanged: a kept server stays referenced while its kept calls need it, and an attach after a release behaves as
before.

### Changed: what the live channel table costs per call (#549)

The live channel table now indexes calls by `linkedid`, about 50 B per call while it lives (40 B more for a call with
two legs, 40 B for a moment at each hangup), and each channel carries 16 B more to record which event created it. At
100,000 channels that is at most about 6.6 MB over 2.9.0, while a call arriving in Sessions allocates about 1.1 KB less
than in 2.9.0 (#533, #546). The benchmarks now measure both: `Create1000Channels_TwoLegCalls` and the event pump's
refusal path. The figures are in the
[high-load tuning guide](docs/guides/high-load-tuning.md).

### Fixed — BREAKING: a message a recognizer or synthesizer cannot read no longer ends the session (#548)

`SpeechRecognizer.StreamAsync` and `SpeechSynthesizer.SynthesizeAsync` document three exceptions —
`SpeechProviderFailureException`, `SpeechProviderEmptyResultException` and `OperationCanceledException` — and seven
streaming clients let a fourth escape: the Speechmatics, AssemblyAI and Cartesia recognizers and the Deepgram, LMNT,
Cartesia and ElevenLabs synthesizers parsed each vendor message with nothing around the parse, so one they could not
read ended the session with a `JsonException`. Behind `VoiceAiPipeline` that was a failed transcription or synthesis.
2.9.0 made the same change on the Deepgram recognizer. Now:

- A text message sent in fragments, or one larger than the 64 KiB receive buffer, is assembled and read whole on the
  Speechmatics, AssemblyAI and Cartesia recognizers and the Deepgram and LMNT synthesizers, which parsed each read as a
  whole message. An assembled message has no size cap. A partial message left behind by a close, a fault, a
  cancellation or the end-of-input bound is discarded.
- A message that cannot be read but whose envelope names the vendor's failure — the same test a readable failure
  message passes for that vendor — ends the session with `SpeechProviderFailureException` (`Signal` = `ErrorFrame`),
  carrying the raw text the vendor sent.
- Any other unreadable message is skipped and counted, on `stt.frames.unparseable` (meter `Verbara.Sdk.VoiceAi.Stt`)
  for a recognizer and on the new `tts.frames.unparseable` (meter `Verbara.Sdk.VoiceAi.Tts`) for a synthesizer, both
  tagged `voiceai.provider`, and the results or audio around it are delivered. The Speechmatics recognizer's second
  read of its `RecognitionStarted` greeting is covered too.
- An audio message whose payload is not valid base64 — Cartesia's `data`, ElevenLabs' `audio` — is skipped and counted
  on `tts.frames.unparseable` like any other message the synthesizer cannot read, and the audio around it is delivered;
  it used to end the synthesis with a `FormatException`, a type `SynthesizeAsync` does not document.

A synthesis whose every message was skipped ends with `SpeechProviderEmptyResultException`; a recognition completes
with no results. Request serialization is unchanged and no signature changes. Labelled breaking because code that
caught `JsonException` or `FormatException` from these clients no longer receives one; catch
`SpeechProviderFailureException`. The migration guide has the sections
([A message a recognizer or synthesizer cannot read no longer ends the session](docs/guides/migration-2.10.0.md#a-message-a-recognizer-or-synthesizer-cannot-read-no-longer-ends-the-session),
[A Cartesia or ElevenLabs audio frame that is not valid base64 no longer ends the synthesis](docs/guides/migration-2.10.0.md#a-cartesia-or-elevenlabs-audio-frame-that-is-not-valid-base64-no-longer-ends-the-synthesis)).

### Changed — BREAKING: an OpenAI Realtime audio delta that is not valid base64 no longer ends the call (#548)

Since 2.9.0 an event the bridge cannot decode is skipped and the call goes on, but an audio delta that decoded and
whose `delta` was not valid base64 still ended the session, hung the caller up under the session broker and counted in
`openai_realtime.sessions.failed` — as the 2.9.0 entry, the bridge's README and the 2.9.0 migration guide say. It is
now skipped, logged once at Warning and counted on `openai_realtime.frames.unparseable` (tagged `voiceai.provider`),
like any other event the bridge cannot read, and the audio that follows reaches the caller. A delta whose `delta` is
null — an `ArgumentNullException` ending until now — is counted and skipped the same way; a delta that is empty, or
too short to make one sample at the caller's rate, is skipped without a count and no zero-length audio frame is
written. An `Events` subscriber that throws still ends the session. No signature changes. Labelled breaking because
`openai_realtime.sessions.failed` stops counting these sessions. The bridge's README (*When the conversation ends*) and
the migration guide have the section
([An OpenAI Realtime audio delta that is not valid base64 no longer ends the call](docs/guides/migration-2.10.0.md#an-openai-realtime-audio-delta-that-is-not-valid-base64-no-longer-ends-the-call)).

### Fixed: a WebSocket audio server keeps accepting while an observer of new streams runs (#534)

When a connection's upgrade request had already arrived by the time it was accepted, `WebSocketAudioServer` served it
on its accept loop up to and including the `OnStreamConnected` announcement, so an observer that blocked held every
later connection out until it returned. The handler now yields before it serves the upgrade, as the AudioSocket server
already did. `IAudioServer.OnStreamConnected` now documents how observers are called: synchronously from the
connection's handler after admission, never on the accept loop; a blocking observer holds that connection's release;
a throwing one loses the connection and later observers do not receive that stream; and, per server, what a stop with
no cancellable token does while an observer blocks. No public API changes.

### Added: a queue member's pause and unpause are announced (#541)

`QueueManager.MemberPaused` is raised for each pause and unpause Live applies to a member its queue table holds,
with the queue name and the member, whose `Paused` and `PausedReason` read as the table holds them. Before, a pause
updated the table and raised nothing, so a subscriber had to poll to see one.

### Changed: an agent paused in its queues reads `Paused` (#541)

`AgentStateChanged` and `AgentLoggedIn`'s `State` report `AgentState.Paused` for an `Agent/<id>` member while every
one of its memberships on that server is paused; a load, a reload, a login, a member add or remove and a completed
call keep the pause. A consumer that switches on `AgentState` should handle `Paused`.

### Fixed: an ARI outbound idle timeout inside a message is logged as an idle timeout (#532)

An idle timeout that fires while a fragment of one message is still arriving, or while its last fragment is, is
logged as `Idle timeout` at Warning, as documented, not as `Connection error` with a `WebSocketException`; the line now
carries the configured bound (`idle=`).

### Fixed: ARI hold, mute and log rotation send the method Asterisk accepts, and a bridge format argument takes effect (#535)

`Channels.HoldAsync` and `Channels.MuteAsync` now send `POST` and `Asterisk.RotateLogChannelAsync` sends `PUT`, the
methods Asterisk accepts; they always failed with 405 (#506). `MuteAsync` and `UnmuteAsync` without a direction now
apply to both directions (they failed with 400). `Bridges.PlayAsync` and `Bridges.RecordAsync` given a `format` now set
the announcer's or recorder's audio format: the SDK sent it under a key Asterisk accepts and ignores (`format` /
`announcerFormat` instead of `announcer_format` / `recorder_format`), so the argument had no effect. Not breaking: no
signature or parameter-name changes.

### Added: a WebSocket audio session writes every command chan_websocket reads (#518)

`IChanWebSocketSession` gains `SendFlushMediaAsync`, `SendPauseMediaAsync`, `SendContinueMediaAsync`,
`SendGetStatusAsync`, `SendStartMediaBufferingAsync`, `SendStopMediaBufferingAsync(string correlationId)` and
`SendReportQueueDrainedAsync`. Each writes `FLUSH_MEDIA`, `PAUSE_MEDIA`, `CONTINUE_MEDIA`, `GET_STATUS`,
`START_MEDIA_BUFFERING`, `STOP_MEDIA_BUFFERING` or `REPORT_QUEUE_DRAINED` in the connection's control format (plain text
or JSON), through the same send lock as audio and after the same format and length checks as `SendMarkAsync`. Barge-in
is now: stop writing, `SendFlushMediaAsync`, then a `SendGetStatusAsync` whose reply reads `QueueLength` 0. They are
default interface members, so an implementation written against an earlier version still compiles. The matching
outbound records and their `ChanWebSocketControlMessageSerializer` forms are added. Held by captures of Asterisk
20.20.1, 22.10.1, 22.12.0-rc2 and 24.0.0-rc2, and re-measured through the SDK on six images: every command gets the
reply Asterisk sends to a hand-written one. Hangup stays ARI `DELETE /channels/{id}` and answer stays `AnswerAsync`.

### Added: an external media channel can carry transport data and channel variables (#518)

`IAriChannelsResource.CreateExternalMediaAsync(AriExternalMediaRequest, CancellationToken)` is a new overload whose request
carries `TransportData` and `Variables`; `ExternalMediaActivity` gains the same two properties. `TransportData = "f(json)"`
makes one channel speak JSON control messages without editing `chan_websocket.conf`, which is the format
`SendSetMediaDirectionAsync` needs; variables travel in a JSON body and reach the channel and its `MEDIA_START`. With
neither set, both paths send the request they sent before. The shipped overload and its request are untouched; an
`IAriChannelsResource` implemented outside the SDK throws `NotSupportedException` naming the option it does not support.

### Changed: `STATUS`, `MEDIA_BUFFERING_COMPLETED` and `QUEUE_DRAINED` read as typed records (#518)

`ChanWebSocketControlMessageSerializer.Deserialize` and a session's `ControlMessages` now give the new
`ChanWebSocketStatus` (queue length, XON/XOFF levels, queue full, bulk media, paused),
`ChanWebSocketMediaBufferingCompleted` and `ChanWebSocketQueueDrained` where they gave `ChanWebSocketUnknownMessage`. A
`STATUS` missing a field or with one that does not parse stays the generic record rather than reporting a made-up 0.
Code that matched the generic record's `Event` on those names moves to the typed record; see the
[migration guide](docs/guides/migration-2.10.0.md). The `[Obsolete]` message of `ChanWebSocketMediaBuffering` now names
`ChanWebSocketStatus.QueueLength` and `SendGetStatusAsync`, and `SendSetMediaDirectionAsync`'s refusal names the three ways
to make a connection JSON.

### Changed: a WebSocket audio stream whose connection failed ends with `Error` (#517)

A WebSocket audio stream whose connection failed while it was live (a reset, or an end with no close frame from the peer)
now publishes `AudioStreamState.Error` before `Disconnected` on `StateChanges`, where it published `Disconnected` alone, as
a hangup does. A close frame from the peer, whatever its status, and an ending on this side (a disposal or the server's
stop) still publish `Disconnected` alone. The Warning `[WebSocketAudio] Transport failed under a live session, which ends
as Error then Disconnected` and the `audio.transport.failures` count already exist when `Error` is published. AudioSocket
streams are unchanged. See the [migration guide](docs/guides/migration-2.10.0.md).

### Changed: a WebSocket audio stream gives up on a silent peer after 1 s (#517)

Disposing a WebSocket audio stream whose peer never answers the close frame now gives up after 1 s, not 2 s; a server stop
and the answer to a peer's close share that one bound. Asterisk answered every close in the measurement this rests on
(200/200 on six images, p99 0.48 ms at most), so the bound only matters for a peer that is gone or stalled.

### Fixed: a WebSocket audio stream closes before it stops reading (#517)

`DisposeAsync` on a WebSocket audio stream cancelled its read and released the connection without sending a close frame.
It now sends one close with status 1000, waits within the 1 s bound for the peer's answer, and only then stops reading and
releases. A second `DisposeAsync` still returns at once.

### Fixed: a WebSocket audio stream answers the peer's close (#517)

A close frame from the peer went unanswered. The stream now sends exactly one answering close before it publishes
`Disconnected`, as the WebSocket protocol asks; the answer and any write in progress share one send lock, so a disposal
racing the answer never sends a second close. Protocol hygiene: Asterisk ended the call the same way with or without the
answer in every case measured.

### Fixed: a WebSocket audio server's stop waits for each closing handshake (#517)

`WebSocketAudioServer.StopAsync` could close a connection while its session was still waiting for the peer's answer, and
when the stop's wait was cancelled it disposed the remaining sessions one after another, each with its own bound. Each
connection is now kept until its session's closing handshake is over, and a cancelled stop starts every remaining
disposal together, so N streams cost one bound.

### Fixed: a WebSocket audio server selects `media` only for the exact token (#517)

The upgrade compared the offered subprotocol without regard to case, so a client that offered `MEDIA` was answered
`Sec-WebSocket-Protocol: media`, a token it never offered. The server now selects `media` only when that exact token is
offered; header names are still matched without regard to case.

### Fixed: a WebSocket audio stream's format never runs ahead of its `MediaStart` (#517)

A `MEDIA_START` that arrived after the first audio frame could let a reader see `Format` and `SampleRate` change before
`MediaStart` was set, or see the new format with the old sample rate. The three now change together, in one write, and a
reader that sees the new format finds `MediaStart` set.

### Fixed: a `ControlMessages` subscriber that throws no longer ends the WebSocket stream (#517)

An exception from a subscriber of `IChanWebSocketSession.ControlMessages` ended the stream: the other subscribers stopped
receiving, `StateChanges` went to `Disconnected`, and `DisposeAsync` rethrew it without releasing the connection. Each
failure is now caught on the delivering thread, logged once as a Warning naming the message type, and counted on
`audio.control_messages.subscriber_faults` (meter `Verbara.Sdk.Ari.Audio`); the stream and the other subscribers go on.

### Fixed: a WebSocket audio stream counts the frames its full buffer drops (#517)

When a consumer fell behind, a WebSocket audio stream's full receive buffer discarded the oldest frame without a trace. Each
discarded frame now adds one to the new `audio.frames.dropped` counter (meter `Verbara.Sdk.Ari.Audio`, tagged with the
WebSocket transport); it is still counted as received. AudioSocket streams do not record it.

### Added: a host names the tags of the health checks the SDK registers (#542)

`VerbaraHealthCheckOptions.Tags` is the one place a host names the tags every health check a `Verbara.Sdk.Hosting`
registration installs carries — `ami`, `live`, `agi`, `ari`, `sessions` and `verbara-pool` — with
`services.Configure<VerbaraHealthCheckOptions>(o => o.Tags.Add("voice"))` in any order, or the `Asterisk:HealthCheckTags`
key with `AddVerbara(IConfiguration)`. Tags are added, never replaced, so every contribution merges into one set
compared ignoring case; a null, empty or whitespace tag fails the host's start with an `OptionsValidationException`
naming `Tags`. The SDK still names no tag of its own, so a host that sets nothing, and an endpoint filtered by tag,
see no change. Never put an SDK check on the tag your readiness probe reads: an Asterisk outage would take the pod out
of service. To tag or untag one check only, use `PostConfigure<HealthCheckServiceOptions>` (migration guide, "The
`verbara-pool` health check").

### Fixed: a created ARI channel keeps the variables it is given (#536)

`Channels.CreateWithoutDialAsync` now sets the channel variables it is given. It sent them in the query, where Asterisk
ignores them (the create returned 200 and the variable stayed unset); they now travel as a JSON body
`{"variables":{…}}` with `Content-Type: application/json`. A create without variables sends the same request as before.

### Changed — BREAKING: a Live channel subscriber's failure stays with that subscriber (#516)

A handler of a `ChannelManager` event (`ChannelAdded`, `ChannelRemoved`, `ChannelStateChanged`, `ChannelDialBegin`,
`ChannelDialEnd`, `ChannelHeld`, `ChannelUnheld`) that throws no longer skips the handlers subscribed after it, and its
exception no longer leaves the table: every handler receives the event in subscription order, and a reload's
reconciliation finishes past a throwing handler where it used to stop at the first. Each failure logs one Warning,
`[CHANNEL] Subscriber failed: event=<Event> unique_id=<UniqueId>; the other subscribers still receive it`, with the
exception, and adds one to `live.channels.subscriber_faults` (meter `Verbara.Sdk.Live`); a logger that throws while
reporting is ignored. The SDK's own subscribers, the session engine included, are reported the same way.
`OutOfMemoryException` is not caught, and only what throws on the delivering thread is. BREAKING because the 2.9.0
troubleshooting guide documented the first failure as rethrown from the call that made the change: code that catches
around a direct `ChannelManager.On*` call, or alerts on `[AMI_EVENT] Observer threw` / `ami.events.observer_faults` for a
channel handler's failure, should read the new counter instead. `QueueManager` and `MeetMeManager` keep their rule. A
delivery allocates nothing per subscriber. See the
[migration guide](docs/guides/migration-2.10.0.md#a-channel-subscribers-failure-stays-with-that-subscriber).

### Fixed: a live channel follows its dialplan location and caller ID (#516)

`AsteriskChannel.Context`, `Extension` and `Priority` kept the values the channel was created with: nothing read
`Newexten`, so after a `Redirect` the table still named the old extension, and `ExtensionHistory` never held an entry. On
a connection that receives `Newexten` they now move to each step Asterisk reports and `ExtensionHistory` records each
visit, the last 100, oldest first, read as a copy that is safe on any thread. `CallerIdNum` and `CallerIdName` take what
a `NewCallerid` reports, `<unknown>` included, where they stayed `<unknown>` on every channel whose caller ID the dialplan
set. No channel event is raised for either, a report for a channel the table does not hold (such as one that arrives
after its `Hangup`) changes nothing and allocates nothing, and a reload does not move a held channel back. Sessions do
not move: a session keeps the location, direction and participant identity it opened with. `Newexten` needs the
`dialplan` class and is excluded by the filter the troubleshooting guide recommends, which stays the recommendation;
the guide now documents both profiles. `ChannelManager.OnNewExten` and `OnNewCallerId` are new. Behaviour change: a
reader that took these members for the creation location now reads the current one.

### Fixed: a parking event names its channel and where it is parked (#516)

Asterisk sends the parked channel of `ParkedCall`, `UnParkedCall`, `ParkedCallTimeOut` and `ParkedCallGiveUp` only under
`Parkee`-prefixed headers, so `Channel`, `UniqueId` and every other channel member of the four events were always null and
a consumer could not hang up or find a parked call. They now hold the parked channel's values. `ParkedCallEvent.Timeout`
reads `ParkingTimeout`, which it never found. Held by captures of Asterisk 20.20.1, 22.11.0, 23.5.0 and 24.0.0-rc2.

### Added: where a call is parked, and the dialplan location of a `Newexten` (#516)

The four parking events derive from the new `ParkingEventBase` (a `ChannelEventBase`), which exposes `ParkingSpace`,
`ParkingLot` (from the header Asterisk spells `Parkinglot`), `ParkingTimeout`, `ParkingDuration` and `ParkerDialString`
as the header's string. Read the space from `ParkingSpace`: `Exten` is the parked channel's own extension. `NewExtenEvent`
gains `Context`, `Exten` and `Priority` (a number), the names every channel event uses; `Extension` stays. Source and
binary compatible.

### Added: a host that needs only ARI registers only ARI (#537)

`AddVerbaraAri(Action<AriClientOptions>)` registers the ARI client and nothing else: its validated options, the `ari`
health check, its hosted service and, with `ConfigureAudioServer` set, the audio servers; no AMI connection, AGI server
or Live server. A host built with it and `EventsEnabled = false` starts and stops with no Asterisk reachable. The ARI
client is registered once: a second registration, through `AddVerbaraAri` or `AddVerbara` with `Ari` set, throws
`InvalidOperationException` at registration instead of failing when the health check service is resolved.

### Fixed: `NewCallerIdEvent` carries the presentation Asterisk sends (#516)

`CidCallingPresTxt` read a header the wire never carries and `CidCallingPres` could not parse the text Asterisk sends.
`CidCallingPresTxt` now holds `CID-CallingPres` whole (`0 (Presentation Allowed, Not Screened)`), and `CidCallingPres` the
number it starts with, or null when it starts with none, derived on read; a number assigned to `CidCallingPres` still
wins.

### Fixed: a Live server is disposed once and never against a reconnect (#514)

`VerbaraServer.DisposeAsync` is idempotent and no longer races a reconnect. A second or concurrent call releases nothing
again and returns once the first has finished, and only the call that ran the releases sees their failure; a disposal
called from inside a reload, such as from a `ChannelRemoved` handler, does not wait for that reload, and any other call
returns only after it has ended. A `remove` accessor that throws no longer stops the releases. A reconnect delivered once
the disposal has begun does nothing, over either route, and a reload in flight ends before the disposal returns, so a
disposed server leaks no subscription and takes no further state.

### Added: a client that only makes REST calls can turn its ARI events off (#513)

`AriClientOptions.EventsEnabled` (default `true`, which behaves as before; `Asterisk:Ari:EventsEnabled` from
configuration). With `false` the client opens no events WebSocket and registers no Stasis application, and its REST
resources work as on any client. It reads the new `AriConnectionState.RestOnly`, appended after `Faulted` so no existing
value changes its number, from construction until disposal; `ConnectAsync` and `DisconnectAsync` do nothing, and
`Subscribe` throws `InvalidOperationException` naming the option. Its `ari` health check asks Asterisk once per run, one
`GET /ari/asterisk/ping` bounded at 5 s: an answer is `Healthy`, anything else `Unhealthy`. `Application` stays required
and names an application someone else registers: Asterisk answers `200` to an originate into an application nobody
registered and the channel dies, which neither `State` nor the check can see. A host built by `AddVerbara` still needs
AMI at start. Closes #461. See the [package README](src/Verbara.Sdk.Ari/README.md#rest-only-clients) and the
[migration guide](docs/guides/migration-2.10.0.md).

### Fixed: an ARI observer that throws no longer stops delivery (#513)

An exception from an observer's `OnNext` ended delivery to every observer for the rest of the connection, reconnects
included, while the client still read `Connected` and nothing was logged; one from `OnCompleted` left `DisposeAsync`
before it released the HTTP client. Now the event goes on to the next observer, later events keep arriving, and a direct
subscriber stays subscribed. Each failure logs one Warning, `[ARI] Observer threw on <EventType>`, and adds one to
`ari.events.subscriber_faults`; `ari.events.dispatched` and `ari.event.dispatch` also record an event an observer threw
on. Code that relied on a throw to stop receiving should dispose its subscription. An observer composed through an Rx
operator is still ended by that operator on its first failure, and only what throws on the delivering thread is caught.
Measured cost per event against 2.9.0: 0 bytes, time within noise.

### Fixed: `OriginateAsync` with an extension runs the dialplan (#513)

`Channels.OriginateAsync` with an extension no longer sends `app`. Asterisk reads the two as exclusive with `app`
winning: on all six images measured, 18/18, the channel entered Stasis and never ran the dialplan, or died at once if
nobody registered the application. A call with no extension sends `Application` as before. To put a channel in Stasis,
originate with no extension, or use `Channels.CreateAsync`.

### Fixed: a trip racing a success no longer leaves the circuit breaker stuck (#512)

A trip that landed inside a `RecordSuccess` could leave the breaker open with no opening time: it then admitted every call
and could not trip again until a call succeeded. `RecordSuccess` now clears the open flag last, so a racing trip either
stands with its opening time or is undone whole.

### Fixed: one circuit trip adds one to `circuit.opened` (#512)

Calls of a `ResiliencePolicy` that failed together around one trip could each add 1 to `circuit.opened`, so one short
outage could read as several trips, and a trip that raced a success or a reset could go uncounted. The call whose failure
trips the circuit now counts it, once. The count covers `ResiliencePolicy`; the webhook delivery service's own counter is
unchanged in this release.

### Fixed: a clock that throws inside a trip no longer disables the circuit breaker (#512)

A `TimeProvider` that threw while a failure tripped the breaker left it open with no opening time, admitting every call. A
failure now reads the clock before it changes the circuit, so a throw leaves the circuit as it was, with that failure
counted. On a circuit that is already open, a failure now reads the clock too, so a throwing clock surfaces there as well.

### Fixed: a reconnect you make yourself reloads Live (#511)

With `AutoReconnect` off, a successful `ConnectAsync` on an `AmiConnection` after a lost AMI session runs Live's full
state reload on the new session, with no second `StartAsync` and no explicit `RequestInitialStateAsync`. A connect that
fails, or a session that ends before its load completes, reports no recovery. A host that keeps the explicit call stays
supported: each held call and queue visit is represented once, at the cost of the extra AMI load.

A load whose AMI session is lost stops there, over either route: a list it has not applied is not applied, even one read
to its end, and it reads its session before each request, so it asks nothing of the session that replaced it.
`RequestInitialStateAsync` now throws `AmiNotConnectedException` in that case, where it used to finish on the newer
session.

A reload no longer empties the agents table first, whichever route brought the session back: the table reads what it held
until the `Agents` list completes, and is then replaced in one step. Over an `AmiConnection` a list cut short or refused
leaves the table as it was, so a reload that is interrupted or fails keeps the agents; over any other connection the list
as delivered replaces the table. Every load now applies the agents after the list has
completed and after the delivery of the events received before it, so `AgentLoggedIn` is raised after that, and not for a
row of a list cut short, nor for an agent a live logoff has reached since. An agent an event named after the list was asked for stays as that event left it, because the
list is older. An agent the list drops still raises no `AgentLoggedOff`, and `RequestInitialStateAsync` still only adds.

A reconnect you make yourself raises what a reload raises: one `CallerJoined` for each caller still waiting, on an object
that is not the one in `AsteriskQueue.Entries`, so match it by `Channel` or `UniqueId`.

### Fixed — BREAKING: the `circuit.state` gauge reports the breaker's current state (#509)

The gauge documented as the current circuit state per key replayed the last value a call wrote, so an idle tripped circuit
read `2` forever and a failed probe below the threshold left `2` over a circuit that admits the next call (#420). It now
reports the state when observed: `2` while the open window runs, `1` from the end of the open window until the probe's
result is recorded (the probe holds it at `1` for its whole flight, while every other call is rejected; see #568), `0`
otherwise, with no later call needed.

What breaks: an alert, a dashboard or a health check that needs an unbroken `2`. That run was unbroken only because it was
stale: under traffic the circuit cycles, so a rule such as "`circuit.state` is 2 for five minutes" may not fire during the
outage it was written for, and a timer started at the last state change is reset the same way. Move it to `circuit.opened`,
which counts trips; see the
[migration guide](docs/guides/migration-2.10.0.md#circuitstate-reports-the-breakers-current-state).

### Added: `ResiliencePolicy.GetCircuitState` (#509)

`ResiliencePolicy.GetCircuitState(key)` is a side-effect-free read of a key's circuit state, so a health check needs no
`MeterListener`.

### Documentation: published figures match the code and a measurement (#505)

The README's performance row named `ChannelManager.GetById`, which does not exist; it is `GetByUniqueId`, on the
unique-id index (figures unchanged). The README's API coverage is recounted against what Asterisk 22.12 and the 24.0
release candidate document: 115 of 154 AMI actions, 92 of 109 ARI REST operations and 42 of 45 ARI event types; the
old 148/152, 94/98, 46/46 and 27/27 described no current Asterisk. The high-load tuning guide's RAM per AMI event
buffer is derived from the 16-byte slot and a measured ≈ 1.9 KB per 18-header event: about 39 MB for a full default
buffer of 20,000, where it said 5 MB. The Sessions README now says that `Events` replays nothing, so a subscriber added
after the host starts does not see the first load's `CallStartedEvent`. No code, package or API changes.

### Added: a leave says whether Live observed Asterisk's report of it (#510)

`AsteriskQueueEntry.LeaveNotObserved` and `MeetMeUser.LeaveNotObserved` are public and read-only, and report what Live
observed. A `QueueManager.CallerLeft` or `MeetMeManager.UserLeft` handler reads `true` when Live removed the caller or
participant without having observed, before the removal, a report of a leave for its channel name or of the end of its
room, and `false` when it had. `true` does not prove Asterisk sent no leave, and leaves are matched by channel name, so a
report that names a reused channel reads `false` on the caller or participant held under that name. An inferred leave has
no Asterisk timestamp or reason. Events and their signatures are unchanged, and no new leave is raised or counted.

`QueueManager.RemoveQueue` and `Clear` on either manager raise no leave; the entry or participant the table held reads
`true`. A `MeetMeUser` that `MeetMeManager.Clear` empties, or that a join with another `Uniqueid` replaces, now also reads
`State == Left` where it read `Joined`, and `QueueManager.Clear` now empties the `Entries` of a queue you retained.

### Changed: OpenTelemetry 1.20.1 (#501)

`Verbara.Sdk.OpenTelemetry` now requires `OpenTelemetry`, `OpenTelemetry.Extensions.Hosting`,
`OpenTelemetry.Exporter.Console` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.20.1 or later (was 1.19.1), and
`OpenTelemetry.Exporter.Prometheus.AspNetCore` 1.20.1-beta.1 or later (was 1.19.1-beta.1). Every instrument of the 15
meters and every span of the 9 activity sources exports with the same name, unit, description, type, temporality,
histogram buckets and attributes as in 2.9.0, through the in-memory, console, OTLP and Prometheus exporters; the only
difference is the resource's `telemetry.sdk.version`. The packages must move together: the OTLP exporter 1.19.1 cannot
serialize a histogram on OpenTelemetry 1.20.x, so an application that raises only `OpenTelemetry` exports traces and no
metrics over OTLP, with the error only in OpenTelemetry's self-diagnostics log. This already applies to 2.9.0, whose
floors allow that pair: an application on 2.9.0 that takes `OpenTelemetry` 1.20.x must also take
`OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.20.x. A new test exports a histogram through `WithOtlpExporter` to a
loopback receiver, and Dependabot now proposes every OpenTelemetry package in a single pull request. Upstream changes
an application can see in its own telemetry: an `HttpClient` the OTLP exporter creates no longer follows redirects (a
3xx is a failed export); `byte[]` attributes are truncated to `OTEL_ATTRIBUTE_VALUE_LENGTH_LIMIT`; event and link
attribute counts fall back to `OTEL_ATTRIBUTE_COUNT_LIMIT`; scope attributes from `ActivitySource.Tags` count against
`OTEL_ATTRIBUTE_COUNT_LIMIT`; blobs that an earlier version wrote to the experimental disk-retry storage are not resent.
The SDK's own telemetry triggers none of these. No public API change.

### Changed: `Verbara.Sdk.Sessions.Redis` requires StackExchange.Redis 3.4.31 (#474, #508, #538)

`Verbara.Sdk.Sessions.Redis` now declares `StackExchange.Redis >= 3.4.31` instead of `>= 3.3.1`, and its
`Microsoft.Extensions.*` dependencies rise from `>= 10.0.5` to `>= 10.0.13`, the floor 3.4.31 sets. Since 3.4.0, StackExchange.Redis opens a separate
subscription connection under RESP3, as it always did under RESP2, so the interactive connection is no longer subject
to the server's much tighter `client-output-buffer-limit pubsub`. Measured on 3.4.5 against Redis 7 with default settings, a
store registered with `UseRedis(o => o.ConfigurationString = ...)` now holds two client connections per server
instead of one; the second carries only the library's configuration channel. Allow for it in `maxclients` and in
connection-count alerts. To keep one connection, add `sharedSubscriptionConnection=true` to the configuration string,
after checking the server's pub/sub output-buffer limit against your largest replies. A store given its own
`IConnectionMultiplexer` follows the application's StackExchange.Redis version. No public API change.

### Added: Asterisk 24 LTS is supported (#543, #544, #562)

2.10.0 is the first release that supports Asterisk 24. CI runs the Functional and Integration suites on 24.0.0, the
first generally available 24 build (2026-11-05), alongside 22.12.0 and 23.6.0, each pinned by digest. Asterisk 22 and 24
are the primary lines and 23 the secondary one until its end of life on 2027-10-15. See the
[version matrix](docs/guides/asterisk-version-matrix.md).

### Changed: `Verbara.Sdk.Push.Nats` and `Verbara.Sdk.VoiceAi.TurnDetection` raise a dependency floor (#538)

`Verbara.Sdk.Push.Nats` now declares `NATS.Client.Core >= 3.3.2` instead of `>= 3.3.1`, and
`Verbara.Sdk.VoiceAi.TurnDetection` declares `Microsoft.ML.OnnxRuntime >= 1.31.1` instead of `>= 1.31.0`. Both are
patch releases of the same library. No public API change.

## [2.9.0] - 2026-10-28

### Fixed: a buffered AMI event costs what it did in 2.8.0, and its dispatch takes no lock (#496)

Since the connection started numbering its events for the reconnect's reload barrier (#457, #463, #466), each slot of
the event buffer carried the event, its ordinal and the lost-event count — 24 bytes instead of 2.8.0's 16 — and the
consumer took the progress lock twice per event and read the buffer's count once more through the buffer's own lock,
the one the reader writes through. The buffer grows by doubling and never shrinks, so a buffer that had held 10,000
events retained 787 KB instead of 525 KB, a full default buffer 768 KiB instead of 512 KiB, and draining 10,000
buffered events took about 0.72 ms where 2.8.0 took 0.41 ms. A slot is 16 bytes again (the event and its ordinal; the
lost-event count is rebuilt from a log of refusal runs the reader keeps only while the buffer overflows, at no cost per
refusal), and the consumer takes the lock only when it finds the buffer empty and for a caller waiting on the barrier:
the buffer's bytes are 2.8.0's, and draining 10,000 events takes about 0.42 ms. On the wire-to-handler path the
connection allocates about 1.85 KB and spends about 1.65 µs per event, as 2.8.0 did. The rules of #457, #463 and #466
are unchanged: a reload waits for every event received before its snapshot completed, a redial does not wait for the
lost session's delivery, a refused copy an action had already received is not a loss, one Warning per overflow
episode, and a handler that throws still lets the barrier pass the events refused behind it. No public signature
changes.

### Fixed: a Live event nobody hears costs its manager nothing, and one a handler hears costs one entry (#493, #494)

Since the channel, queue and conference events moved out of their managers' locks (#457, #462), every change queued a
notification and walked the queue whether or not a handler was subscribed, and a state change for a channel the table
did not hold did the same. Measured against 2.8.0 on the same machine, a channel state change with no subscriber went
from 0 bytes and about 31 ns to 688 bytes and about 230 ns, counting the benchmark's own id string, and a queue
member's status, a `QUEUESTATUS`, a `QueueCallerAbandon` or a conference participant's mute or talking change cost
272–280 bytes and 100–145 ns each. A change no handler is subscribed to now queues nothing and allocates nothing, in
`ChannelManager`, `QueueManager` and `MeetMeManager` alike: the channel figures are 2.8.0's again. A change a handler
hears costs one queue entry, 176 bytes, against 656 bytes (channel) and 272–280 bytes (queue, conference) in the
unreleased tree. A call arriving and hanging up in the session engine allocates about 3.65 KB and 541 bytes instead of
4.14 KB and 1,029 bytes. A notification posted by a task that a finishing handler started is now raised by that task's
own call, instead of waiting for its next call or another caller's one-second turn. The rules of #457 and #462 are
unchanged: no lock is held while a handler runs, each manager's events keep the order of their changes, an event waits
up to one second for the earlier ones, and a handler's failure reaches the call that caused it. A handler subscribed
after a change was made does not receive that change, as in 2.8.0. No public signature changes.

### Fixed: ARI delivers `ChannelDestroyed` and `ChannelHangupRequest` when Asterisk sends `tech_cause` as a number (#490)

Asterisk sends `tech_cause` as a JSON number (for example `486` for a PJSIP callee that answered Busy), while the SDK
read it as a string, so either event failed to parse and was dropped whole: a subscriber never saw the channel end.
Captured off Asterisk 20.20.1, 22.10.1, 22.11.0, 23.4.1 and 23.5.0, every `tech_cause` was a number, as Asterisk's
source and its ARI schema type it. `TechCause` keeps its `string?` type and now carries the number's text (`"486"`); a
string is still read as before, and an absent field reads null. The warning logged for an event that fails to parse
now names its event type. No public signature changes.

### Changed: CI runs the Asterisk 22 and 23 suites on 22.11.0 and 23.5.0 (#488)

`docker/asterisk-base-images.txt` pins the 22 line to 22.11.0 and the 23 line to 23.5.0, the newest generally
available build of each (andrius build `c6e8a0e`, by index digest), instead of 22.10.1 and 23.4.1. They are the first
builds with Asterisk's rewritten AMI event delivery; the Functional and Integration suites pass on both. The Dockerfile
default and the 23 compose file follow the table. `docs/guides/asterisk-version-matrix.md` and the migration guide say
which builds 2.9.0 was tested and measured on, and three sentences of the chan_websocket entry below say "every version
measured" instead of "every supported version". No package changes.

### Documentation: the public figures and the Asterisk support policy agree with the tree (#487)

The README, the technical and commercial overviews and CONTRIBUTING now say 29 packages, 25 examples and more than
7,400 unit tests. The `AddVerbara` reference sets `options.Ami.EventPumpCapacity`, whose default is 20,000, not 10,000.
The Voice AI telemetry note names the three packages that publish an `ActivitySource` instead of claiming all of them
do, and the Push section lists all four packages. The version matrix states the support policy once: Asterisk 22 LTS
primary, 23 Standard secondary until its end of life on 2027-10-15, 24 LTS primary once it is generally available and
in CI, 20 and earlier not supported. It gives upstream's lifecycle dates and what CI runs against each version. No
code, package or API changes.

### Fixed — BREAKING: chan_websocket commands are written as Asterisk acts on them, in the format the connection negotiated (#485)

Up to 2.8.x `ChanWebSocketControlMessageSerializer` wrote every command as a `kind` JSON object, which no supported
Asterisk acts on: measured on 22.10.1, 23.4.1, 22.12.0, 23.6.0 and 24.0.0 (release candidates for the last three),
in both control-message formats, a mark sent with `SendMarkAsync` was never answered. The session now writes the two
commands Asterisk acts on, in the format its first `MEDIA_START` arrived in: `MARK_MEDIA` in plain text or JSON, and
`SET_MEDIA_DIRECTION` in JSON, the only format Asterisk accepts it in. `SendSetMediaDirectionAsync` throws
`InvalidOperationException` on a plain-text connection instead of writing JSON Asterisk ignored. Before the
connection's `MEDIA_START` has been read (`MediaStart` is `null`: a stream announced under
`MediaStartTimeout = TimeSpan.Zero`, or before a late first frame) `SendMarkAsync` and `SendSetMediaDirectionAsync`
throw `InvalidOperationException` instead of writing a command in a guessed format — a plain-text command on a JSON
connection was answered `ERROR Unable to parse JSON command` and dropped on every version measured, and a JSON one on
a plain-text connection was ignored without a reply. `SendMarkAsync` refuses, with `ArgumentOutOfRangeException`
before anything is written, a mark whose command would exceed the 128 bytes Asterisk reads from a text frame
(`ChanWebSocketControlMessageSerializer.MaxCommandBytes`; 117 bytes of mark in plain text, 84 in JSON before escaping)
— such a frame was dropped without a reply on every version measured in both formats, so every mark that is written
is answered: by `MEDIA_MARK_PROCESSED` when it reaches playback, or by the typed `ERROR` in passthrough mode
(22.10.1, 23.4.1) or while the media direction is `in`. The serializer writes through `Serialize(message, format)` /
`SerializeToUtf8Bytes(message, format)`; the format-less overloads write the JSON form. It throws
`NotSupportedException` for a record Asterisk sends (`ChanWebSocketDtmf`, `ChanWebSocketMediaXon`, …) and for
`ChanWebSocketSetMediaDirection` in plain text; to log a received record, use its `ToString()`. `Deserialize` reads a
text frame as Asterisk sends it, in either format, into the typed record or the generic record, and no longer reads
2.8.x's `kind` JSON (that input is now the generic record). Labelled breaking because the serializer's output
changes and three calls now throw where 2.8.x wrote a command Asterisk ignored. The migration guide has the section
([chan_websocket control messages are read and written as Asterisk sends them](docs/guides/migration-2.9.0.md#chan_websocket-control-messages-are-read-and-written-as-asterisk-sends-them)).

### Fixed — BREAKING: `SendXonAsync`, `SendXoffAsync` and three chan_websocket members Asterisk never sends warn `VSDK0004` (#485)

Five members of the chan_websocket surface have no counterpart on the wire, so each is now `[Obsolete]` with
diagnostic id `VSDK0004`, a warning whose message names what to use instead: `IChanWebSocketSession.SendXonAsync` and
`SendXoffAsync` (Asterisk has no XON/XOFF command in any spelling; flow control is Asterisk's to send, as
`ChanWebSocketMediaXoff` / `ChanWebSocketMediaXon` on `ControlMessages`), `ChanWebSocketHangup` (never published:
Asterisk ends a call with a WebSocket close frame, read the ending on `IAudioStream.StateChanges`),
`ChanWebSocketMediaBuffering` (never published: no message reports a buffer fill) and `ChanWebSocketDtmf.DurationMs`
(always 0: `DTMF_END` carries the digit and the channel id only; the duration is on the bridged peer's ARI
`ChannelDtmfReceivedEvent` or AMI `DtmfEndEvent`). Nothing is removed and a binary built against an earlier release
keeps running. `SendXonAsync` and `SendXoffAsync` throw `NotSupportedException` when called, where 2.8.x wrote
`{"kind":"media_xon"}` / `{"kind":"media_xoff"}` that every version measured answered `command unknown`. The
`asterisk.dtmf.duration_ms` trace tag, always 0, is gone. Labelled breaking because a build with
`TreatWarningsAsErrors` that uses one of the five fails with `error VSDK0004`; move to the replacement, or add
`VSDK0004` to `NoWarn` to silence this deprecation alone. A `JsonSerializerContext` of your own that lists
`ChanWebSocketDtmf`, `ChanWebSocketHangup` or `ChanWebSocketMediaBuffering` gets `VSDK0004` in its generated metadata
too, where no pragma can go; `<NoWarn>$(NoWarn);VSDK0004</NoWarn>` is the remedy there. The migration guide has the
section
([`SendXonAsync`, `SendXoffAsync` and three chan_websocket members warn `VSDK0004`](docs/guides/migration-2.9.0.md#sendxonasync-sendxoffasync-and-three-chan_websocket-members-warn-vsdk0004)).

### Fixed: `ControlMessages` delivers the chan_websocket messages it documents, in the format Asterisk sends them (#485)

`IChanWebSocketSession.ControlMessages` read only a JSON shape no Asterisk sends, so it stayed silent. It now reads
each control message in the format the connection uses — plain-text lines, Asterisk's default, or JSON objects with
`f(json)` or `control_message_format = json` — and publishes `ChanWebSocketDtmf`, `ChanWebSocketMediaXoff`,
`ChanWebSocketMediaXon` and `ChanWebSocketMediaMarkProcessed` with the values Asterisk sent, the new
`ChanWebSocketError` for an `ERROR` reply, and `ChanWebSocketUnknownMessage` for a message the SDK does not model. A
JSON value the reader cannot read is published as the generic record and the call goes on. The connection's
`MEDIA_START` is stream state, never a control message: it fills `IChanWebSocketSession.MediaStart` before the stream
is announced, and a later one changes nothing. `asterisk.media.started` is traced once, for the `MEDIA_START` that
fills `MediaStart`, tagged `channel.id`, `media.codec` and `media.sample_rate`; the 1.13.0 entry promised it, and it
never fired for a frame Asterisk sent. Its `media.channels` tag, always 1, is gone. Verified against frames captured
from Asterisk 22.10.1, 23.4.1, 22.12.0, 23.6.0 and 24.0.0 (release candidates for the last three).

### Added: chan_websocket's `MEDIA_START` fields, the call on each inbound record, and the format commands are written in (#485)

`IChanWebSocketSession.MediaStart` (a default interface member, `null` until the connection's first `MEDIA_START` is
read); the wire's fields as `init` members of `ChanWebSocketMediaStart` — `ChannelId`, `ConnectionId`, `Channel`,
`OptimalFrameSize`, `Ptime`, `Passthrough`, `Unbuffered`, `ChannelVariables` (JSON only: the channel's variables,
including those inherited from the dialplan, `null` in plain text) and `ControlMessageFormat`, the format the
connection's first `MEDIA_START` arrived in and the one every command is written in; `ChannelId` on
`ChanWebSocketDtmf`, `ChanWebSocketMediaXoff`, `ChanWebSocketMediaXon` and `ChanWebSocketMediaMarkProcessed` (`null`
on a plain-text connection); `ChanWebSocketUnknownMessage`; `ChanWebSocketError`;
`ChanWebSocketControlMessageFormat` (`PlainText`, `Json`) and the `ChanWebSocketControlMessageSerializer.Serialize` /
`SerializeToUtf8Bytes` overloads that take it; and `ChanWebSocketControlMessageSerializer.MaxCommandBytes` (128).

### Fixed — BREAKING: a Deepgram message the recognizer cannot read no longer ends the recognition (#482)

`SpeechRecognizer.StreamAsync` documents three exceptions — `SpeechProviderFailureException`,
`SpeechProviderEmptyResultException` and `OperationCanceledException` — and the Deepgram recognizer let a fourth
escape: it parsed each WebSocket read as a whole message, so a message Deepgram sent in fragments, one larger than the
64 KiB receive buffer, or one it could not read ended the recognition with a `JsonException`. Behind `VoiceAiPipeline`
that was a failed transcription and the caller's turn left unanswered. The recognizer now assembles each message
before it reads it, so a fragmented or large transcript arrives whole. A message it still cannot read whose top-level
`type` is `"Error"` ends the recognition with `SpeechProviderFailureException` (`Signal` = `ErrorFrame`, `Code` null),
as a readable error message does, carrying the raw text Deepgram sent; any other unreadable message is skipped and
counted on `stt.frames.unparseable` (meter `Verbara.Sdk.VoiceAi.Stt`, tagged `voiceai.provider`), and the results
around it are delivered. A partial message left behind by a close, a fault, a cancellation or the end-of-input bound is
discarded. Request serialization is unchanged and no signature changes. Labelled breaking because code that caught
`JsonException` from `StreamAsync` no longer receives one; catch `SpeechProviderFailureException`. The migration guide
has the section
([A Deepgram message the recognizer cannot read no longer ends the recognition](docs/guides/migration-2.9.0.md#a-deepgram-message-the-recognizer-cannot-read-no-longer-ends-the-recognition)).

### Changed — BREAKING: an OpenAI Realtime event whose JSON the bridge cannot decode no longer ends the call (#482)

The OpenAI Realtime bridge decoded each vendor event with nothing around the decode, so one event whose JSON it could
not decode (a member of the wrong type) ended the conversation while the caller was on the line: the session counted
in `openai_realtime.sessions.failed`, and under the session broker the caller was hung up. The call now goes on. An
`error` event whose JSON cannot be decoded is published as one `RealtimeErrorEvent` whose `Message` is the raw frame,
with the same Error-level log line a decoded one gets, and is not counted as a failure. Any other such event is
skipped, logged once at Warning and counted on `openai_realtime.frames.unparseable` (meter
`Verbara.Sdk.VoiceAi.OpenAiRealtime`, tagged `voiceai.provider`); an undecodable function call runs no function and
sends no answer. An event that decodes but whose handling fails — an `Events` subscriber that throws, or an audio
delta whose `delta` is not valid base64 — still ends the session. (2.10.0: the base64 half no longer holds — such a delta is skipped and counted; see the 2.10.0 entry.) Request serialization is unchanged and no signature
changes. Labelled breaking because `openai_realtime.sessions.failed` stops counting sessions that ended on an
undecodable event, and `RealtimeErrorEvent.Message` can now be the whole frame rather than OpenAI's `error.message`.
The bridge's README (*When the conversation ends*) and the migration guide have the section
([An OpenAI Realtime event whose JSON the bridge cannot decode no longer ends the call](docs/guides/migration-2.9.0.md#an-openai-realtime-event-whose-json-the-bridge-cannot-decode-no-longer-ends-the-call)).

### Changed — BREAKING: a WebSocket audio stream is keyed by the call its `MEDIA_START` names (#481)

`WebSocketAudioServer` now keys each stream by the `channel_id` of the `MEDIA_START` text frame Asterisk's
chan_websocket sends first, instead of by the last segment of the upgrade path. Every call through one
`websocket_client` connection upgrades on the same path, so up to 2.8.x concurrent calls shared one key and
`GetStream(channel.Id)` found none of them. Measured on Asterisk 22.10.1, 23.4.1, 22.12.0, 23.6.0 and 24.0.0
(release candidates for the last three): `MEDIA_START` is the first frame and carries the WebSocket channel's id on
every connection. A connection whose first frame is not a `MEDIA_START`, or that sends nothing within
`MediaStartTimeout`, is announced under its path segment as before; a connection that names its call holds the key
over one that only presents the same value as its path segment. For `Dial(WebSocket/…)` the key is the WebSocket
channel's id, not the caller's. The [migration guide](docs/guides/migration-2.9.0.md#a-websocket-stream-is-found-by-the-call-it-names)
has the section.

### Added: `AudioServerOptions.MediaStartTimeout` (#481)

How long a WebSocket connection may take to send its first frame before it is announced under its path segment.
Default 2 s (with up to 500 calls starting at once, the slowest `MEDIA_START` measured arrived 21.6 ms after the upgrade request). `TimeSpan.Zero` waits
for nothing and keeps 2.8.x's path-segment key. `StartAsync` throws `ArgumentOutOfRangeException` for a negative or
infinite value, or one longer than a timer can be armed for.

### Fixed: the WebSocket upgrade selects the `media` subprotocol, and the lookup contract says what keys a stream (#481)

The 101 response now carries `Sec-WebSocket-Protocol: media` when the client offers it; a client that offers nothing
gets no header, as before (every Asterisk version measured accepted either). The doc comments of
`IAudioServer.GetStream`, `IAudioStream.ChannelId`, `CompositeAudioServer` and `ExternalMediaActivity`, and the
[externalMedia migration guide](docs/guides/externalmedia-channel-id-migration.md), now say what keys a WebSocket stream
(the literal `channel_id`, compared ordinally) and that the aggregate's `null` means no server holds that key.
`WebSocketMediaExample` configures a `websocket_client` entry and reaches it with `Dial(WebSocket/…)` or
`externalMedia`, instead of the nonexistent `WebSocket()` application.

### Documentation: the README licence section opens with the canonical sentence, and names open-core only with its commercial overlays (#478)

The licence section of `README.md`, which nuget.org shows, now opens with the sentence "Verbara is omnichannel
contact-center software, licensed for each company to install and operate on its own infrastructure.", followed by
"Open-core: auditable engine and commercial overlays, no per-minute fees." and "This repository is its open-source
base SDK (MIT)." The word "open-core" no longer precedes the sentence without the commercial overlays beside it.
No code, package or API changes.

### Documentation: the READMEs say Verbara is software each company installs and operates itself (#468)

Verbara runs no hosted service. The licence section of `README.md`, which nuget.org shows, and
the Enterprise Extension section of `docs/README-commercial.md` now carry the sentence "Verbara is omnichannel
contact-center software, licensed for each company to install and operate on its own infrastructure.", and
`docs/README-commercial.md` addresses "ISVs and software vendors" instead of "ISVs and SaaS providers". No code,
package or API changes.

### Fixed — BREAKING: `StatusEvent` carries the state and caller Asterisk sends, and six members it never sends warn `VSDK0002` (#460)

`StatusEvent` gains `ChannelState`, `ChannelStateDesc`, `CallerIdNum` and `CallerIdName`, bound to the
`ChannelState`, `ChannelStateDesc`, `CallerIDNum` and `CallerIDName` headers that every supported Asterisk sends on a
`Status` frame. Six members name headers no supported version sends there (0 of 24 captured frames, Asterisk 18.26.4,
20.20.1, 22.9.0 and 23.4.1), so they were always null: `State`, `CallerId`, `Account`, `BridgedChannel`, `Link` and
`BridgedUniqueId` are now `[Obsolete]` with diagnostic id `VSDK0002`, a warning whose message names the replacement
(`ChannelStateDesc`/`ChannelState`, `CallerIdNum`/`CallerIdName`, `AccountCode`, and `BridgeId` for the last three).
Nothing is removed, no removal release is promised, and a binary built against an earlier release keeps running: the
six read null as they always did. `Extension` now reads the `Exten` header, so it carries the channel's extension
instead of null (an empty `Exten` reads `""`); the binding lives in `Verbara.Sdk.Ami`, so a program compiled against
an earlier release gets it too. Labelled breaking because a build with `TreatWarningsAsErrors` that reads one of the
six fails with `error VSDK0002`; read the replacement, or add `VSDK0002` to `NoWarn` to silence this deprecation alone.
[`asterisk-version-compatibility.md`](docs/guides/asterisk-version-compatibility.md#statusevent-members-no-supported-version-sends)
lists them, and the migration guide has the section.

### Fixed: a load carries each channel's extension and dialplan priority (#460)

The initial state load and every reconnect reload of `VerbaraServer` admitted each channel with `Extension` null and
`Priority` 1, because they read the always-null typed `Extension` and never read `Priority`. They now read the `Exten`
and `Priority` headers `Status` reports; an empty `Exten` stays empty, and an absent or unreadable priority is 1, as a
live admission does. A channel the table already holds keeps the position it was admitted with.

### Changed — BREAKING: a lost AMI connection logs in again while its buffered events are still being delivered (#463)

With `AutoReconnect` on, the reconnect loop no longer waits for the lost session's buffered events to be delivered
before it redials. It logs in again after the backoff, whatever your handlers cost, and reads the new session's
events into a buffer of their own. Up to 2.8.x the redial came buffer × handler time after the loss (20 events at
250 ms: about 5.3 s), and nothing read what Asterisk sent in the meantime. Nothing is discarded and the order is
kept: every event of the lost session is delivered first, then the new session's, one at a time. If that delivery
fills the new buffer, what it refuses is counted `reason=buffer_full`, like any full buffer. Labelled breaking for
what a handler sees while the lost session's events are still being delivered:

- `State` already reads `Connected` (and `StateChanged` has reported it), and an action sent from a handler of one of
  those events goes out on the new session, where it used to fail as not connected.
- `Reconnected` still comes after the lost session's last event, and only for a session that is still the current
  one when it is delivered. A redialled session lost again before then reports no `Reconnected`; it is logged at
  Debug, `[AMI] Reconnected not delivered: session <n> is no longer current`, and the session that replaces it
  reports one. `ConnectionLost` is still raised once per outage, before it, so two losses close together report one
  `Reconnected`.
- The 2.7.0 wording "delivered, in order, before the redial or `Disconnected`" is withdrawn. They are delivered before
  `Reconnected` or `Disconnected`.
- Your ending during that delivery stops every buffer after the event in progress, and each released buffer reports
  its own remainder: two `[AMI_EVENT] Discarded on caller ending` Warnings and two `reason=caller_ending`
  measurements on `ami.events.dropped`, whose counts add up to the undelivered events.
- `ami.event_pump.pending` sums every buffer still being delivered, so it can read above `EventPumpCapacity` during
  the overlap. One Information line marks a login that lands before the delivery is over, and one Debug line its end.
- The Hosting reconciliation sweep skips a verification while a reconnect of the server is pending (the redialled
  session has not finished handling `Reconnected`), reported as `verification=skipped:reconnect-pending`. The reload
  after the reconnect covers it.

A loss without `AutoReconnect` and your own `ConnectAsync` are unchanged. No public type or member changed; the
`IAmiConnection.Reconnected` documentation says when it is raised. The migration guide has the section.

### Fixed — BREAKING: a start cut short while your own `ConnectAsync` reconnects throws (#457)

Over an `AmiConnection`, a `VerbaraServer.StartAsync` whose load stops on a `Connecting` or `Connected` state that
your own `ConnectAsync` wrote now throws `AmiNotConnectedException`. It used to return as if a reconnect would reload
Live, but a connect you make yourself raises no `Reconnected`, so nothing reloaded and the tables kept what they held
at the loss. Call `RequestInitialStateAsync` once your `ConnectAsync` has returned. A start cut short while the
connection's own reconnect loop runs still returns, logs a Warning, and is reloaded by that reconnect.

### Fixed — BREAKING: Live's queue counters count each visit once across reconnects, and each managed removal as left (#457)

A reload reconciles Live's queue table against `QueueStatus` instead of clearing it and adding every caller again.
`live.queue.calls.joined` used to count a caller who was still waiting once more on every reconnect; a held caller
now keeps its `JoinedAt` and reported wait and is not counted again. A repeated live join for a caller already held
keeps the stored entry and is not counted either; its `CallerJoined` carries the reported entry. A newly listed
caller is dated at the instant its row was read, so buffering the answer adds no delay to `JoinedAt` or to the
session visit's start. `live.queue.calls.left` now also counts the callers the SDK removes without a reported leave:
a caller a completed reload no longer lists, the callers of a queue the listing no longer reports or that
`RemoveQueue` removes, a caller whose channel a reconciliation removed, and a caller displaced by a join of another
call under the same channel name. Those removals record no `live.queue.wait_time` sample. For the transitions the SDK
makes, `live.queue.calls.joined − live.queue.calls.left` equals the callers held, per process and summed over every
`VerbaraServer` (the instruments carry no server tag); `QueueManager.Clear()` and direct edits of the exposed
collections are outside that, and `Clear()` still removes without counting. Labelled breaking because both published
numbers change meaning: after a reconnect a dashboard of `joined` reads lower and one of `left` higher than before.
For the callers waiting now, read `AsteriskQueue.Entries`.

### Changed — BREAKING: `BridgeCount` counts the bridges inserted since the start (#457)

`BridgeManager.BridgeCount` counted the bridges created since the last `Clear()`, and a reconnect cleared the table.
It now counts every bridge inserted since the manager was created or last cleared, whether by a live `BridgeCreate`
or by a listing; a reconnect no longer resets it. `live.bridges.created` advances for each insertion, the initial
load's included, and `live.bridges.destroyed` for an observed or reconciled removal; a bridge already held advances
neither. A live `BridgeCreate` for a bridge first admitted from a listing raises `BridgeCreated` once without
counting it again. `ActiveBridgeCount` counts the bridges held now, conference and holding bridges included.

### Changed — BREAKING: a reload announces on `CallerLeft` and `UserLeft` the callers and participants it finds gone (#457)

A caller removed from Live's queue table by a completed reload or a channel reconciliation, or displaced by a join of
another call under its channel name, raises `QueueManager.CallerLeft` once. A conference participant absent from a
completed conference listing raises `MeetMeManager.UserLeft` once, whether its room is still listed or not, as an
observed room end already did. Before, a reconnect cleared both tables without either event, and code that reset its
own state on reconnect kept it consistent that way; now the participants and callers that survive the outage are kept
and no `UserJoined` or `CallerJoined` is raised for them again, so code that resets on reconnect loses them. Track the
leaves instead. A handler cannot tell one of these leaves from a reported one. `RemoveQueue` counts its callers as
left but raises no `CallerLeft`.

### Fixed: a reload no longer ends a call whose hangup the SDK had already received (#457)

Over an `AmiConnection`, every completed listing a load uses — channels (`Status`), bridges (`BridgeList`),
conference rooms (`ConfbridgeListRooms` and `ConfbridgeList`, an answer of `No active conferences.` included) and
queues (`QueueStatus`) — now waits until the events received before it completed have reached the event handlers.
The sweep's `VerbaraServer.ReconcileChannelsAsync` waits too. A queued `Hangup` ends its call with Asterisk's cause,
where a snapshot used to end it first with `cause` = `reload` and no `HangupCause`. The wait is bounded at 10 s per
load: past it, the load admits what the listings add, removes and ends nothing, logs `[LIVE] <List> barrier ran out
after 10 s` at Warning, tags its activity `live.reconcile.deferred`, and runs one full reload once the handlers have
caught up (the sweep schedules none). A reconciliation started from inside an event handler does not wait. Another
`IAmiConnection` has no dispatch order to wait on and keeps the old behaviour. A `Hangup` that Asterisk writes after
it answered `Status` without that channel can still follow a `reload` ending: the marker means no hangup was seen
before the call ended. Queue snapshot joins reach Sessions after the live joins received before them, so a caller
gets one visit, one offer and no false abandon. `RequestInitialStateAsync`, `StartAsync` and `ReconcileChannelsAsync`
throw `OperationCanceledException` when the server is disposed during that wait.

### Fixed: a reconnect restores the bridges and conference rooms Asterisk still holds (#457)

A reconnect cleared the bridge and conference tables and loaded neither again. After a completed `Status`, a load now
asks `BridgeList` and reconciles the bridge table, taking each channel's membership from the `BridgeID` that `Status`
reports, then asks `ConfbridgeListRooms` and one `ConfbridgeList` per room and reconciles the conference table.
Entries admitted from a listing raise no `BridgeCreated`, `ChannelEntered` or `UserJoined`, and membership a listing
corrects on a held bridge raises no `ChannelEntered` or `ChannelLeft`. A listing that proves a bridge gone raises
`BridgeDestroyed`. A listed participant whose muted or talking state differs raises `UserStateChanged`; an older row
never reverses a newer live report. A refused or interrupted listing leaves what is held in place; when `Status` is
refused, bridges and rooms are neither asked nor changed. The conference listings need `reporting` in the AMI user's
`write`: a refusal keeps the held rooms, is logged once per AMI session at Warning, and makes Asterisk raise one
`RequestNotAllowed` security event per refused listing. The agents table is still cleared and loaded again.

### Changed: Live's channel events are raised outside the channel table's locks, in change order (#462)

`ChannelManager` raises `ChannelAdded`, `ChannelRemoved`, `ChannelStateChanged`, `ChannelDialBegin`, `ChannelDialEnd`,
`ChannelHeld` and `ChannelUnheld` with none of its locks held, also when a reload's reconciliation raises them, under
the rules the queue and conference events already follow. A handler may call into the manager, on its own thread or
by waiting for another thread that does, where such a wait could deadlock before. A call a handler makes is reported
after the handler and the event's other subscribers return, no longer nested inside it. Each channel's admission is
reported before its later changes and its removal. An event waits up to one second for the earlier ones; a handler
that runs longer lets the events of other threads go alongside it. A handler that throws no longer keeps the
notifications queued behind it from being raised. The event arguments are still the live channel objects, so a
handler can read a newer value than the change it reports, such as `State == Down` for a channel another thread has
hung up; a reload's session for an answered channel still starts `Connected`. No public signature changes. The full
rules, including when a notification is raised on another call's thread, are in the troubleshooting guide.

### Changed: Live's queue and conference events are raised outside the managers' locks, one at a time in change order (#457)

`QueueManager` and `MeetMeManager` raise their events with none of their locks held, so a handler may call into the
manager, on its own thread or by waiting for another thread that does. Each manager raises its events one at a time
in the order of the changes, and a call raises its own events before it returns. A call a handler makes into the same
manager is reported after the handler and the event's other subscribers return, no longer nested inside it. An event
waits up to one second for the earlier ones of its manager; a handler that runs longer lets the events of other
threads go alongside it. A handler that throws no longer keeps the events queued behind it from being raised; the first
exception is rethrown from the call that made the change. A handler must not block on another event of the same manager caused by
its own calls. The full rules are in the troubleshooting guide.

### Added: the server pool announces each server that joins or leaves it (#477)

`VerbaraServerPool` gains `ServerAdded` and `ServerRemoved`, both `Action<string, VerbaraServer>`. `ServerAdded` is
raised once a server has started and is still the instance the pool holds under its id. `ServerRemoved` is raised for
every server that leaves the pool, including one whose start failed, before it is disposed; for one id, the old
instance's removal is raised before its replacement's addition. Both are raised synchronously, one at a time, under the
pool's membership lock, and disposal runs outside it. A handler that calls `AddServerAsync`, `AddExistingServer`,
`RemoveServerAsync` or `DisposeAsync` gets `InvalidOperationException` and the pool does not change: schedule such a
change off the notifying thread. A handler that throws is logged once at Warning with its exception, and the other
handlers still run. `docs/guides/follow-server-pool.md` shows how to follow a pool that already has servers: subscribe
under your own lock, walk `Servers`, and install for an instance only while the pool still holds it.

### Changed — BREAKING: a server pool refuses an empty or reserved server id (#477)

`VerbaraServerPool.AddServerAsync` and `AddExistingServer` throw `ArgumentException` for a null, empty or white-space
id and for the reserved id `status-refused`. `AddServerAsync` throws before it connects. These ids used to be accepted.
See the 2.9.0 migration guide.

### Added: the sessions registrations bind a `Sessions` configuration section (#477)

`AddVerbaraSessions`, `AddVerbaraSessionsBuilder`, `AddVerbaraSessionsMultiServer` and
`AddVerbaraSessionsMultiServerBuilder` each gain an overload taking an `IConfiguration`, plus an optional
`Action<SessionOptions>` that runs after binding. The overload binds the `Sessions` section with the configuration
binding source generator, so it is safe under Native AOT. A configured context list replaces its default; an absent
list or section keeps the defaults. A malformed value throws `InvalidOperationException` naming its key when the
options are resolved, and the existing start-up validation still applies. Existing calls, with a delegate or a literal
`null`, keep binding to the old overloads.

### Fixed: a call that rings before it is dialed records its ring (#475)

An AMI `Originate`'s `DialBegin` names the originated leg and no calling channel, so the call never leaves `Created`,
and the `Newstate: Ringing` that follows used to be dropped: the call ended with `CallSession.RingingAt` null and no
`Ringing` entry in its audit trail, on Asterisk 20, 22 and 23. A `Ringing` reported while the call is `Created` is
now recorded: `RingingAt` is set to when the SDK observed the first such ring, `CallSession.Events` gains one
`Ringing` entry naming the leg that rang, and the call is handed to the session store. The call stays `Created`:
its state trail, transitions, domain events, `SessionMetrics` and what the reconciliation sweep does with it are
unchanged, and a `DialBegin` that follows still moves it to `Dialing`. `ChannelState.Ring`, the state a leg is
created in while Asterisk receives it, records nothing. `RingingAt` therefore means "the first ring the SDK
observed", not "the call passed through `Ringing`". No public API changes.

### Added: a server removed for good can let go of its calls without ending them (#464)

`CallSessionManager` and `ICallSessionManager` gain `DetachFromServer(serverId, DetachedCalls calls)`.
`DetachedCalls.Keep` does what `DetachFromServer(serverId)` does: it unsubscribes the server and keeps its calls, which
stay in `ActiveSessions`, keep `sessions.active` up and are counted `serverless` by a multi-server host's sweep on every
tick. `DetachedCalls.Release` detaches and then lets go of every call held under that id that has not ended, without
ending it: its state, legs and timestamps stay as they were, and no `CallEndedEvent`, completion, failure or duration
is recorded. Each released call leaves every lookup (session id, `linkedid`, channel id, bridge id), `ActiveSessions`,
`sessions.active` and the default in-memory store, and the overload returns the released calls. Calls that already
ended are left to their retention, and a Redis or Postgres store keeps a released call's row as it keeps any other.
The release also works on an id that is no longer attached, so a host that detached with `Keep` can release later. The
interface member has a default implementation that detaches and releases nothing, so an existing implementation keeps
compiling and behaving as before.

Each released call raises one `CallReleasedEvent` (`SessionId`, `ServerId`, `Timestamp`, `LinkedId`, `TenantId`) under
the call's lock while `GetById` still finds it. It is the last notification for that call object, except for a
wrap-up already open at the release, whose one `CallWrapUpEvent` may follow it. It is not an ending and does not retire
the session id: a reconstruction may later register a new call under it. `sessions.released_on_detach` (meter
`Verbara.Sdk.Sessions`, tagged `server.id`) counts the released calls, and each release logs one Information entry
naming the server and the count. `IQueueSessionTracker` closes a released caller's visit: the caller no longer counts in
`CallsWaiting` and is counted neither answered nor abandoned. `IAgentSessionTracker` drops the released call from the
agent whose current call it was and keeps the agent's state, counting nothing, so such an agent can read `OnCall` with
no current call. The released call's connected agent legs leave the wrap-up bookkeeping without opening a wrap-up, so
the agent's next call opens one as before.

The release first closes the server's attachment and waits at most 5 s for that attachment's handlers already running,
so a hangup being handled ends its call and an arrival being handled opens a call that is released with the others. It
then waits at most 1 s for each call's lock. A call it cannot lock is skipped: the call stays held, is not notified or
returned, and a later release of the id takes it. Either limit expiring logs one Error entry naming the server, the
handlers still in flight and the skipped session ids. The limits bound only the engine's own waits: `CallReleasedEvent`
subscribers run on the releasing thread with the call's lock held, so a subscriber that blocks holds the release.
An attach or a second release of the same id waits for a release in progress. A release requested from inside any of
the session engine's notifications, and an attach that would have to wait for one, throws `InvalidOperationException`
and changes nothing: handle it in the subscriber and ask from another thread. `Keep` and the one-argument detach never
wait. Apart from the change below, nothing changes for a caller that does not pass `Release`. The Sessions README
section "A server that leaves for good" has the details, and the multi-server checklist of the call-session ending
migration guide says when to keep the calls and when to release them.

### Changed: `CallStartedEvent` and `CallQueuedEvent` are raised under the call's lock (#464)

Like the session manager's other notifications of a call (a wrap-up's close aside), `CallStartedEvent` and
`CallQueuedEvent` are now raised with the call's lock held, after a check that the manager still holds the call, so
`CallReleasedEvent` is the last notification of a released call. A handler of either now runs with that lock held and
must not wait for another thread that works on the same call. Every index write for a call now happens under its lock
after the same check, so a hangup, queue join or late leg handled for a call the manager no longer holds records
nothing on it. `RegisterReconstructedSession` now refuses a session id another call holds, whatever its `linkedid`;
before, a new `linkedid` was accepted.

### Added: each queue can set its own wrap-up length (#449)

A host whose queues do not share one wrap-up length registers an `IWrapUpDurationProvider` (one singleton in the
service container; a host that builds `CallSessionManager` itself passes it to the new constructor). The session
manager asks it, with the id the server was attached under and the queue named by the member's `AgentComplete`, each
time that `AgentComplete` opens a wrap-up, and runs the wrap-up for the length it returns.
`SessionOptions.WrapUpDuration` stays the fallback, for a `null` answer, and the value of a wrap-up opened by the
call's end, which never asks the provider. An answer it cannot use (negative, above 4,294,967,294 ms, or an
exception) falls back to `WrapUpDuration` with a Warning; an answer above `CompletedRetention` is used and reported at
Warning; a provider that takes over a second to answer is reported, and a wrap-up never reports more than the
duration that applied to it. Each Warning is logged once per server, queue and kind. The provider runs on the AMI
event thread and must answer from memory. A host that registers no provider sees no change beyond the lines added
under the `CallWrapUpEvent` entry.

### Added: one migration guide for 2.9.0 (#446)

[`docs/guides/migration-2.9.0.md`](docs/guides/migration-2.9.0.md) has one section per breaking entry of 2.9.0,
ordered by package, each saying what changed, who it reaches and what to do, with code where a change is needed and
a link to the longer guide where one exists. Its C# snippets are compiled by the documentation snippet tests.

### Added: an AMI capture on a new Asterisk build is one command (#445)

`scripts/capture-ami-recording.py` starts one throwaway Asterisk from an image pinned by digest, drives a fixed
workload through a raw TCP tap, and writes a reduced recording under `Recordings/` with a provenance sidecar. The
recording names its build in its own bytes (a first `UserEvent: CaptureProvenance` with `asterisk -V` and the image
reference), and markers attribute every frame to its step. The driver refuses an image whose id is not the digest it
was given. The reduction keeps whole frames byte-exact, fills UUIDs and addresses, and refuses a file over 256 KiB,
one that still holds the run's manager secret, or one the recording redaction check rejects; the same tap always
reduces to the same bytes. Its tests run in the always-run `Coverage Script Tests` job. No package changes.

### Changed — BREAKING: types of dead Asterisk modules are deprecated with `VSDK0005` (#436, #439)

Forty-nine types and one member are now `[Obsolete]` with diagnostic id `VSDK0005`, as a warning, never an error.
Each reaches only an Asterisk module that is gone or deprecated upstream, a module its publisher discontinued, or a
wire name Asterisk renamed or removed in version 10 or 12:

- **chan_sip** (removed in Asterisk 21): `SipPeersAction`, `SipShowPeerAction`, `SipShowRegistryAction`,
  `SipNotifyAction`, `SipShowPeerResponse`, `ChannelReloadEvent`.
- **res_monitor** (removed in Asterisk 21): `MonitorAction`, `StopMonitorAction`, `ChangeMonitorAction`,
  `PauseMonitorAction`, `UnpauseMonitorAction`.
- **app_meetme** (deprecated since Asterisk 19, not built by default): `MeetMeMuteAction`, `MeetMeUnmuteAction`,
  `MeetMeEventBase`, `MeetmeCompatibility`, `MeetmeCommand` (`Verbara.Sdk.Agi`) and the member
  `MeetmeActivity.UseConfBridge` (`Verbara.Sdk.Activities`).
- **Skype for Asterisk** (discontinued in 2011): the eight `Skype*` actions, `SkypeBuddyResponse`,
  `SkypeLicenseStatusResponse`.
- **Zaptel action names** (renamed `DAHDI*` in Asterisk 1.6): the seven `Zap*` actions.
- **chan_agent and app_setcdruserfield**: `AgentCallbackLoginAction`, `AgentCallbackLoginEvent`,
  `AgentCallbackLogoffEvent`, `SetCdrUserFieldAction`.
- **Event names Asterisk 10 or 12 renamed or removed**: `QueueMemberPausedEvent`, `MusicOnHoldEvent`,
  `FaxReceivedEvent`, `DtmfEvent`, `TransferEvent`, `ChannelUpdateEvent`, `JabberEventEvent`, `AgiExecEvent`,
  `AsyncAgiEvent`, `SendFaxStatusEvent`, `BridgeExecEvent`, `ModuleLoadReportEvent`.

Nothing changes at run time: every marked action is still sent, every marked response and event is still parsed,
and each wire name maps to the same type as in 2.8.0. Only the compiler output changes. A consumer that builds with
`TreatWarningsAsErrors` and names one of these symbols gets `error VSDK0005`, and can silence exactly this with
`<NoWarn>$(NoWarn);VSDK0005</NoWarn>` without hiding other obsolete warnings. The marked symbols are removed in
2.10.0. The warning's link opens
[the replacement for each symbol](docs/guides/obsolete-ami-events-removal-migration.md#vsdk0005).
`MeetmeActivity`, the `VerbaraServer.MeetMe` types, `QueueMemberPauseEvent` and the fax-license types are not
deprecated.

### Changed: a dropped copy of an answer an action received no longer counts as a lost event (#466)

When the AMI event buffer is full and refuses an event that an action the SDK sent had already received in its
answer (a list entry such as a `Status` row, a `…Complete` event, or an asynchronous `OriginateResponse`), the
refusal no longer counts as a lost event. `ami.events.dropped` (`reason=buffer_full`) still counts every refused
event, so no number an operator reads changes. The visible effect is in Sessions' queue accounting: a caller who
leaves a queue by pressing a key while an overflow dropped only such copies is counted as a key exit (offered,
neither answered nor abandoned) instead of abandoned, so `QueueSession.CallsAbandoned` and `AbandonRate` read lower
in that case. A dropped copy of `DeviceStateChange`, `PresenceStateChange` or `ExtensionStatus` still counts as
lost, because those types are also read as unsolicited state events. An event no action received, and a
reconnect, still count as a possible loss, so a lost abandon report is still counted abandoned. No public member
changed.

### Changed: a full AMI event buffer logs one Warning per overflow episode, not one per event (#466)

The first event a full buffer refuses is logged as before, `[AMI_EVENT] Dropped: event_type=<type>
channel=<channel>` at Warning; every later refusal of the same episode logs that line at Debug. When the buffer
accepts an event again, or is released while an episode is open (the session is lost, or your `DisposeAsync` or
`DisconnectAsync` ends the connection), one Warning reports the episode: `[AMI_EVENT] Dropped <n> events while the
buffer was full (<ms> ms)`. An overflow of 20,000 events used to write 20,000 Warning lines on the reader thread;
it now writes two. `ami.events.dropped` still counts every refused event. An alert or a log query that counts
`[AMI_EVENT] Dropped` lines now counts episodes: sum the count on the summary lines, or read the counter.
`[AMI_EVENT] Discarded on caller ending` is unchanged. The
[troubleshooting guide](docs/guides/troubleshooting.md#events-dropped-ami) has the log shape.

### Fixed: an AMI message cut short by the end of the stream is no longer delivered (#466)

When the AMI connection closed in the middle of a message, the reader returned the fields read so far as a
message, so a truncated event (a `Hangup` with only some of its fields, for instance) reached the handlers. The
fragment is now discarded and logged once at Debug, `[AMI] Discarded a message cut by the end of the stream:
type=<type> fields=<n>`; messages that ended before the close are delivered as before.
`AmiProtocolReader.ReadMessageAsync` (namespace `Verbara.Sdk.Ami.Internal`) now returns null at such an end of
stream instead of the partial message.

### Fixed: the guides say when a call whose `Hangup` was dropped can be verified, and how to reconcile without Hosting (#466)

The reconciliation sweep does not verify on a drop alone: a call becomes eligible once it is `DialingTimeout` old (60 s
by default), and how long recovery then takes depends on the sweep's ticks and the reconciliation's own wait, so the
guides give no fixed ceiling. `DialingTimeout` is the cost knob for short-call workloads. An application that uses Live
without Hosting can reconcile on `ami.events.dropped`; the high-load tuning guide has a sample that retries a deferred
reconciliation and keeps going when one server is disconnected.

### Fixed: the ARI client records its REST instruments (#465)

`ari.rest.requests.sent` ("Total ARI REST requests sent to Asterisk") and `ari.rest.roundtrip` ("Roundtrip time for
ARI REST requests", ms) were published on the `Verbara.Sdk.Ari` meter but nothing recorded them, so a dashboard
watching them saw nothing. Every request the ARI client issues now adds one to `ari.rest.requests.sent` as it enters
the client's HTTP pipeline, before it is sent, so a request that then fails at the transport still counts;
`ari.rest.roundtrip` records once when a response comes back, whatever its status code, and not when the request gets
no response. Requests sent minus roundtrips is the requests that got no response. Both are recorded whatever the log
level. No public type or member changed.

### Fixed — BREAKING: `SessionMetrics.SessionsTimedOut` and `SessionsOrphaned` are obsolete with `VSDK0006` (#465)

Nothing in the SDK records `sessions.timed_out` or `sessions.orphaned`: the reconciliation sweep ends a call it finds
gone as a reload ends it and counts it in `sessions.completed` or `sessions.failed`. Both fields are now `[Obsolete]`
with diagnostic id `VSDK0006`, a warning. A consumer that builds with `TreatWarningsAsErrors` and reads either field by
symbol gets `error VSDK0006`, and can silence exactly this with `<NoWarn>$(NoWarn);VSDK0006</NoWarn>`. Nothing is
removed and no removal release is promised: both instruments are still published on the `Verbara.Sdk.Sessions` meter,
so an exporter that subscribes by meter name is unaffected, and a program compiled against an earlier release keeps
running, since the fields are unchanged. The migration guide has the section.

### Fixed: the audio sessions record the audio meter's instruments (#435)

The `Verbara.Sdk.Ari.Audio` meter published ten instruments in `AudioStreamMetrics` and the sessions recorded none
of them, so a dashboard watching the meter saw nothing. `AudioSocketSession` and `WebSocketAudioSession` now
record `audio.streams.opened` and `audio.streams.closed` once per stream (a connection that never identifies or is
never upgraded counts neither), `audio.frames.received`/`audio.bytes.received` and `audio.frames.sent`/
`audio.bytes.sent` for non-empty audio payloads (headers excluded), and `audio.frame.latency` per frame the
consumer reads. `audio.hangup.frames` and `audio.error.frames` are AudioSocket frames and are recorded by the
AudioSocket session only; a chan_websocket control message is not counted there. A WebSocket session that ends
without a close frame, or on a reset, now logs a Warning and counts `audio.transport.failures`, as the AudioSocket
session already did. A connection the server closes because its stop began before announcing it counts one
opened and one closed stream.

### Fixed — BREAKING: `AudioStreamMetrics.BufferUnderruns` is obsolete with `VSDK0003` (#435)

`audio.buffer.underruns` describes a write pump the SDK does not have: audio goes out when the caller writes it,
so nothing ever recorded it. The field is now `[Obsolete]` with diagnostic id `VSDK0003`. A consumer that builds
with `TreatWarningsAsErrors` and reads the field by symbol gets `error VSDK0003`, and can silence exactly this
with `<NoWarn>$(NoWarn);VSDK0003</NoWarn>`. Nothing is removed: the instrument is still published on the meter, so an
exporter that subscribes by meter name is unaffected, and a binary built against an earlier release that reads the field still runs (checked against 2.6.0).

### Added: an `audio.transport` tag on every audio meter measurement (#435)

Every `Verbara.Sdk.Ari.Audio` measurement now carries `audio.transport` with value `audiosocket` or `websocket`,
declared as `VerbaraSemanticConventions.Audio.Transport`. This includes the two instruments that already emitted,
`audio.transport.failures` and `audio.connections.refused`: their series gain the tag, so a dashboard or alert
that matches them by an exact label set must add it. `audio.transport.failures` also counts WebSocket sessions
now, and its description says so.

### Fixed — BREAKING: a conference participant shows whether it is muted and talking (#434)

`MeetMeUser.Muted` and `MeetMeUser.Talking` in `VerbaraServer.MeetMe` now follow what Asterisk reports: the
`Muted` header of `ConfbridgeJoin`, `ConfbridgeMute`/`ConfbridgeUnmute`, and `ConfbridgeTalking`. Before, both were
always `false`, so code that branched on `false` now takes the other branch for a muted or talking participant.
The values are read with the same yes/no reader as the rest of the AMI layer (`Yes`, `1`, `on`, `true` and their
opposites); a `ConfbridgeTalking` whose status cannot be read leaves `Talking` as it was. `Muted` is the
participant's mute request, not whether it is audible. `Talking` needs `talk_detection_events=yes` in the ConfBridge
user profile. A whole-room mute from the keypad sends no event, so it is not reflected. A reconnect's reload
restores the conference table from `ConfbridgeList`, with each participant's `Muted` and `Talking` (#457).
`QueueMemberPause` now sets a live queue member's paused state from
the typed `Paused` member, like the other queue member events; Asterisk sends `Paused: 1`/`0`, which reads the same
as before.

### Added: `MeetMeManager.UserStateChanged` (#434)

Raised once, after the change, when a participant's `Muted` or `Talking` changes. A repeated value, a join and an
event for a participant that is not held raise nothing.

### Fixed: a server releases its instruments when its ARI client throws on disposal (#441)

`VerbaraServer.DisposeAsync` disposed the ARI client set through `SetAriClient` before the server's own meter, with
nothing around it, so an ARI client that threw on disposal left the meter undisposed and its eight instruments
published for every listener, including when the pool removed the server. The subscription, the ARI client and the
meter are now each released in their own attempt, in that order. A single failure is rethrown unchanged; several are
thrown together as one `AggregateException`, in release order. A `MeterListener` whose completion callback throws is
one of the failures that can surface there.

### Fixed — BREAKING: a conference counts every caller (#433)

`VerbaraServer.MeetMe` keyed each ConfBridge participant by user number, and `ConfbridgeJoin` carries none, so
every participant was recorded as user 0. A conference with two callers reported one, and the first caller to leave
removed the room while the other was still in it. Participants are now keyed by the channel name of their join:
`UserCount` counts every caller, a leave removes only the participant whose channel it names, the room goes when
its last participant leaves, and `UserJoined`/`UserLeft` are raised once per participant. `ConfbridgeEnd` is now
handled too: each participant still held gets `UserLeft`, then the room is removed. `MeetMeUser.UniqueId` carries
the join's `Uniqueid` as data. Two public members change shape: `MeetMeRoom.Users` is a
`ConcurrentDictionary<string, MeetMeUser>` keyed by channel, and `MeetMeManager.OnUserLeft` takes
`(string roomNumber, string channel)`. Code that names either must be recompiled; a binary built against 2.8.0
fails with `MissingMethodException` when it calls one. Added: `MeetMeManager.OnUserJoined` with a `uniqueId`
argument and `MeetMeManager.OnConferenceEnded`. `UserNum` stays 0 for ConfBridge (`Muted` and `Talking` are set since #434).
Before/after code is in
[the migration guide](docs/guides/conference-participants-migration.md).

### Fixed: the guides say which AMI classes the SDK's user needs, and that an older Asterisk can hold an event (#447)

`docs/guides/troubleshooting.md` taught `write = all`. It now lists the read and write classes each SDK feature
needs, measured on Asterisk 22.12.0-rc2, 23.6.0-rc2 and 24.0.0-rc2, and says that no AMI account is read-only: 21
actions have no class, and eight of them change the server's state. A user without `reporting` gets each conference
listing of a reload refused, and Asterisk raises a `RequestNotAllowed` security event for each. The compatibility
guide and the XML docs of `AmiConnectionOptions.HeartbeatInterval` say that Asterisk before 20.21.0, 22.11.0 and
23.5.0 can hold an event for a session until that session next writes; the heartbeat releases it, so on a quiet
session the delay is at most `HeartbeatInterval` (30 s by default). No behaviour or default changes.

### Changed — BREAKING: the obsolete AMI event types, `LegacyEventAdapter` and `DeepgramVoices.Helios` are removed (#432)

Twenty-six AMI event types that had been marked `[Obsolete]` are removed from `Verbara.Sdk.Ami`: `MeetMeEndEvent`,
`MeetMeJoinEvent`, `MeetMeLeaveEvent`, `MeetMeMuteEvent`, `MeetMeStopTalkingEvent`, `MeetMeTalkingEvent`,
`MeetMeTalkingRequestEvent`, `MonitorStartEvent`, `MonitorStopEvent`, `BridgeEvent`, `DialEvent`, `JoinEvent`,
`LeaveEvent`, `LinkEvent`, `UnlinkEvent`, `PausedEvent`, `UnpausedEvent`, the seven `Skype*` events and
`ZapShowChannelsEvent`/`ZapShowChannelsCompleteEvent`. None of their wire names was sent by Asterisk 20, 22, 23 or
24.0.0-rc2 in a capture that drove every event-generating action the SDK publishes. Also removed: the public
`Verbara.Sdk.Ami.Internal.LegacyEventAdapter`, which nothing in the SDK called, and `DeepgramVoices.Helios`, an alias
of `HeliosLegacy`. An event whose type is gone, or any event the SDK has no type for, still arrives as a base
`ManagerEvent` with its `EventType` and `RawFields`, and is not logged as a warning or an error. `VerbaraServer.MeetMe`
is now fed by ConfBridge events only. Code that names a removed type must be recompiled; a binary built against 2.8.0
fails with `TypeLoadException` when it loads one. Every `Verbara.Sdk.*` package moves to 2.9.0 together:
`Verbara.Sdk.Live` 2.8.0 next to `Verbara.Sdk.Ami` 2.9.0 cannot resolve two of the removed types. The replacements
and a recipe for an Asterisk that still sends one of these events are in
[the migration guide](docs/guides/obsolete-ami-events-removal-migration.md).

### Changed: `PeerEntryEvent` is no longer obsolete (#432)

`IAXpeerlist` and `IAXpeers` (chan_iax2) still answer with `Event: PeerEntry` on Asterisk 20, 22, 23 and 24.0.0-rc2,
so `PeerEntryEvent` stays and loses its `[Obsolete]` mark. A `#pragma warning disable CS0618` kept around it can be
removed.

### Changed — BREAKING: `CallWrapUpEvent` is raised, and `SessionOptions.WrapUpDuration` is applied (#443)

Since 1.7.0 nothing raised `CallWrapUpEvent`, so an agent's wrap-up was never opened, timed or closed. The session
manager now raises one `CallWrapUpEvent` per agent leg. A queue call's wrap-up opens at the member's `AgentComplete`,
which Asterisk sends before the caller hangs up, also after a blind transfer. A named agent's call outside any queue
opens it when the call ends. It closes when `WrapUpDuration` passes, at the agent's next connect, or when its next
leg ends, and the event carries the time measured. `AgentSessionTracker` leaves `WrapUp` when the wrap-up closes, so
`TotalWrapUpTime`, `AvgHandleTime` and `IdleTime` (now counted from the end of the wrap-up) change accordingly. A
call whose ending only a reconnect's reload saw opens no wrap-up and leaves the agent `Idle`. When one call visits
two named agents, the call now ends for both of them (before, the second stayed `OnCall`), and each counts the call
and adds the call's whole talk and hold time, because the ending carries no per-agent time. Set `WrapUpDuration` to
the queue's `wrapuptime`: the SDK cannot read that value from Asterisk. Zero closes the wrap-up at once.

**Newly rejected at start** (`OptionsValidationException` naming `WrapUpDuration`): a negative duration, a duration
above 4,294,967,294 ms (about 49.7 days), and `Timeout.InfiniteTimeSpan`. There is no "never ends".

**Migration:** zero is the nearest equivalent of the old behaviour for the counters (no wrap-up time is added), not
for the state: the agent is `Idle` at once, where before it stayed `WrapUp` until its next call. A
`WrapUpDuration` longer than `CompletedRetention` can deliver the event after the call is released.

**Changed (#449):** an `AgentComplete` that names a queue now opens the member's wrap-up even when the SDK did not see
the caller join that queue (for example, a call answered while the AMI connection was down), so such a call's
`CallWrapUpEvent` can precede its `CallEndedEvent`, and a member not known by name now gets a wrap-up for it at all;
the call's end opens one only when no such `AgentComplete` was reported. `CallWrapUpEvent.QueueName` is the queue the
`AgentComplete` names, else the call's, so a transferred call's wrap-up is booked to the queue whose member finished
it.

### Changed: a subscriber of the session events that throws no longer silences the others (#431)

An exception thrown by a subscriber of `ICallSessionManager.Events` or `IAgentSessionTracker.StateChanges` used to
unwind out of the notification. The subscribers after it, the SDK's own queue and agent trackers among them, missed
that notification. The session engine's work for the call stopped part way: a call whose channels were gone could stay
held with its ending never saved. A reload stopped reconciling (measured: of three gone calls, two were still held and
neither of the two listed channels was admitted). A reconciliation sweep ended the dropped calls one verification late.
Each failure is now caught at the subscriber that threw, logged at Warning with the exception, and counted on
`sessions.events.subscriber_faults`; the other subscribers, the engine and the reload or sweep go on as with no failing
subscriber. These failures no longer appear as `[AMI_EVENT] Observer threw on <EventType>` or on
`ami.events.observer_faults`. A subscriber subscribed directly stays subscribed; one composed through an operator
(`Where`, `Select`, `OfType`, …) is still ended by that operator on its first failure, so subscribe directly and filter
inside the handler. What a subscriber throws on another thread is not caught. The public API is unchanged.

### Fixed — BREAKING: an attended transfer Asterisk refuses ends `Failed` (#440)

`AttendedTransferActivity` discarded the answer to its `Atxfer` action, so a transfer Asterisk refused with
`Response: Error` (for example `Channel specified does not exist`, or `No attended transfer feature code found` on a
server whose `features.conf` sets no `atxfer` code) ended `Completed`. It now ends `Failed`, and `StartAsync` throws
`ActivityFailedException` carrying Asterisk's message. `Completed` still means only that Asterisk accepted and queued
the transfer, not that it finished; the outcome arrives as an `AttendedTransferEvent`. Code that awaited
`StartAsync` and branched on `Status` now gets an exception for a refusal; the
[activity ending guide](docs/guides/activity-ending-migration.md) shows the catch.

### Fixed: `SendFlashAction` reaches Asterisk (#430)

`SendFlashAction` sent `Action: Flash`, a name no Asterisk version registers, so every Asterisk answered
`Invalid/unknown command: Flash` and no hook flash was ever sent. It now sends `Action: SendFlash`, the name
Asterisk registers. Measured on Asterisk 22 and 23: for a live channel Asterisk answers `Flash successfully queued`
and raises a `Flash` event, and for an unknown channel it answers `Channel not found`. The public API is unchanged.

### Fixed — BREAKING: a yes from Asterisk reads true (#424)

Every `bool?` member of an AMI event or response read only `1` and `true` as true and turned every other value into
`false`, so a `Yes`, `on` or `Enabled` sent by Asterisk read `false`. Sixteen event members were affected:
`ConfbridgeListEvent.Admin` and `MarkedUser`, `ConfbridgeListRoomsEvent.Locked`, `ConfbridgeTalkingEvent.TalkingStatus`,
the six options of `VoicemailUserEntryEvent` (`SayEnvelope`, `SayCid`, `AttachMessage`, `DeleteMessage`, `CanReview`,
`CallOperator`), `PeerEntryEvent.Dynamic` and `Trunk`, `TransportDetail.RequireClientCert`, `LogChannelEvent.Enabled`,
`DahdiShowChannelsEvent.Dnd`, and `LocalOptimizationEndEvent.Success`, which carries Asterisk's `Success` header
verbatim and is not an outcome flag (for a swap optimization, `Yes` means the move did not complete). Eleven of them
were measured on the wire on Asterisk 20, 22 and 23, each sending `Yes` or `on` that read `false`. A boolean header
is now read with Asterisk's own vocabulary: `yes`, `true`, `y`, `t`, `1`, `on` and `enabled` read `true`; `no`,
`false`, `n`, `f`, `0`, `off` and `disabled` read `false`, in any case. A value outside the set, or an empty one,
reads `null`, as the numeric members already did; no supported Asterisk sends one. An absent header still leaves the
member `null`. Members whose wire is already `0`/`1` or `true`/`false` (queue member `Paused` and `Ringinuse`,
`MailboxStatusResponse.Waiting`, the PJSIP endpoint booleans, `ShutdownEvent.Restart`) read as before. On an
Asterisk 20 built with chan_sip, the 5 Y/N members of `SipShowPeerResponse` and 4 `PeerEntryEvent` members
(`ForceRport`, `VideoSupport`, `TextSupport`, `Acl`) also change reading. `PeerEntryEvent` is not obsolete
(see its entry above); its `Dynamic` and `Trunk` readings are fixed. A
consumer that branched on `false` for one of these members now takes the other branch.

### Added: `AmiBoolean.Parse` reads a yes/no value the way Asterisk writes it (#424)

`Verbara.Sdk.Ami.AmiBoolean.Parse(string?)` returns `true`, `false` or `null` with the vocabulary above. The
generated deserializers use it for every `bool?` member, and a consumer can use it for the yes/no members the SDK
keeps as text, such as `ConfbridgeListEvent.Muted` and `Talking`. It allocates nothing and does not trim the value.

### Fixed: a cancelled WebSocket recognizer or synthesizer always throws `OperationCanceledException` (#423)

The four WebSocket recognizers (Deepgram, AssemblyAI, Cartesia, Speechmatics) and the four WebSocket synthesizers
(Cartesia, Deepgram, ElevenLabs, and LMNT on its WebSocket transport) could lose the caller's cancellation. Each runs a
receive loop that, on the caller's cancel, ends the result stream cleanly; when that happened after the iterator had
checked the token and before it read the end of the stream, the iterator saw a clean end. A stream that had already
delivered something then ended normally, and one that had delivered nothing threw `SpeechProviderEmptyResultException`,
which both base classes document as raised only for a session that was not cancelled. CI met it once, on Deepgram.
For `VoiceAiPipeline`, a barge-in lost this way after the first audio chunk counted the synthesis completed and added
the interrupted reply to the conversation history as if it had been spoken in full; lost before the first chunk, it
counted and published a provider failure. Each client now re-checks the caller's token as soon as its result stream
has ended, before the empty-result rule, so a cancelled `StreamAsync` or `SynthesizeAsync` always throws
`OperationCanceledException`. A cancel that lands after the vendor has genuinely finished also throws now, as the base
contracts state. No public API changes. The HTTP recognizers and synthesizers read with the token on every call and
were not affected.

### Fixed: an ARI disconnect sends its close before it stops reading, and a close Asterisk sends is answered (#467)

`AriClient.DisconnectAsync` cancelled its events loop before it sent its close; the cancelled receive aborted the
socket, so the close never left (0 of 50 settled disconnects put a frame on the wire, measured in process), and a
disconnect whose token was already cancelled — a host's stopping token in a `finally` — sent none either. The
disconnect now sends its close first, on its own bound, and the events loop stays the only reader until Asterisk's
answer arrives, the existing 5-second bound runs out, or the disconnect's token is cancelled, whichever comes first;
a token that is already cancelled still sends the frame and then lets the connection go at once. A disconnect starts
no reconnect, also with `AutoReconnect` on. A close Asterisk sends first is now answered with one close before the
socket is released and before any reconnect the policy allows, and with `AutoReconnect` off the client reads
`Disconnected` afterwards instead of staying `Connected`. Measured against Asterisk 22.12.0-rc2, 23.6.0-rc2 and
24.0.0-rc2 (900 closes per run, two independent runs), Asterisk answered every client close, worst cell p50 0.18 ms,
maximum 7.9 ms, so the wait costs nothing measurable; the bound is for an Asterisk or proxy that never answers. The
`IAriClient.DisconnectAsync` XML doc now says the wait also ends at the caller's token. No public API signature
changes.

### Fixed: the ARI outbound listener's stop closes every connection together under one second (#467)

`AriOutboundListener.StopAsync` cancelled every read pump before it disposed the connections, one after another, so
no outbound connection got a close frame and N far ends that did not answer cost N bounds; its token was not read.
The stop now stops accepting, sends every open connection its close at the same time and waits for the answers
under one shared one-second bound, which the stop's token can shorten but never uses to suppress a frame; a
connection still unanswered at the bound is aborted before it is released. The read keeps going until the answer,
so events Asterisk sends after the close are still delivered. Asterisk's outbound WebSocket client answered every
close a server sent it on 22.12.0-rc2, 23.6.0-rc2 and 24.0.0-rc2 (1,830 per run, two independent runs; worst answer
6.46 ms with 50 connections), which is why the bound is one second. `IAriOutboundListener.StopAsync`'s XML doc says
so. No public API signature changes.

### Fixed: disposing an ARI client while it reconnects leaves it `Disconnected` (#467)

`AriClient.DisposeAsync` wrote no state when the client was `Reconnecting` — in its backoff or in a dial the far end
held — so `State` kept reading `Reconnecting` after the disposal, and the ARI health check read `Degraded`. Disposal
now writes `Disconnected` after the loop it ended has finished, on every path, as `DisconnectAsync` already did; the
health check then reads `Unhealthy`, the status its table documents for a disconnected client.

### Fixed: a requested stop is no longer logged as an ARI error or an idle timeout (#467)

A disconnect that landed inside a read the ARI client was still finishing logged `[ARI] WebSocket error` at Error,
and the outbound listener logged a stop inside a read at Error and a connection whose own close bound ran out as an
idle timeout. Each now reads who asked: a requested stop or a close bound ending a read logs no error, an idle
timeout still logs `Idle timeout` at Warning (including in the middle of a message, unchanged), and only a transport
failure nobody asked for logs `Connection error` at Error. The stale `TODO` in the listener's read loop is removed.

### Fixed: the OpenAI Realtime bridge answers a close the vendor sends (#467)

When OpenAI closed the conversation first, the bridge returned without answering the close, also while an input
audio send was inside its write. It now answers from its one terminal close site, keeps the shared socket open for
that answer under the existing write discipline and 10-second close bound, and classifies the session by the
vendor's code. If an input send is still stalled when the output loop ends, the send is ended at that bound by
aborting the transport; the vendor's code or the receive failure still decides the session.

### Changed — BREAKING: a vendor failure close after the caller hung up counts `failed`, and a host cancellation that surfaces from a send counts `cancelled` (#467)

Two movements between `openai_realtime.sessions.completed`, `.failed` and `.cancelled`:

- **After a hangup the bridge keeps reading the vendor.** It used to stop reading when the caller left, so the
  vendor's answering close was never read: a vendor that answered `4000` was counted `completed` (measured end to
  end on Asterisk 22.12.0-rc2, 23.6.0-rc2 and 24.0.0-rc2: 20 of 20 per image before, the close arriving about 3 s after the
  hangup). It now drops the vendor's audio, keeps reading until the vendor's close or the existing 10-second bound,
  also when the audio write failed with `ObjectDisposedException` or `IOException` because the caller's transport
  ended, and counts the session by the code: `1000` → `completed` (20 of 20 per image), `4000` → `failed` with
  `SpeechProviderFailureException` (20 of 20 per image). An unanswered close after a hangup is still `completed`.
- **A host cancellation that aborts an input send counts `cancelled`.** A send that met the socket the host's
  cancellation had just aborted surfaced a `WebSocketException` (`InvalidState`) and counted the session `failed`
  (in process, with a hook that lands the cancellation inside the send on every run: 110 of 200 runs counted
  `failed`); it is now converted to the cancellation it is (200 of 200 `cancelled`).

A dashboard that reads `.completed` as "the vendor finished normally" now sees vendor failures after a hangup under
`.failed`; one that alerts on `.failed` no longer fires for host shutdowns that race an audio send. The
`openai-realtime` health entry counts a failure close before any vendor audio reached the caller as a rejection,
also when the caller left first (before this change that session counted as served). No public API signature
changes.

Labelled breaking because the published counters change meaning; the migration guide has the section.

### Changed — BREAKING: the `openai-realtime` health entry reports the vendor's rejections (#421)

`RealtimeHealthCheck`, registered by `AddOpenAiRealtimeBridge` as `openai-realtime`, reported `Healthy` whenever an
API key was configured, also while OpenAI rejected every session: an invalid key gets the upgrade, then an `error`
frame and a close with code `3000` before any audio (measured against the live vendor), and the entry still read
`Healthy` (measured in process against the in-tree fake of the vendor). The entry now also reads what the vendor did with the bridge's sessions. It reports `Degraded` once the last 3
consecutive sessions were rejected — an upgrade refused with a 4xx status (the bridge now collects the upgrade's
response details), or a failure close before any vendor audio reached the caller — and `Healthy` again on the first
session the vendor served. A session the host cancelled, or one that ended on a transport failure, counts neither way;
there is no time window. Rejections never report `Unhealthy`, so a default health endpoint keeps answering 200. The
entry's data carries `consecutiveRejections` and, once a rejection happened, `lastRejection` (the close code or the
HTTP status) and `lastRejectionAt` (ISO 8601). With no API key the entry still reports `Unhealthy`. A probe that
includes this entry, or reads every entry, sees `Degraded` where it saw `Healthy`; a probe that treats `Degraded` as a
failure now fails while the vendor rejects sessions. A `RealtimeHealthCheck` built by hand reads the configuration
only, as before. The registration now builds the check with a factory. No public API signature changes.

**Migration guide:** [`docs/guides/voice-session-ending-migration.md`](docs/guides/voice-session-ending-migration.md#the-openai-realtime-health-entry-reports-the-vendors-rejections)

### Fixed: cancelling the token passed to `AriClient.ConnectAsync` after it returned no longer kills the connection (#421)

`AriClient` ran its events loop and its reconnect on a source linked to the token the caller passed `ConnectAsync`, so
cancelling that token after the connect had returned ended the events loop without a word, aborted the WebSocket,
started no reconnect, and left `State` reading `Connected` over a connection that delivered nothing more (measured in
process, 20 of 20). A host that connects on its start or stopping token, or a request handler on its request token,
did exactly that — the SDK's own `AriConnectionHostedService` connects on the host's start token. The token now
bounds the dial only: the connection runs on a source the client owns, which `DisconnectAsync` and `DisposeAsync`
cancel, and a connection lost after the caller's token was cancelled is reconnected. Cancelling the token during the
dial still withdraws it, and the attempt still ends `Disconnected`, not `Faulted`. The `IAriClient.ConnectAsync` XML
doc states the token's reach. No public API signature changes.

### Fixed: the high-load tuning guide names the Realtime health check that exists (#421)

`docs/guides/high-load-tuning.md` listed `OpenAiRealtimeHealthCheck` among the health checks; no such type has ever
existed. It now names `RealtimeHealthCheck` and its entry, `openai-realtime`, and says when that entry reports
`Degraded`. The package README of `Verbara.Sdk.VoiceAi.OpenAiRealtime` gains a *Health* section, and the
`Verbara.Sdk.Ari` README states the reach of the token passed to `ConnectAsync`.

### Changed — BREAKING: an activity ends `Cancelled` only when someone asked it to stop (#413)

The three activity base classes (`ActivityBase`, `AmiActivityBase`, `AriActivityBase`, so all fifteen shipped
activities) read every `OperationCanceledException` as a cancellation: an activity ended by a deadline nobody asked
for reported `Cancelled`, as if the caller had stopped it, and `StartAsync` returned. An `AttendedTransferActivity`
whose `Atxfer` Asterisk did not answer within `AmiConnectionOptions.DefaultResponseTimeout` (2 s by default), and a
`SnoopActivity` or `ExternalMediaActivity` whose ARI request hit the `HttpClient` timeout (100 s), each ended
`Cancelled` — the snoop with `SnoopChannel` null. An activity now ends `Cancelled` only when the token passed to
`StartAsync` was cancelled, `CancelAsync` was called, or it was disposed while running, and `StartAsync` still returns
without throwing then. Every other ending is `Failed` and `StartAsync` rethrows it, including the
`OperationCanceledException` of such a deadline. A deadline the caller links into the token it passes (a `CancelAfter`
source, a FastAGI connection token cancelled after `ConnectionTimeout`) counts as the caller's request and still ends
`Cancelled`.

Two more endings change with the same rule. A `CancelAsync` that arrives while the activity is `Starting` wrote
`Cancelled`, after which the activity wrote `InProgress` and executed anyway; it now ends `Cancelled` and never
executes. After `CancelAsync` or the caller's cancellation, an unwind that throws something other than a cancellation
(an `IOException` from a socket the stop closed) wrote `Failed` beside `Cancelled`, in an order that depended on the
host, and `StartAsync` threw it; the activity now ends `Cancelled`, written once, `StartAsync` returns, and that
exception is dropped — the base classes hold no logger, so it is not logged. Code that awaited `StartAsync` without a
`try`, or read `Status == ActivityStatus.Cancelled` after it to detect a timeout, must now catch the exception. No
public API signature changes; the `IActivity.StartAsync`, `IActivity.CancelAsync` and `ActivityStatus` XML docs state
the rule.

**Migration guide:** [`docs/guides/activity-ending-migration.md`](docs/guides/activity-ending-migration.md)

### Fixed: `MapPushEndpoints` works in a Native AOT app, and `Verbara.Sdk.VoiceAi.TurnDetection` is marked AOT-compatible (#410)

`Verbara.Sdk.Push.AspNetCore`'s `MapPushEndpoints()` carried `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`,
so a Native AOT host that mapped the SSE stream got `IL2026` and `IL3050` at the call, and the native image then threw
`NotSupportedException` (no `JsonTypeInfo` for `Task`) when ASP.NET Core built the endpoint — measured by publishing
and running a host that calls it. The package now binds the handler through code the ASP.NET Core request delegate
generator writes at compile time, the two attributes are removed, and the same host publishes with no warning and maps
`GET /api/v1/push/stream`. The route, the handler and its parameters (the HTTP context, the push bus, the subscription
authorizer, the delivery filter, the logger factory and the request's cancellation token) are unchanged; a JIT host
runs the generated binding instead of `RequestDelegateFactory`; the generator is ASP.NET Core's compile-time
counterpart of it, and the package's 188 endpoint tests pass unchanged.

`Verbara.Sdk.VoiceAi.TurnDetection` opted out of AOT (`IsAotCompatible=false`, trim and AOT analyzers off) with no
recorded reason. With the analyzers on, the package builds with no warning; published with Native AOT, the AOT
compiler reports no warning for it, and the native image loads the embedded ONNX model and runs inference. The
package is now marked AOT-compatible and trimmable, like the other packages.

The AOT canary now also references and calls `Push.AspNetCore`, `Push.Nats`, `Sessions.Postgres`, `Sessions.Redis`
and `VoiceAi.TurnDetection`, each with a registration and a real use. It references all 28 runtime packages, but the
AOT compiler analyzes only the code it calls, which comes from 17 of them. No public API signature changes.

### Changed: shipped packages declare `Microsoft.Extensions.* >= 10.0.0` instead of the servicing patch (#408)

Every package this repository publishes declared its `Microsoft.Extensions.*` dependencies at the servicing patch the
SDK was built with (`>= 10.0.12` in 2.8.0). An application that pins an earlier 10.0.x patch centrally got `NU1109`
(package downgrade) on every SDK release that moved the patch, and a build with warnings as errors failed: measured
with a consumer pinning `Microsoft.Extensions.Configuration.Binder` and `Microsoft.Extensions.Diagnostics` at 10.0.11,
restore failed with 36 `NU1109` through SDK packages. The packages now declare the band's floor, `>= 10.0.0`, and the
same consumer restores cleanly. `Verbara.Sdk.Sessions.Redis` declares `>= 10.0.5`, because `StackExchange.Redis` 3.3.1
already requires `Microsoft.Extensions.Logging.Abstractions >= 10.0.5`. Which patch runs is now the application's
choice: an application that pins `Microsoft.Extensions.*` keeps its pins, and one that does not pin a package and gets
no higher version from another dependency resolves 10.0.0 (10.0.5 for the Redis package's dependencies), where it
resolved 10.0.12 before. Pin the patch you want to run; NuGetAudit still warns about a vulnerable version that arrives
through a floor. Not breaking: no public API, behaviour or assembly contents change — the code the
`Microsoft.Extensions.*` source generators emit into the shipped assemblies is the same at 10.0.0 and 10.0.12, the
packages compile against 10.0.0, and the AOT canary publishes and runs at 10.0.0.

### Changed: `Verbara.Sdk.Push.Nats` declares `NATS.Client.Core >= 3.3.1` (#456)

`Verbara.Sdk.Push.Nats` declared `NATS.Client.Core >= 3.3.0` in 2.8.0 and now declares `>= 3.3.1`. An application
that pins `NATS.Client.Core` below 3.3.1 raises its pin to restore without a package-downgrade warning. No public
API or behaviour of the bridge changes.

### Changed: a public member added to a shipped package fails the build unless its record declares it (#406)

The undeclared-public-API diagnostic (`RS0016`) was in the shared `NoWarn` list, which overrides the `.editorconfig`
severity a comment said controlled it, and the source-generator package never ran the analyzer: a public member
could reach a published package without a line in its `PublicAPI.*.txt` record and no build noticed. The diagnostic
now fails the build of every package this repository publishes. The 796 public symbols already published but
missing from the records — 784 in 16 packages, most of them members the compiler synthesises for records or the
`System.Text.Json` and options-validation source generators emit, plus 12 in `Verbara.Sdk.Ami.SourceGenerators` —
are appended to each package's `PublicAPI.Shipped.txt`; no `PublicAPI.Unshipped.txt` line changes. Two CI steps keep
it true: one proves from each compile's own arguments and diagnostic log that all 29 packages build with the
diagnostic live, and a negative control adds an undeclared public member on every pull request and passes only when
the build fails because of it. A contributor who adds public API now adds its line to `PublicAPI.Unshipped.txt`
(the `RS0016` error quotes the line to add). No public API, behaviour or package contents
change: the records are analyzer input and are not packed.

### Fixed: cancelling the token passed to a server's start, or to `PipelineSocketConnection.ConnectAsync`, after it returned no longer stops it (#409)

The ARI AudioSocket and WebSocket audio servers, the ARI outbound listener, the FastAGI server and the session
reconciliation sweep ran their own loop on a source linked to the token passed to their start. The AMI
`PipelineSocketConnection` did the same with the token passed to its connect.

Through the SDK's registration this fired only in the host's start window: a SIGTERM or a `StartupTimeout` while a
later hosted service was still starting. For the four public servers it also fired for a direct caller that passed a
token of its own.

Cancelling that token stopped the accept loop and tore down the connections being served, while the server kept its
port and went on reporting itself running. `IsRunning` stayed `true`, and the FastAGI server stayed `Listening`, so
the AGI health check kept reporting it healthy. Outbound WebSockets that Asterisk dialled went unanswered. The sweep
stopped without a log line, so held calls whose channels Asterisk had dropped were never checked again.

The four servers and the sweep now ignore that token, and `StopAsync` or `DisposeAsync` is the only stop. Because
their start is synchronous, a start whose token is already cancelled now binds and serves.

`PipelineSocketConnection` was reachable only by a direct caller with a token of its own: the SDK's AMI connection
hands it a token that lasts only for the connect. Cancelling the token after `ConnectAsync` returned ended both pumps
in silence. The input completed as if the remote had closed, later writes were dropped, and `IsConnected` stayed
`true`. The token now bounds only the TCP connect and the TLS handshake, as `ISocketConnection.ConnectAsync`
documents, and only `CloseAsync` or `DisposeAsync` closes the connection.

A caller that cancelled the start token to stop one of the four servers must now call `StopAsync` or `DisposeAsync`.
For the connection it is `CloseAsync` or `DisposeAsync`. No public API change.

### Fixed: package READMEs and IntelliSense text state the reason instead of citing internal decision ids (#411)

The READMEs of `Verbara.Sdk`, `Verbara.Sdk.VoiceAi.Stt` and `Verbara.Sdk.VoiceAi.Tts` shown on nuget.org, and the XML
documentation of the speech failure types, `SpeechRecognizer.StreamAsync`, several speech providers and the Sessions
and Live reload members, cited internal decision ids a reader cannot open. Each citation now states the reason in one
sentence. No behaviour or public API changes.

### Changed — BREAKING: a webhook subscription receives an event without a topic path when its event type matches (#414)

`Verbara.Sdk.Push.Webhooks` delivered no event whose `PushEventMetadata.TopicPath` was null or empty, and the
`TopicPath` documentation said so ("webhooks do not deliver it"). Such an event is now named by its `EventType`, the
rule the SSE stream already applies. An event type that is a valid topic is matched against each subscription's
pattern like a topic path, with `{self}` resolving to the event's user. An event type that is not a valid topic
(for example `billing..x`) reaches only subscriptions whose pattern is `**`. An event with a non-empty topic path
is matched by that path alone, exactly as before. A non-empty path that does not parse is still logged as a dispatch
failure (`Error`, EventId 9) and never falls back to the event type.

Measured over 20 runs with three subscriptions: one whose pattern matches the event type, `**`, and `calls.**`.
Before, a topic-less event reached none of them. Now it reaches the first two in 20 of 20 runs and never reaches
`calls.**`. The same event with a topic path is delivered as before.

Why it is breaking:

- A subscription whose pattern is `**`, or matches an event type, receives events it never received before.
- A publisher can no longer rely on "no topic path, no webhook".
- Through the circuit breaker, it can delay deliveries that work today. The breaker is per target URL. If a `**`
  receiver answers a topic-less event with a 4xx, that one event fails `MaxRetries + 1` times: 6 with the defaults.
  That opens the URL's circuit (threshold 5). Every delivery to that URL, topic-bearing ones included, is then skipped
  without retry for the break duration (30 s by default) and counted on `circuit.skipped`.

To keep topic-less events away from a receiver, either:

- publish them with a topic path that its pattern does not match, or
- have the receiver accept them (answer `2xx`).

No public API changes. Migration note: [`docs/guides/push-stream-and-webhook-options-migration.md`](docs/guides/push-stream-and-webhook-options-migration.md#webhooks-receive-events-without-a-topic-path-290).

### Fixed: a webhook subscription receives an event published right after the host starts (#414)

`WebhookDeliveryService` subscribed to the push bus from `ExecuteAsync`, which `BackgroundService` runs on a
background task. Its start, and the host's, usually returned before the subscription existed. The bus serves only
its current subscribers, so an event published in that window was lost with no log line and no metric. In a probe
that published right after start (probe facts, not production rates):

- the service was unsubscribed when `host.StartAsync()` returned in 292–298 of 300 runs;
- the first start of the process lost its first event in 4 of 4 batches, with the subscription made 34–50 ms after
  the start returned;
- warm restarts in the same process lost 2–46 of 300 first events.

The service now subscribes inside `StartAsync`. An event published once the start has completed reaches every
subscription it matches, in every run of a test that holds back any subscription made outside the start call. The
change has these consequences:

- `StopAsync` ends the subscription before it returns; nothing is dispatched after it.
- A service that is stopped and then started again delivers again.
- `Dispose` without a stop also ends the subscription.
- Cancelling the token passed to `StartAsync` after the start has completed no longer ends delivery. Before, it did,
  through the source `BackgroundService` links to that token. This is the same class of fix as #409.

Events published before the delivery service starts are still not delivered. This includes events that a hosted
service registered ahead of it publishes during its own start. The `Push.Webhooks` README says when delivery starts
and ends.

`WebhookDeliveryService` gains three `override` members: `StartAsync`, `StopAsync` and `Dispose`. The class is sealed
and the overrides are source- and binary-compatible.

### Fixed: the push stream documentation says a reconnection starts from now (#414)

The `Push.AspNetCore` README and the push stream migration guide now say that a reconnection does not resume:

- frames carry no `id:`;
- `Last-Event-ID` is ignored;
- events dispatched while no connection was open are not resent.

A client that cannot lose events refetches over REST on `open`. Behaviour is unchanged.

### Added: `voiceai.sessions.cancelled` and `openai_realtime.sessions.cancelled` (#415)

The voice pipeline and the Realtime bridge each count a session whose handler token was cancelled in a counter of
its own: `voiceai.sessions.cancelled` (`VoiceAiMetrics.SessionsCancelled`, meter `Verbara.Sdk.VoiceAi`) and
`openai_realtime.sessions.cancelled` (`RealtimeMetrics.SessionsCancelled`, meter `Verbara.Sdk.VoiceAi.OpenAiRealtime`).
The token is cancelled when the host cancels the token it passes to `HandleSessionAsync`, when the session broker's
stop runs out of its shutdown budget, or when the broker is disposed. Each handler now counts every session it starts
in exactly one of `…completed`, `…failed` or `…cancelled`, so `started - completed - failed - cancelled` is what is
still running. Two new public fields; no other public API change.

### Changed — BREAKING: a cancelled voice session is counted cancelled, not completed (#415)

A session whose handler token was cancelled was counted in `voiceai.sessions.completed` or
`openai_realtime.sessions.completed`. It is now counted in the matching `…sessions.cancelled` (above) and no longer
in `…completed`, so a dashboard or alert over `…sessions.completed` drops by the number of cancelled sessions.
`completed + cancelled` gives the old figure. The session's duration sample (`voiceai.session.duration_ms`,
`openai_realtime.session.duration_ms`) carries `voiceai.ending` = `session-cancelled`; the samples of completed and
failed sessions carry no tag. A session that the caller hung up, that the vendor closed, or that a graceful broker
stop ended (a hangup frame, the token not cancelled) is still `completed`, and one whose handler threw is still
`failed`. The cancellation is still not rethrown, so code that awaits `HandleSessionAsync` sees no change. Labelled
breaking because a published number changes meaning; no public API signature changes.

**Migration guide:** [`docs/guides/voice-session-ending-migration.md`](docs/guides/voice-session-ending-migration.md#cancelled-sessions-tagged-latency-the-servers-stop-and-the-realtime-health-entry-290)

### Changed: the latency sample of a cancelled turn carries `voiceai.ending` (#415)

`stt.transcription.latency_ms` and `tts.synthesis.latency_ms` still record one sample per recognition or synthesis
the pipeline starts. The sample of a turn counted in its arm's `…cancelled` counter now carries `voiceai.ending` with
the value that increment carries (`session-cancelled`, `barge-in`, `disposal` or `far-end`). Completed and failed
turns' samples carry no tag. Nothing is excluded: a query that aggregates over tags reads the same numbers as
before, and a query that keeps tags apart shows up to four more series per histogram. To read the latency of turns
that were not cut short, keep the samples without `voiceai.ending`. `tts.synthesis.ttfa_ms` is unchanged.

### Fixed: a far end that resets mid-playback is not a synthesis failure (#415)

When the caller left mid-playback, the pipeline's write met either `ObjectDisposedException` or `IOException`,
depending on how the far end left. The first was counted as the far end leaving; the second was counted in
`tts.syntheses.failed`, published a `PipelineErrorEvent` with source `Tts`, and logged a Warning. A far end that
resets the connection reached the write as `IOException` in 300 of 300 loopback runs, and a hangup frame or a clean
close did in 10 and 9 of 300. Both are now the far end leaving: `tts.syntheses.cancelled` with `voiceai.ending` =
`far-end`, no `PipelineErrorEvent`, and nothing at Warning or above from the pipeline. A synthesizer's own
`IOException` is still a synthesis failure.

`AudioSocketSession.WriteAudioAsync` changes with it: a write that fails on its transport ends the session before
the exception reaches the caller, so `IsConnected` is already false and `OnHangup` has already run. The exception
type is unchanged. The session logs the transport failure at Warning only when the session was still live (a
reset); a write cut short by the session's own ending (a hangup frame, a clean close, its owner's disposal) logs
nothing. A hangup subscriber that throws is now logged at Warning by the session; its exception never replaces the
write's exception and no longer escapes the ending. A caller that writes again after catching the `IOException` gets
`ObjectDisposedException` at once, where it got it a few milliseconds later before. No public API change.

### Changed: the AudioSocket server's stop ends live sessions with a hangup frame (#415)

`AudioSocketServer.StopAsync` and `DisposeAsync` closed every session they served without a hangup frame, so a call
got its frame only when the session broker stopped first (the server registered before the pipeline or the
Realtime bridge, as the READMEs show). The stop now ends every session that is still live with one hangup frame and
then the close, as `HangupAsync` does, and writes nothing to a session that has already ended. The endings run
together under one bound of about a second: a session that cannot take its frame within it, because a write in
flight on it never completes, is closed without one. The token passed to `StopAsync`, unused before, ends that wait
early the same way; the stop never throws for it.

An ending now claims the session under its write lock before writing its frame, so two endings at once (two
`HangupAsync` calls, or the server's stop and the broker's under `HostOptions.ServicesStopConcurrently`) write one
frame between them. Before, 7 to 11 of 300 concurrent pairs on loopback wrote two.

Measured against Asterisk 20.20.1, 22.10.1 and 23.4.1, 10 host stops × 2 calls per stop order, through
`AudioSocket()` and a relay that counts the frames the server writes: with the server stopped first, each call now
receives exactly one hangup frame (60 of 60; 0 of 20 before, on 22.10.1), and with the services stopped
concurrently, exactly one (60 of 60). The dialplan went on after `AudioSocket()` in every call, before and after: a
clean frameless close also lets `AudioSocket()` return. The frame removes the case where it does not: a close with
the caller's audio still unread resets the connection and fails `AudioSocket()` on Asterisk 20 and later. No public
API change.

## [2.8.0] - 2026-10-09

### Changed — BREAKING: a multi-server host runs the reconciliation sweep for every server of the pool (#402)

`AddVerbaraSessionsMultiServer` and `AddVerbaraSessionsMultiServerBuilder` registered no sweep, so on a multi-server
host a call whose `Hangup` never reached the host — an AMI user whose event filter drops `Hangup`, or events lost by a
full pump — stayed active for the life of the process: measured on two Asterisk servers, 60 of 60 such calls per
version, and 100 of 100 under 100 simultaneous calls. Both registrations now register, on by default, the sweep a
single-server host already runs, applied to every server of `VerbaraServerPool` on its own: on each
`SessionOptions.ReconciliationInterval` tick (30 s by default), the held calls attached under a server's pool id and
older than `DialingTimeout` (60 s by default) are checked against one `Status` of that server, and a call whose
channels Asterisk no longer reports ends once, with `Metadata["cause"] == "reload"`, the same ending the single-server
sweep gives; `CallEndedEvent` and a durable store see it. Calls Asterisk still reports are never ended, and one
server's failure or disconnection does not stop the others. What a host that did nothing observes: those calls now
end; a server whose held calls include a candidate receives one `Status` per tick (its AMI user needs `system`, `call`
or `reporting` write access, as on a single server); and `GetServices<IHostedService>()` returns one more service.
Sessions of a server that left the pool are not ended; the sweep reports them as unverifiable. Switch the sweep off
with `AddVerbaraSessionsMultiServer(o => o.ReconciliationInterval = Timeout.InfiniteTimeSpan)`. A host that kept its own
loop calling `ReconcileChannelsAsync` over `pool.Servers`, as the earlier documentation advised, should remove it; with
both, each server receives two `Status` per tick. Give every Asterisk of a pool its own `systemname`: two servers
without one issue the same channel ids, which mixes their calls on every `Hangup`, with or without the sweep. See
[the sweep on a multi-server host](docs/guides/call-session-ending-migration.md#the-sweep-on-a-multi-server-host-280).

### Added: the session engine warns when two servers report the same channel id (#403)

`CallSessionManager` keeps one channel-id index and one `linkedid` index for every server attached to it, and Asterisk
channel ids are unique across servers only when each Asterisk has its own `systemname`. Without one, two servers issue
the same ids in the same second and their calls are correlated together with nothing logged: measured on two Asterisk
servers, 200 simultaneous calls opened 101–107 sessions. When a channel arrives from one server with a channel id or
`linkedid` that the indexes already hold for a call of another server, the session engine now logs one Warning per
pair of servers for the life of the process. The Warning names both server ids and the shared id, and tells you to
give every Asterisk its own `systemname` in `asterisk.conf` or, if both server ids watch the same Asterisk, to attach
it once. Later collisions between the same two servers are logged at Debug. Nothing else changes: which session a
channel joins, how calls end, the events published and the public API stay as they were. See
[troubleshooting](docs/guides/troubleshooting.md#multi-server-pools).

### Fixed: registering the session engine twice no longer breaks the health checks (#402)

Registering the session engine twice — for example `AddVerbaraSessions` together with `AddVerbaraSessionsMultiServer`
— made every health-check run throw "Duplicate health checks were registered with the name(s): sessions". The
`sessions` health check is now registered once.

### Fixed: a multi-server pool releases what it started when an add, a removal or its disposal fails (#398)

`VerbaraServerPool.AddServerAsync` called with an id already in the pool no longer logs in to Asterisk first: the id
is checked before connecting, so the duplicate asks for no connection and throws the same
`InvalidOperationException`. Only two adds of the same id racing each other still connect, and the loser disposes its
connection. When the server's start throws — the token is cancelled during the state load, or the AMI session ends
for good under it — the server, its connection and the agent routes the load recorded are released before the
exception reaches the caller, so the id is free for a new add (it used to stay in the pool, and the cancelled
connection stayed logged in). A start that the connection's own reconnect will repair keeps the server, as before.
`RemoveServerAsync` and the pool's `DisposeAsync` dispose each server and its AMI connection in separate attempts: a
server or connection whose disposal throws no longer stops the release of its own connection or of any other server.
Each such failure is logged at Error (`[POOL] Server dispose failed` / `[POOL] AMI connection dispose failed`, with the
server id and the exception) and is not thrown, so a host that disposes the pool goes on to dispose the services
resolved before it. A removal no longer drops an agent's route that now points at another server. No public API
change.

### Added: an AMI event handler that is told when the caller ends the connection (#391)

`IAmiConnection.Subscribe(Func<ManagerEvent, CancellationToken, ValueTask>)` registers an event handler that receives a
token cancelled when the caller ends the connection with `DisconnectAsync` or `DisposeAsync`, and only then. A handler
that honours it no longer holds the caller's close: with a handler taking 6 s, closing took 5,997–6,004 ms (20 of 20)
and now takes 0–4 ms. Handlers subscribed this way and through `OnEvent` are called in the order they subscribed. An
`IAmiConnection` wrapper that does not forward the new member still delivers every event, through the default
implementation, with a token that is never cancelled. A call that passes a literal `null` or `default` to `Subscribe`
no longer compiles (CS0121, ambiguous between the two overloads); on 2.7.0 such a call subscribed a null observer,
which failed on every event and was never reported, and no other call changes meaning or stops compiling. Pass a
typed `IObserver<ManagerEvent>` or the named argument `observer:`. Binary-compatible with 2.7.0.

### Added: a reconnect that gives up logs one Error (#391)

When the AMI connection's reconnect gives up, it logs one Error, `[AMI] Reconnect gave up after <n> attempts; the
connection will not come back`, with the last attempt's exception, before `[AMI] Disconnected`.

### Fixed: an AMI event observer that throws is logged and counted (#391)

An `IObserver<ManagerEvent>` whose `OnNext` threw was swallowed without a trace. It is now logged at Warning
(`[AMI_EVENT] Observer threw on <EventType>`) and counted on `ami.events.observer_faults`; the other observers and
handlers still receive the event.

### Fixed: a connection `AsyncServerSocket` accepted is closed when configuring it fails (#391)

`AsyncServerSocket.AcceptAsync` left the accepted socket open when configuring it threw; it now closes it before the
exception reaches the caller.

### Fixed: cancelling the token passed to `ConnectAsync` after the connect has returned no longer ends the AMI session (#401)

`AmiConnection` linked the caller's `ConnectAsync` token into the session it established, so cancelling that token
later — a timeout that fires after the connect, a phase token cancelled at the end of its phase — was reported as a
connection loss with no cause: with `AutoReconnect` on (the default) the connection announced the loss and logged in
again about 200 ms later; with it off the connection went to `Disconnected` and the next action threw
`AmiNotConnectedException`. The token now cancels the connect only, as `IAmiConnection.ConnectAsync` documents: once the
connect has returned, cancelling it neither ends the session nor announces it lost. This includes the token
`VerbaraServerPool.AddServerAsync` passes to the connect. Cancelling the token while the connect is still in progress
still throws `OperationCanceledException` and releases the socket, and cancelling an action's own token still ends only
that action. A caller that cancelled the connect token, with `AutoReconnect` off, to end the session must now call
`DisconnectAsync` or `DisposeAsync`. No public API change.

### Fixed: a NATS bridge releases everything it opened when it stops or is disposed (#389)

A connection a factory returned after a stop whose time had run out, the bridge's Push bus subscription after a stop
that waited for a slow connect, and — on a disposal without a stop, as when a later hosted service fails to start or
a started host is disposed — the NATS connection and the bus subscription were all left open; a connect abandoned by
a stop or a connect timeout went on to complete and stayed open. A stop or a disposal now releases everything the
bridge opened, and a disposal returns only once the release is done. This restores the bridge's documented clean
drain on stop and its `Dispose()` promise. No public API change.

### Changed: the test Asterisk image builds on a pinned build of each version (#400)

`docker/Dockerfile.asterisk` no longer builds `FROM andrius/asterisk:${ASTERISK_VERSION}`, a tag the publisher points
at a new build every week. `docker/asterisk-base-images.txt` names one build per version by build tag and digest
(22 → 22.10.1 build `6bb254a`, 23 → 23.4.1 build `d0182a6`, 20 → 20.20.1 for local runs), and the Dockerfile takes it
as `ASTERISK_BASE_IMAGE`, defaulting to the 22 line. A hand-run build that passes `ASTERISK_VERSION=23` must also pass
the 23 base, or it fails with "base is Asterisk 22.10.1, not Asterisk 23"; `docs/guides/asterisk-version-matrix.md`
shows the command. No package changes.

### Added: an ARI audio server logs and counts a connection it refuses at its stream limit (#387)

When `AudioSocketServer` or `WebSocketAudioServer` was at `MaxConcurrentStreams`, it closed each further connection
without a trace: with a limit of 2 and 10 callers, 8 of 10 were closed, with 0 log lines and 0 measurements. Each
refusal now writes one Warning, `[AudioSocket] Stream limit reached ({Limit}), rejecting connection` (or
`[WebSocketAudio] …`), and counts `audio.connections.refused` on the `Verbara.Sdk.Ari.Audio` meter. A connection closed
because the server is stopping is not reported as a refusal. No public API change.

### Fixed: a FastAGI connection that closes before sending its request is not served as a request (#384)

A connection that reset or closed before Asterisk's blank line ended the AGI environment block was still handled as a
request. With no bytes at all — a TCP liveness probe, a load balancer's health check, a port scanner — each one logged
a `No script mapped` Warning, counted `agi.scripts.not_found` and opened a `NotFound` span (200 of 200 in a burst of
200 resets, with each of the SDK's mapping strategies); a strategy that maps any request ran its script with a null
`Script`. A peer that sent headers naming a script and then closed before the blank line had that script run (200 of
200, with every strategy). A request is now complete only at that blank line: a connection that ends before it logs
one Debug line, `[AGI] Connection closed before a request was read`, and records no script outcome.
`agi.connections.accepted` still counts it. Well-formed requests are served as before. No public API change.

### Fixed: the Prometheus `/metrics` endpoint serves the metrics again (#388)

On 2.6.1 and 2.7.0 the Prometheus `/metrics` endpoint answered 200 with an empty body as soon as any double-valued
instrument (a histogram; the SDK has 17) had a value: the exporter 1.15.2-beta.1 calls a type OpenTelemetry 1.19.1 no
longer has, and the failure was swallowed without a log. The exporter is now 1.19.1-beta.1. Its output differs from
2.6.0's in ways that come from upstream: no per-sample timestamps in either format; in the text format a `target_info`
series and no `# UNIT` or `# EOF` lines; in OpenMetrics no `otel_scope_info` series, `_created` series,
`escaping=underscores` in the content type, and histogram `le` label values printed as floats (`le="5.0"`, was
`le="5"`). A consumer coming from 2.6.1 or 2.7.0 saw none of this, because the body was empty; only a consumer coming
from 2.6.0 sees these differences. Metric names, unit suffixes included, and values are unchanged. The AOT trim check
now publishes this exporter and fails when the AOT compiler reports a method that will always throw. No public API
change.

### Fixed: a queue caller a reload finds carries its caller number, and Live's queue wait sample counts the wait Asterisk reported (#390)

- **A caller admitted by a load or a reconnect reload carries its caller number.** The reload read each
  `QueueEntry`'s caller number from a header no Asterisk version sends, so `AsteriskQueueEntry.CallerId` was `null`
  for every caller a load or reconnect reload admitted (12 of 12 on Asterisk 20.20.1, 22.9.0 and 23.4.1), while the
  same caller admitted by a live join carried its number. It is now read from `CallerIDNum`, the header Asterisk
  sends and the live join reads; a `CallerID` header fills it only when `CallerIDNum` is absent.
- **`live.queue.wait_time` counts the wait Asterisk reported for a caller a reload found.** Such a caller's sample
  measured only the time since Live handled the snapshot, so a caller who had waited 3 s and left at once recorded
  about 0 ms. The sample now adds the `Wait` Asterisk reported (whole seconds), the same reported wait the session
  layer already counts, so the captured samples go from under 1.5 ms to at least 3000, 2000, 2000 and 1000 ms. A
  live join, and a reported wait that is absent, negative or out of range, keep the previous sample.
- **What a consumer observes changes.** The `CallerId` of an entry a reload admitted now carries the number, the
  same value as a live join, and the `live.queue.wait_time` samples of such callers rise from the time since the
  reload to Asterisk's reported wait plus the time Live held them. `AsteriskQueueEntry.JoinedAt` keeps its meaning.
  No public API change.

### Fixed: ARI audio streams end exactly once, and their server always learns it (#392)

- `IAudioStream.StateChanges` published `Disconnected` twice at the end of every AudioSocket and WebSocket stream (20 of
  20 endings measured); it is now published once, last, after `Error` when an error frame ended the stream.
- A `StateChanges` observer that threw kept the stream registered, counted and holding its `MaxConcurrentStreams`
  place until the server stopped (10 of 10); the server now releases it, the other observers still see the ending, and
  the exception is logged at Error.
- A second AudioSocket identification frame no longer changes `ChannelId`: the first is kept and one Warning per
  session names both ids. Asterisk sends one; this covers a non-conforming peer.
- A peer that leaves before identifying gives its place back at once instead of after `IdleTimeout`.
- A connection that registers after the server's stop has begun is closed instead of announced; a narrow window right
  at the start of the stop remains.
- A second `DisposeAsync` of `AudioSocketServer`, `WebSocketAudioServer` or `AriOutboundListener` no longer throws, and
  a start whose bind failed no longer leaves them reporting running with nothing bound. Null options now throw
  `ArgumentNullException` instead of `NullReferenceException`.
- The Voice AI `AudioSocketServer` rejects at construction a `ConnectionTimeout` that failed every connection: zero, a
  negative value other than `Timeout.InfiniteTimeSpan`, or more than 4,294,967,294 ms. `Timeout.InfiniteTimeSpan` and
  every value that works today stay accepted.

No public API change.

### Fixed: calls already in progress when the host starts have a session (#399)

A host registered with `AddVerbaraSessions` or `AddVerbaraSessionsBuilder` opened no session for a call that was
already up when it started: the first load ran before the session engine was attached, so those calls had no session,
no `CallStartedEvent` and no `CallEndedEvent` until the next reconnect. The engine now attaches before the first load.
Each call in progress at start raises one `CallStartedEvent`, marked `origin=reload`, to subscribers that subscribed
before the host started, exactly as after a reconnect reload, and one `CallEndedEvent` when it hangs up. A call that
starts or ends while the first load is reading gets one session or none, never two. A caller already waiting in a
queue at start also has its queue visit opened from the wait Asterisk reported, in the state Asterisk reported, and the
queue counts it as one offer. A subscriber that subscribes after `StartAsync` returns does not see these events. Hosts
that attach the session manager by hand after starting the server are unchanged. No public API change.

## [2.7.0] - 2026-10-03

### Fixed: a queued call records the queue member who took it (#381)

`CallSession.AgentInterface` was always `null` on a call app_queue connected (100 of 100 on Asterisk 20.20.1, 22.9.0
and 23.4.1), because Asterisk's `AgentConnect` names the member only by its interface and never carries an `Agent`
header. It now holds that interface as app_queue reports it (`PJSIP/agent1`), set before `CallConnectedEvent` is
published so its consumers read it on that delivery, and persisted with the session snapshot. For a `Local/…` member
the value is the `Local` interface (`Local/agent1@from-queue/n`), not the device it dials. The first member is kept if
the call is taken again in a later queue visit. `CallSession.AgentId` and `CallConnectedEvent.AgentId` are unchanged.
The AMI user needs the `agent` read class: without it Asterisk sends none of app_queue's events and no member is
recorded (see `docs/guides/troubleshooting.md` § Missing events).

### Changed — BREAKING: the reconciliation sweep asks Asterisk before it ends a call (#380)

The sweep `AddVerbaraSessions` registers ended calls on its clock alone: a call dialing past `DialingTimeout` (60 s) or
ringing past `RingingTimeout` (120 s) became `TimedOut`, and a call still in `Created` past `DialingTimeout` became
`Failed` with `cause=orphaned`, while Asterisk still had it — so every IVR, voicemail or Voice AI call answered with no
dial and longer than 60–90 s was marked ended while up, and a call that rang long and then talked was reported with no
talk time. It reported nothing at that moment (no `CallEndedEvent` until the legs left) and counted `sessions.timed_out`
twice. A call whose hangup was lost was held for the life of the process. Now the clock only decides when to ask: once a
held call is older than `DialingTimeout` and the channel table holds one of its channels, the sweep reconciles the
server's channels once against Asterisk's `Status` snapshot. A call Asterisk still lists is left exactly as it is; a call
it no longer lists ends as a reconnect's reload ends it — `Completed` if answered, `Failed` otherwise, no `HangupCause`,
`Metadata["cause"] == "reload"`, one `CallEndedEvent`, saved and released after `CompletedRetention`; a queued one is
counted abandoned once. Measured on Asterisk 20.20.1, 22.10.1 and 23.4.1: 0 of 120 live calls ended by the sweep, 120 of
120 calls whose `Hangup` was filtered out ended once and released; at 5,000 channels one snapshot costs 27–31 ms and
3.3 MiB of AMI, with 0 false or missed endings under 2,000 calls at 50/s.
- `sessions.timed_out` and `sessions.orphaned` no longer move; a call the sweep ends is counted once in
  `sessions.completed` or `sessions.failed`.
- Kept and documented as no longer produced: `CallSessionState.TimedOut`, `CallSessionEventType.TimedOut`,
  `SessionMetrics.SessionsTimedOut`, `SessionMetrics.SessionsOrphaned`; `SessionOptions.RingingTimeout` is no longer read.
  Stores still read `TimedOut` as ended.
- The AMI user needs `Status` (`write` with `system`, `call` or `reporting`); a refusal ends nothing and is logged at
  Warning once per AMI session. The sweep skips while the connection is down, over a connection that does not report how
  an action ended (`IAmiConnection.ReportsEventActionOutcome`), and while a load of the same server runs. A held call none
  of whose channels the table holds is left alone.
- `ReconciliationInterval = Timeout.InfiniteTimeSpan` switches the sweep off; any other value of zero or less still fails
  the start. `AddVerbaraSessionsMultiServer` still registers no sweep.

**Migration guide:** [`docs/guides/call-session-ending-migration.md`](docs/guides/call-session-ending-migration.md#the-reconciliation-sweep-and-long-answered-calls)

### Added: `VerbaraServer.ReconcileChannelsAsync` (#380)

Asks Asterisk for its channel snapshot (`Status`), reads it to completion and reconciles the channel table against it —
the channel part of a state load, with no `QueueStatus` or `Agents`. A channel the snapshot omits is removed as a reload
removes it (its call ends with no hangup cause); one that arrives or hangs up during the read is left as the live events
made it. Exceptions are `RequestInitialStateAsync`'s; a refused `Status` reconciles nothing, does not throw, and is a
Warning once per AMI session. Traced as `live channel-reconcile` (`live.channels`, `live.status.refused`), logged at Debug.
See `src/Verbara.Sdk.Live/README.md` § Reconciling the channels.

### Fixed: a stop after disposal does nothing in the session engine's hosted service and the reconciliation sweep (#380)

`SessionManagerHostedService.StopAsync` after `Dispose` threw `ObjectDisposedException` with an already-cancelled token,
or registered on a released source so that a later cancel of the stop token threw; the reconciliation sweep's own
`StopAsync` after disposal cancelled a released source. Both now return at once after disposal; a stop and a disposal
that race take one lifecycle lock. A start after disposal still throws `ObjectDisposedException`.

### Fixed: a queue counts what Asterisk counts — timeouts, the end of a wait, and key exits (#379)

`QueueSession.CallsTimedOut` was never counted, a caller kept counting in `CallsWaiting` after leaving the queue until
it hung up or joined again, and a caller that left with the queue's exit key was counted abandoned, which Asterisk does
not do. The tracker now reads Asterisk's own reports on each queue visit: `CallsAbandoned` moves at app_queue's abandon
report (`QueueCallerAbandon`), `CallsTimedOut` at `QUEUESTATUS` = `TIMEOUT` (inside `CallsAbandoned`), and
`CallsWaiting` drops at the caller's `QueueCallerLeave`, at every exit. Measured on Asterisk 20.20.1, 22.9.0 and 23.4.1
over every way of leaving a queue (320 calls per version): the counts equal app_queue's `Abandoned` and its
`EXITWITHTIMEOUT` count on every call, and `CallsWaiting` equals app_queue's `Calls` 700 ms after every sampled leave.
An older queue snapshot no longer reopens a visit the caller already left (it counted an answered call twice, once as
abandoned), and the queue handlers find the call by `Uniqueid`.

What a consumer observes changes:
- `CallsTimedOut` goes from 0 to Asterisk's timeouts when the AMI user's `read` includes `dialplan` (it stays 0 without
  it; a `manager.conf` `eventfilter` that keeps only `QUEUESTATUS` costs about 1.3 % more bytes — see
  `docs/guides/troubleshooting.md` § Missing events);
- `CallsWaiting` drops at the caller's leave, and, for a caller that left while the AMI connection was down, when the
  reload's completed `QueueStatus` no longer lists it;
- `CallsAbandoned` and `AbandonRate` drop by the key exits, and move at Asterisk's abandon report instead of at the
  hang-up or the next join.

Not changed: a timeout during an AMI outage is counted abandoned, not timed out; after lost events (a reconnect, or a
full event buffer) a leave with no abandon report is counted abandoned at the caller's next join or hang-up unless the
queue connects it, since the SDK cannot tell it from a lost one; over a custom `ICallSessionManager` the tracker counts
as before. No public API changes. See `src/Verbara.Sdk.Sessions/README.md` § Queue metrics.

### Changed — BREAKING: the caller's first ARI connect is bounded (#378)

`AriClient.ConnectAsync` (and `CreateAndConnectAsync`, and the ARI hosted service) waited for as long as the caller's
token allowed when Asterisk took the connection and never answered the WebSocket upgrade. It now dials through the
same 5 s bound as the reconnect loop: such a call fails with `WebSocketException` (inner `TimeoutException`) and
`State = Faulted`, so a host start against a mute Asterisk fails in about 5 s. A failed attempt releases its socket and
cancellation source, and `AriClientFactory.CreateAndConnectAsync` disposes the client whose connect threw.

**Migration guide:** [`docs/guides/ari-connection-state-and-accept-loop-migration.md`](docs/guides/ari-connection-state-and-accept-loop-migration.md)

### Changed — BREAKING: the `ari` health check reads like the AMI checks (#378)

`Connected` is `Healthy`; `Reconnecting`, `Connecting` and `Initial` are `Degraded` (they were `Unhealthy`, except
`Reconnecting`); `Disconnecting`, `Disconnected` and `Faulted` are `Unhealthy`. Its data carries `ariState`, and its
description reads `ARI <State>…` (was `ARI state: <State>`).

**Migration guide:** [`docs/guides/ari-connection-state-and-accept-loop-migration.md`](docs/guides/ari-connection-state-and-accept-loop-migration.md)

### Changed — BREAKING: a caller's ARI `DisconnectAsync` or `DisposeAsync` delivers none of the events still buffered (#378)

`DisposeAsync` delivered the whole buffer before returning (200 events at 250 ms each took about 50 s), and
`DisconnectAsync` returned while the buffer kept flowing. Both now wait for the event in progress, then skip the rest,
count them once on `ari.events.dropped` with `reason=caller_ending`, and log `[ARI] Discarded on caller ending:
count=<n>` at Warning. A lost connection still delivers its buffer in order. Each connection now has its own buffer: a
`ConnectAsync` after a `DisconnectAsync` started a second consumer on the same buffer, and events were reordered in 5
of 10 measured runs.

**Migration guide:** [`docs/guides/ari-connection-state-and-accept-loop-migration.md`](docs/guides/ari-connection-state-and-accept-loop-migration.md)

### Fixed: a full ARI event buffer is counted (#378)

`ari.events.dropped`, `AriEventPump.DroppedEvents` and `OnEventDropped` could never fire on the drop-oldest buffer.
They now count each event the full buffer drops, with `reason=buffer_full`.

### Changed — BREAKING: a Realtime function call is bounded by `FunctionCallTimeout` (#378)

A function handler that ignored its token held the session for ever, with the caller in silence. New
`OpenAiRealtimeOptions.FunctionCallTimeout` (default 30 s, validated positive and finite): a function that outlasts it
is answered `{"error":"timeout"}`, logged at Warning, counted on `openai_realtime.function_calls.timed_out`
(`RealtimeMetrics.FunctionCallsTimedOut`), published once on `RealtimeFunctionCalledEvent`, its token cancelled, and no
longer awaited. A conversation the host cancels no longer waits for a function still running.

**Migration guide:** [`docs/guides/voice-bounds-migration.md`](docs/guides/voice-bounds-migration.md)

### Changed — BREAKING: speech-provider timeouts accept only 1–600 seconds (#378)

The providers' `ConnectTimeoutSeconds` and LMNT's `HttpTimeoutSeconds` accepted any value: `0` failed every call and
`-1` threw from a timer. They are now rejected, naming the option, by the options validator (when first resolved), the
public constructors and before each connect. New `DeepgramOptionsValidator` (STT) and `ElevenLabsOptionsValidator`,
registered by `AddDeepgramSpeechRecognizer` and `AddElevenLabsSpeechSynthesizer`, also enforce the `ws(s)://`
`BaseUri` both options already declared.

**Migration guide:** [`docs/guides/voice-bounds-migration.md`](docs/guides/voice-bounds-migration.md)

### Fixed — BREAKING: a call answered without a dial ends `Completed`, and a queued call is connected only when the queue reports it (#377)

When the dialplan or an AMI originate answered a call and nothing dialed it onward or queued it, the session stayed
`Created` and ended `Failed` even at `NormalClearing`, with no talk time — measured on Asterisk 20.20.1, 22.9.0 and
23.4.1 for an IVR hung up by either side and for an originate answered by an endpoint or a `Local` channel. Other
calls of that shape follow the same rule: Voice AI handed to the `AudioSocket()` application or to Stasis after
`Answer()`, or a voice broadcast. Such a call now ends `Completed` at `NormalClearing`, with `ConnectedAt` taken from
the observed answer, so `TalkTime` is reported. A state reload that proves it gone ends it `Completed` with the reload
marker and no cause, as it does a connected call. Dialed calls, queued calls a member took, and calls that were never
answered end exactly as before.

A queued call that no member took no longer passes through `Connected` when a member's leg answers or joins the bridge
without the queue reporting a connection (measured with a pooled agent that never acknowledged): it ends `Failed`, with
no `ConnectedAt`, no `TalkTime` and no `Connected` step. The `ConnectedAt` of a queued call a member took is now
app_queue's `AgentConnect` — the same instant `CallConnectedEvent` carries — no longer the member leg's answer.

**BREAKING:** the answered-without-a-dial calls move from `sessions.failed` to `sessions.completed` and carry a talk
time; the queued calls nobody took lose the talk time they reported.

**Migration guide:** [`docs/guides/call-session-ending-migration.md`](docs/guides/call-session-ending-migration.md)

### Fixed: a snapshot never brings back a call that ended, and a call is opened once (#376)

A state reload reads the channels with `Status` while events keep arriving. Up to 2.6.1, a channel that hung up while
that answer was read was put back from the older snapshot: Live raised `ChannelAdded` for it again, and Sessions held it
as a second copy of a leg in its call, or as a ghost call for a channel it had never held; with that leg up the call
never ended. Measured at 5,000 channels and 50 calls/s: 292 channels re-admitted and 147 sessions holding one leg twice
per run. A call that started during a reload could also be opened twice for one `linkedid`. Now every hangup seen
while a reload reads `Status`, and a channel another reload removed meanwhile, is newer than the snapshot and stays
gone; a channel is admitted once, whether the snapshot or its `Newchannel` comes first; a `linkedid` holds one call
(0 re-admissions, 0 duplicate legs, 0 missed endings on the same runs).

What a consumer observes changes:
- a second `Newchannel` for a channel Live already holds raises nothing (no second `ChannelAdded`, the held instance kept);
- a leg that arrives after its call ended opens a new call, and `GetByLinkedId` returns that live call; the ended call
  keeps its participants and its ending.

Not changed: under event backlog a reload can still end a call before its `Hangup` is processed — on time, with
`cause` = `reload`, without the hangup's cause. See `docs/guides/troubleshooting.md`.

### Fixed — BREAKING: a lost AMI connection can be connected again (#375)

With `AutoReconnect` off, or after the reconnect gave up, a `ConnectAsync` made on seeing the loss raced the loss's
cleanup: it failed (300 of 300 from a `StateChanged` handler on `Disconnecting`), leaked the lost session's socket
(26–43 of 300), failed even on seeing `Disconnected` (3–7 of 300), and in about 1 of 3,100 runs returned success
before the old cleanup tore the new session down. The loss's ending is now recorded together with its
`Disconnecting`, and a `ConnectAsync` made while the lost session is being released waits for that release, then
connects (1,800 of 1,800, no leaks). Three observable changes:
- a `ConnectAsync` that threw at once can now wait up to `ConnectionTimeout` before connecting, or before throwing the
  same `OperationCanceledException` as before if the release does not finish;
- a `DisconnectAsync`/`DisposeAsync` during that wait gives the waiting connect `ObjectDisposedException`;
- a `StateChanged` or `Lost` handler that blocks on `ConnectAsync` holds the notification queue for up to that bound.

A connect from inside the connection's own event dispatch still throws at once.

**Migration guide:** [`docs/guides/ami-connection-state-and-health-migration.md`](docs/guides/ami-connection-state-and-health-migration.md)

### Changed — BREAKING: `AmiConnectionOptions.ConnectionTimeout` must be positive and finite (#375)

It must be greater than zero and at most `int.MaxValue` ms, whether or not `AutoReconnect` is on: the options
validator and the constructor reject anything else, naming the option. A value changed after construction is rejected
by the next `ConnectAsync` (`ArgumentOutOfRangeException`) and ends a running reconnect once instead of retrying for
ever. The option also bounds the wait above, so a connect can take up to twice its value.

**Migration guide:** [`docs/guides/ami-connection-state-and-health-migration.md`](docs/guides/ami-connection-state-and-health-migration.md)

### Changed — BREAKING: the `ami` health check reads like `live` (#375)

`AmiHealthCheck` reported `Unhealthy` on every reconnect attempt and at start-up while `live` reported `Degraded`:
during a 20 s Asterisk outage where the host's address disappeared, `/health` answered 503 for about 6.3 s, and a
liveness probe with a 1 s period failed every time. Now `Connected` is `Healthy`; `Reconnecting`, `Connecting` and
`Initial` are `Degraded`; `Disconnecting` and `Disconnected` are `Unhealthy`. Its data gains `amiState`.

**Migration guide:** [`docs/guides/ami-connection-state-and-health-migration.md`](docs/guides/ami-connection-state-and-health-migration.md)

### Added: an event-generating action's outcome through `IAmiConnection` (#375)

`IAmiConnection.SendEventGeneratingActionAsync(ManagerAction, EventActionOutcome?, CancellationToken)` and
`IAmiConnection.ReportsEventActionOutcome`, as default members, public on `AmiConnection`. `EventActionOutcome` is now
public in `Verbara.Sdk` (same namespace, forwarded from `Verbara.Sdk.Ami` so Live 2.6.x binaries still bind) and gains
`Reported`. A wrapper that does not forward, or a mock (which does not run default members), answers
`ReportsEventActionOutcome == false`; read it before calling the outcome overload.

### Fixed: Live trusts a refused or cut-short `Status` the same way through a wrapped connection (#375)

Through a forwarding wrapper of `IAmiConnection`, a refused `Status` and a `Status` cut short by the end of the session
now end no channel and no call, as they already did over `AmiConnection`.

### Added: an SSE event whose topic path does not parse is logged once (#374)

An event whose non-empty `TopicPath` is not a valid topic (for example `a..b`) was skipped by every stream without a
trace. It is still delivered to no stream, and never falls back to its event type; the endpoint now logs one Warning
per such event (EventId 4, category `Verbara.Sdk.Push.AspNetCore.SsePushEndpoints`), however many streams evaluated
it, with the event type and topic path percent-encoded.

### Fixed: the SSE stream hands its authorizer and delivery filter the subscriber's user, roles and permissions (#374)

`SubscriberContext.Roles` and `Permissions` were always empty, so an authorizer that decides by role or permission
denied every grant; and under `JwtBearer`'s default `MapInboundClaims = true`, which renames `sub`, the user was null,
so no user-targeted event and no `{self}` pattern was ever delivered. The stream now reads all four from the
authenticated principal (next entry). An authorizer written in the negative form ("deny when the subscriber has
role X") starts denying.

**Migration guide:** [`docs/guides/push-stream-and-webhook-options-migration.md`](docs/guides/push-stream-and-webhook-options-migration.md)

### Added: `SsePushStreamOptions` claim-type lists for the SSE subscriber (#374)

`TenantIdClaimTypes` (default `tenantId`), `UserIdClaimTypes` (`sub`, `ClaimTypes.NameIdentifier`), `RoleClaimTypes`
(`ClaimTypes.Role`, `role`, `roles`, plus each identity's own `RoleClaimType`) and `PermissionClaimTypes`
(`permission`). Tenant and user take the first listed type with a value; roles and permissions are unions; claim types
compare ignoring case, values ordinally and whole. `AddVerbaraPushAspNetCore` validates them at start (tenant and user
lists non-empty, no blank entry). `tid` is deliberately not a default. Configuration binding appends to the defaults;
assign the list in code to replace them.

### Changed — BREAKING: a voice session ends when its handler does, and the broker's stop ends live sessions and waits for them (#373)

When `HandleSessionAsync` returned, threw, or the Realtime vendor closed, `VoiceAiSessionBroker` left the line open:
on 2.6.1 the channel and the caller stayed up in digital silence, 360 of 360 calls at 15 s and 30 of 30 at 300 s
(Asterisk 20, 22 and 23). The broker now ends the session — a hangup frame if it is still live, then the close —
within 8 ms of the handler returning: with `AudioSocket()` the dialplan continues at the next priority (180 of 180),
with ARI `externalMedia` the app receives `StasisEnd` (180 of 180). A handler that returns early and keeps using the
session in the background loses its line. The broker's `StopAsync` now ends every live session with a hangup frame
and waits for its handlers, bounded by the stop token (before, it returned while handlers ran and the server's stop
closed their connections without a frame); a direct caller that passes `CancellationToken.None` can block until the
handlers finish. Disposal stays synchronous; a start after disposal throws `ObjectDisposedException`.

**Migration guide:** [`docs/guides/voice-session-ending-migration.md`](docs/guides/voice-session-ending-migration.md)

### Added: `stt.transcriptions.cancelled` and `tts.syntheses.cancelled` (#373)

Each carries a `voiceai.ending` tag: `session-cancelled`, `barge-in`, `disposal` or `far-end`.

### Changed — BREAKING: a turn that ends early is counted as cancelled, not completed (#373)

A turn cancelled mid STT or TTS by the host was counted nowhere (`started=1, completed=0, failed=0`, 30 of 30), and a
barge-in, a disposal or a far-end hangup during TTS was counted as `completed`. Every turn now satisfies
`started = completed + failed + cancelled` for each of STT and TTS. The migration guide gives the formula that
recovers the old `tts.syntheses.completed` figure from the new tag.

**Migration guide:** [`docs/guides/voice-session-ending-migration.md`](docs/guides/voice-session-ending-migration.md)

### Fixed — BREAKING: the AudioSocket server never exceeds `MaxConcurrentSessions` (#373)

A burst could pass the limit: a cap of 3 reached 4 in 4 of 100 bursts and 5 in 1. A connection beyond the limit is now
refused with a hangup frame, and a re-entry with the same id still takes its holder's place. A deployment that ran past
its limit now refuses at the limit.

### Changed: `AudioSocketSession.HangupAsync` is idempotent (#373)

On a session that has already ended it completes as a no-op; it threw `ObjectDisposedException` (20 of 20). A hangup
and an audio write no longer interleave on the wire.

### Fixed: the AudioSocket server's and the broker's start, stop and disposal (#373)

A second `AudioSocketServer.StartAsync` replaced its listener without stopping the first; it is now a no-op, and so is
a start after a stop. A start after disposal throws `ObjectDisposedException`. A stop after disposal threw
`ObjectDisposedException`; it is now a no-op for both the server and the broker. A connection that identified itself
while the server was stopping could still be announced; it is now refused.

### Fixed: a Realtime session ended by the host never faults after the bridge is disposed (#373)

An event a Realtime session raised after the bridge was disposed threw `ObjectDisposedException` and was counted in
`openai_realtime.sessions.failed`; it is dropped and logged at Debug. A session the host cancels after the caller hung
up returns only after both of its loops have ended; before, the output loop faulted unobserved.

### Security — BREAKING: an SSE stream request is served only the topics it asked for and was allowed (#371)

When every `topic` a client named was denied by `ISubscriptionAuthorizer`, or failed to parse, the stream that
`MapPushEndpoints` serves asked the authorizer about `**` instead and, if that was allowed, subscribed the client to
every event of its tenant: with a deny-list authorizer, a request for exactly `billing.**` received `billing.**` and
everything else. This closes that authorization bypass. In 2.6.1 it was reachable only on a host with
`AllowSynchronousIO = true` (on a default Kestrel host every stream request answered `500`, next entry) and a custom
authorizer that denies topics but allows `**`; the default authorizer allows everything. Tenant and user isolation
held throughout. The endpoint now decides before it writes or subscribes:
- a topic that does not parse → `400`, and the authorizer is asked nothing;
- only the named topics are authorized; a request with no topic asks for `**`;
- every topic denied → `403 Subscription denied.`, with the authorizer's reason logged once at Warning and never sent;
- a partial denial is served, with `X-Push-Denied-Topics` listing the denied topics, percent-encoded.
- an event published without a topic path no longer reaches every admitted stream of its tenant: it is matched by its
  event type against the allowed topics, and reaches only streams allowed `**` when its type is not a valid topic; an
  event whose topic path is not a valid topic is delivered to no stream (#374).

This withdraws the contract the package README stated in 2.6.1 (an authorizer that scopes subscribers "must therefore
also decide `**`").

**Migration guide:** [`docs/guides/push-stream-and-webhook-options-migration.md`](docs/guides/push-stream-and-webhook-options-migration.md)

### Fixed: the SSE stream works on a default Kestrel host, and one slow client no longer stalls the bus (#371)

The stream flushed synchronously, which Kestrel refuses unless `AllowSynchronousIO = true`, so every stream request on
a default host answered `500`. It also wrote each event on the bus's dispatch loop while the heartbeat wrote from
another thread: a client that stopped reading held every subscriber behind it (another subscriber received 266 of
2,000 events), and a slow one could receive torn frames. Every write is now asynchronous, through one writer per
connection that writes whole frames; the bus never waits for a client. A disconnect or reset ends the stream cleanly.
A CR or LF in an `event:` value is written as `%0D`/`%0A`.

### Changed: each SSE connection's queue is bounded at 1 MiB, dropping the oldest frames and reporting the gap (#371)

Each connection queues at most `SsePushStreamOptions.MaxQueuedBytesPerConnection` bytes of UTF-8 frames (new public
option, default 1 MiB, validated at start). Without a bound, a client that stops reading cost the server about 53 MB
per minute at 1,000 events/s, and Kestrel never cut it. At the bound the oldest frames are dropped, and before its next
event the client receives one `event: .gap` / `data: {"dropped":N}` with the number of event frames dropped.
Heartbeats are outside the bound. A single frame larger than the bound is delivered whole, alone. `.gap` is reserved:
an event so named is written `%2Egap`. Drops are counted on `asterisk.push.sse.events.dropped` (meter
`Verbara.Sdk.Push`) and logged once per gap episode at Warning.

**Migration guide:** [`docs/guides/push-stream-and-webhook-options-migration.md`](docs/guides/push-stream-and-webhook-options-migration.md)

### Changed: a push delivery continues the publisher's trace (#371)

`push deliver <eventType>` started a root span (0 of 30 deliveries in the publishing request's trace), so a webhook
POST or a NATS publish made during delivery was outside that trace; a bus first resolved inside an activity put every
later delivery in that one trace. The delivery span is now a child of the event's `Metadata.TraceContext` (30 of 30),
and the dispatch loop no longer inherits its builder's activity. An event with no, or an unparseable, trace context is
still delivered under a root span. With a parent-based sampler, deliveries now follow the publisher's decision.

### Changed — BREAKING: webhook delivery options that can never deliver are rejected (#371)

These values were accepted, and with them a delivery that failed once was lost silently (0 of 10 delivered, no
`Error`, `dead_letter` 0) or nothing was ever delivered: `MaxDelay` below `InitialDelay`; a negative `InitialDelay`; a
delay above `int.MaxValue` ms; `MaxRetries` below 0; a `TimeoutPerAttempt` of zero or less, or above `int.MaxValue`
ms (other than `Timeout.InfiniteTimeSpan`). `AddVerbaraPushWebhooks` now fails the host start with an
`OptionsValidationException` naming the option, and both `WebhookDeliveryService` constructors throw
`ArgumentOutOfRangeException` whose `ParamName` is the option. The defaults are accepted. Upgrade: fix the value the
exception names.

**Migration guide:** [`docs/guides/push-stream-and-webhook-options-migration.md`](docs/guides/push-stream-and-webhook-options-migration.md)

### Fixed: a failed webhook backoff or dispatch is dead-lettered or logged, never left in an unobserved task (#371)

- A retry delay made unusable after start dead-letters that delivery with one `Error` (EventId 8); later events are
  delivered.
- An event whose `TopicPath` does not parse logs one `Error` (EventId 9) instead of faulting the dispatch task.
- A delivery that fails outside its attempts is dead-lettered with `Error` (EventId 10).

### Changed: a destroyed bridge is released ten minutes after its destruction (#370)

`BridgeManager` held every destroyed bridge until the next reconnect, about 1.9 KB each: 50,000 bridges over a
simulated day left 50,000 held and 96.6 MB of heap. Now `GetById` still finds a destroyed bridge for 10 minutes, then
the next bridge create or destroy releases it (no timer): the same day leaves 348 held and about 707 KB. A
`BridgeDestroyed` subscriber that throws no longer keeps a bridge held. `BridgeCount` keeps its value, every bridge
created since the last `Clear()` (active plus destroyed), and its documentation now says so.

### Added: `BridgeManager.ActiveBridgeCount` (#370)

The number of bridges not yet destroyed (the size of `ActiveBridges`), read in O(1).

### Added: an AMI connection announces every state it takes on `IAmiConnection.StateChanged` (#368)

`StateChanged` raises one `AmiConnectionStateChange` per state the connection takes, in order, with `Previous`,
`Current`, `Cause` and `ByCaller`, plus `IsLoss` and `IsFinal`. It shares one ordered queue with `ConnectionLost` and
`Reconnected`, so a reconnect's change to `Connected` arrives before its `Reconnected`. The reconnect loop's give-up,
which used to be silent, is announced once as a final `Disconnected` carrying the last failed attempt's exception
(`AmiAuthenticationException` against Asterisk 22.9.0 and 23.4.1, 5 of 5 runs each). A loss without `AutoReconnect`
ends carrying the loss's cause.

### Added: a notification handler that has not returned after 30 s is logged (#368)

A `StateChanged`, `ConnectionLost` or `Reconnected` handler still running after 30 s is logged once at Warning:
`[AMI] A {Event} handler has not returned after 30 s; later notifications wait for it`. Nothing is skipped and no
option is added; before, a handler that never returned held every later notification with no log line.

### Fixed — BREAKING: a failed `ConnectAsync` leaves the connection `Disconnected` and releases its socket (#368)

A caller's `ConnectAsync` that threw left `State` at `Connecting` and the attempt's socket open (20 of 20 runs). It
now leaves `Disconnected`, disposes the socket once, and announces `Connecting → Disconnected` with the cause. This
restores what `docs/guides/troubleshooting.md` documents: `Connecting` only "while a connect attempt runs". A connect
overtaken by the caller's own `DisposeAsync`/`DisconnectAsync` now throws `OperationCanceledException` (it threw
`NullReferenceException` and could leave a disposed connection reading `Connected` with its event pump running).

**Migration guide:** [`docs/guides/ami-connection-state-and-health-migration.md`](docs/guides/ami-connection-state-and-health-migration.md)

### Changed — BREAKING: `ConnectAsync` on a live session is refused (#368)

`ConnectAsync` on a connection that is `Connected`, `Reconnecting` or `Connecting` throws `InvalidOperationException`
and changes nothing. Before, it dialled a second socket and replaced the live session without releasing it (3 of 3
cases, 20 of 20 runs); while `Reconnecting` it raced the reconnect loop. Upgrade: call `ConnectAsync` once, or after
`DisconnectAsync` returns; let `AutoReconnect` own the reconnect.

**Migration guide:** [`docs/guides/ami-connection-state-and-health-migration.md`](docs/guides/ami-connection-state-and-health-migration.md)

### Changed — BREAKING: the `live` health check reads its AMI connection first (#368)

`LiveHealthCheck` reported `Healthy` from the table it holds, even with the AMI connection lost or given up. It now
reads `server.Connection.State` first: `Reconnecting`, `Connecting` and `Initial` report `Degraded` ("Live state is not
being updated: AMI {state}"); `Disconnecting` and `Disconnected` report `Unhealthy`; `Connected` is unchanged. Its
data gains `amiState`. A liveness probe pointed at `live` now sees `Unhealthy` after a disconnect or a give-up.

**Migration guide:** [`docs/guides/ami-connection-state-and-health-migration.md`](docs/guides/ami-connection-state-and-health-migration.md)

### Changed — BREAKING: a multi-server host gets the `verbara-pool` health check (#368)

`AddVerbaraMultiServer` registered no health check for the pool's servers. It now registers the new public
`VerbaraServerPoolHealthCheck` as `verbara-pool`, untagged, once however many times it is called: every server
`Connected` or an empty pool → `Healthy`; every server `Disconnecting`/`Disconnected` → `Unhealthy`; otherwise
`Degraded`. Its data maps each server id to its state. An unfiltered `/health` endpoint now includes it; point liveness
at a tag-filtered endpoint.

**Migration guide:** [`docs/guides/ami-connection-state-and-health-migration.md`](docs/guides/ami-connection-state-and-health-migration.md)

### Changed — BREAKING: an ending called from a task a notification handler left running waits for the dispatch (#368)

A `DisconnectAsync`/`DisposeAsync` called from a task that a `StateChanged`, `ConnectionLost` or `Reconnected` handler
started and left running was treated as an ending from inside the handler and did not wait. It now waits for the
dispatch in progress once that dispatch has returned, like any other caller. A handler that must end the connection
should call `DisconnectAsync`/`DisposeAsync`, not await the stored task of an ending it did not call; awaiting it
makes the handler and the ending wait for each other.

**Migration guide:** [`docs/guides/ami-connection-state-and-health-migration.md`](docs/guides/ami-connection-state-and-health-migration.md)

### Fixed: a `Reconnected` still queued is not delivered after the caller ends the connection (#368)

`IAmiConnection.DisconnectAsync` documents that it "raises no `Reconnected`", but a `Reconnected` already queued when
the caller's `DisconnectAsync`/`DisposeAsync` was recorded was still delivered. It is now dropped.

### Fixed: a send racing the caller's ending throws `AmiNotConnectedException`, and `DisposeAsync` no longer hangs on a blocked send (#368)

`IVerbaraServer.StartAsync` and `RequestInitialStateAsync` document `AmiNotConnectedException` when the AMI session
ends. A send overtaken by the caller's `DisposeAsync`/`DisconnectAsync` (or a loss the connection will not come back
from) threw `NullReferenceException` instead (20 of 20 runs on the loopback transport; 17 of 20, plus 3
`TaskCanceledException`, on the piped one). It now throws `AmiNotConnectedException` with the state. `DisposeAsync`
waited forever when a send was blocked by a peer that stopped reading; its Logoff now gives up after 2 s and the
dispose completes.

### Changed — BREAKING: a reconnect option the backoff cannot use is rejected while AutoReconnect is on (#363)

With `AutoReconnect` on, `ReconnectMultiplier` below 1.0 (or NaN/∞), `ReconnectMaxDelay` below `ReconnectInitialDelay`,
a negative delay, a delay above `int.MaxValue` ms (≈24.8 days), or a negative ARI `MaxReconnectAttempts` passed
validation and left the connection `Reconnecting` for ever with no dial and no log line (20 of 20 runs per client;
a 60-day delay killed the ARI loop 10 of 10 and AMI silently clamped it to 24.8 days). Now:
- `AmiConnectionOptions`/`AriClientOptions` validation fails start-up naming the option, and the `AmiConnection` and
  `AriClient` constructors (factories and `VerbaraServerPool.AddServerAsync` included) throw
  `ArgumentOutOfRangeException` whose `ParamName` is the option. With `AutoReconnect` off nothing is checked except
  AMI's `MaxReconnectAttempts`, which must be 0 or more as before.
- A backoff that still fails in the loop (options changed after construction) ends it once, loudly:
  `ReconnectBackoffFailed` at Error, then AMI `Disconnected` / ARI `Faulted`.
Upgrade: fix the value the exception names. Accepted values: docs/guides/high-load-tuning.md#reconnection-tuning.

**Migration guide:** [`docs/guides/reconnect-options-migration.md`](docs/guides/reconnect-options-migration.md)

### Changed — BREAKING: AMI `MaxReconnectAttempts = N` makes N reconnect attempts, not N − 1 (#363)

AMI made 0/1/3 connects for N = 1/2/4 while ARI made 1/2/4; `= 1` never reconnected. AMI now checks the limit before
each backoff: N attempts, N `[AMI] Reconnecting` and N `[AMI] Reconnect attempt failed` lines, then `Disconnected` with
no further delay. Against Asterisk 20/22/23, N = 4 made 4 connects in 60 of 60 runs (3 before). The give-up comes one
failed attempt later: 17.2–18.8 s with 1 s ×2 (was 17.2–17.6 s), 8.1–9.2 s with 0.5 s ×2 capped at 2 s (was 7.0–8.2 s),
from Asterisk's restart with the credentials rejected. Upgrade: set N − 1 to keep the old number of attempts.

**Migration guide:** [`docs/guides/reconnect-options-migration.md`](docs/guides/reconnect-options-migration.md)

### Fixed — BREAKING: options set through AddVerbara reach the AMI and ARI clients (#363)

`AddVerbara(o => …)` copied 6 AMI and 4 ARI options and dropped the rest; `AddVerbara(configuration)` read only those
keys. `MaxReconnectAttempts = 3` arrived as 0 (retry for ever). Now the inline overload copies every option (18 AMI,
10 ARI, `ConfigureAudioServer` included) and the configuration overload binds the whole `Asterisk:Ami` and
`Asterisk:Ari` sections with the configuration-binding source generator (AOT-clean; invariant culture; a value that
cannot be converted throws `InvalidOperationException` naming its key). What changes for a host:
- every option it set starts to apply: a finite `MaxReconnectAttempts`, ARI `AutoReconnect = false`, delays, timeouts,
  heartbeat, `EventPumpCapacity`;
- a `Configure<AmiConnectionOptions>`/`Configure<AriClientOptions>` placed before `AddVerbara` no longer survives (one
  placed after it still wins);
- `Verbara.Sdk.Hosting` now depends on `Microsoft.Extensions.Configuration.Binder`.
The guides named `"AmiConnection"`/`"AriClient"` sections and `options.AmiConnection.*`, which nothing reads, and the
Hosting README's `appsettings.json` (`ApplicationName`, `Agi:Port`) failed start-up validation; they now use
`Asterisk:Ami`, `Asterisk:Ari`, `Application` and `AgiPort`.

**Migration guide:** [`docs/guides/reconnect-options-migration.md`](docs/guides/reconnect-options-migration.md)

### Fixed: `BackoffSchedule.Compute` with a zero base delay threw once the multiplier's power overflowed (#363)

`0 × ∞` gave NaN and `TimeSpan.FromMilliseconds` threw, so a reconnect with `ReconnectInitialDelay = 0` and a large
multiplier ended after ~95 attempts. A zero base now backs off zero at every attempt.

### Fixed — BREAKING: every originate Asterisk accepted ended in a timeout, and events that carry a Response header never reached OnEvent (#362)

`AmiMessage.IsResponse` was true for any message with a `Response` header, so an event that also carries one was taken
for an action response and dropped. `OriginateResponse` is such an event, so `VerbaraServer.OriginateAsync` threw
`OperationCanceledException` at `DefaultEventTimeout` (5 s) for every originate Asterisk accepted: 240 of 240 on
Asterisk 20.20.1, 22.9.0 and 23.4.1.

- A message with an `Event` header is now an event: `AmiMessage.IsResponse` is false when `Event` is present. Measured
  on 20/22/23: no response carries `Event`.
- Newly delivered to `OnEvent`, observers and event collectors: `OriginateResponse`, `ChallengeResponseFailed` (to a
  user with `security` read), and a `UserEvent` sent with a `Response` header. They are counted in
  `ami.events.received`, no longer in `ami.responses.received`. A handler that must not see them filters on type.
- `SendEventGeneratingActionAsync` for an async `Originate` yields its `OriginateResponse` and ends, instead of
  waiting for the event timeout.
- An `OriginateResponse` that arrives before the originate's own response no longer completes
  `SendActionAsync(Originate)` with `Failure`. Not seen on the wire (240 of 240 had the response first).
- Over an `AmiConnection`, `OriginateAsync` waits up to the originate's `Timeout` (30 s by default) plus
  `DefaultResponseTimeout`, so a destination that rings past `DefaultEventTimeout` still returns its outcome (measured
  ≈8 s answered, ≈12 s unanswered). Any other `IAmiConnection` keeps its own bound. No API signature changes.

### Fixed: a Live load whose Status Asterisk refused ended every live call (#362)

For an AMI user whose `write` allows none of `system`, `call` or `reporting`, Asterisk refuses `Status` with
`Permission denied`. The load read the refusal as "no channels" and removed every held channel, and Sessions emitted
`CallEnded` for calls still up (60 of 60). A refused `Status` now reconciles nothing: no channel is removed and no
call is ended. The load still loads queues and agents. It logs `[LIVE] Status refused: <message>; the channel table
was not reconciled …` once at Warning and tags the load's activity `live.status.refused`. Grant the user `Status` so a
load can reconcile again; until then a channel that ended during an outage stays held. A hand-written `IAmiConnection`
passed to `VerbaraServer` still reads a refusal as an empty snapshot.

### Fixed: an OnEvent handler that threw stopped every later event of its session (#362)

A handler that threw, or whose task faulted, ended the event pump's consumer: from then on the session delivered
nothing, silently, and every later event was dropped as `buffer_full`. Each handler is now guarded. A failure is
logged once at Warning, `[AMI_EVENT] OnEvent handler threw on {EventType}`, with the exception, and counted on the new
`ami.events.handler_faults` counter. The other handlers and the observers still receive that event, and delivery goes
on.

### Changed — BREAKING: AmiConnection.OnEvent awaits every handler, not only the last one (#362)

`OnEvent` was a multicast delegate, whose invoke returns only the last handler's task, so an earlier slow handler was
never awaited. Every handler is now started in subscription order and every one is awaited before the next event. A
slow handler holds delivery whatever its position, which can create `buffer_full` drops that did not happen before:
one first handler of about 1 s and a burst gave 900 of 1,000 at capacity 100, and 5,000 of 25,000 at the default
capacity. `OnEvent`'s signature, `+=` and `-=` are unchanged; removing a handler subscribed twice removes its last
subscription.

**Migration guide:** [`docs/guides/onevent-await-all-migration.md`](docs/guides/onevent-await-all-migration.md)

### Changed — BREAKING: a caller's `DisposeAsync` or `DisconnectAsync` no longer delivers the AMI events still buffered (#360)

Ending an `AmiConnection` delivered every event still in its event pump before the call returned: the pump looked
at its cancellation only while waiting for a new event, never between the events it held. With 20 events buffered
and a 250 ms handler, a caller's `DisposeAsync` waited about 5.3 s and its handler received all 20 after asking to
close; the pump alone took about 241 s to release 20,000 events at 10 ms each. A host could not cut that wait: the
token it passes to `DisconnectAsync` bounds only the Logoff write.

- **A caller's ending now waits for the event whose handler is running, if any, and delivers none of the events
  still buffered** (0 of 20 in the same setup), wherever it lands: with the connection up, while a lost connection
  is delivering its buffer, during the reconnect's backoff, or when it joins the ending of a loss without
  `AutoReconnect`. A caller closing 500 ms into a loss's drain used to wait about 4.8 s and receive 19 events; it
  now returns after the event in progress and receives none.
- **A connection lost without the caller's ending is unchanged:** its buffered events are still delivered, in
  order, before the redial or `Disconnected`.
- **The discarded events are counted and logged.** One Warning per ending, `[AMI_EVENT] Discarded on caller ending:
  count={Count}`, and one measurement of the count on `ami.events.dropped`, which now carries a `reason` tag:
  `caller_ending` for these, `buffer_full` for the existing full-buffer drops. **An alert on
  `ami.events.dropped > 0` must filter on `reason=buffer_full`**, or it fires on every close that finds events
  buffered. The instrument's description changes with it.
- An ending asked from inside a handler already delivered no later event; those skipped events are now counted and
  logged the same way, after the handler returns, and `AsyncEventPump.ProcessedEvents` no longer counts them.
- `AsyncEventPump.DisposeAsync` (public) stops after the event in progress too. A direct user that needs the buffer
  delivered stops enqueueing and waits for `PendingCount` to reach 0 before disposing.
- No API signature changes; the event in progress is still awaited (a handler that receives the ending's token is
  a separate change).

**Migration guide:** [`docs/guides/ami-caller-ending-buffered-events-migration.md`](docs/guides/ami-caller-ending-buffered-events-migration.md)

## [2.6.1] - 2026-09-29

### Fixed — BREAKING: the Voice AI session broker could not stop the sessions it started, and kept dispatching after it stopped (#334)

- **A session handler's token is now cancelled when the host stops ungracefully or is torn down.** The
  broker handed each `ISessionHandler` the token its `StartAsync` received, which nothing cancels once
  the start has completed — not an already-cancelled stop token, and not disposing the host. Its
  `StopAsync` did nothing, a session arriving after the stop was still dispatched, and starting the
  broker twice dispatched each session twice. The broker now owns the handler token (`ADR-0059`): it is
  cancelled when the host's stop stops being graceful (its token is, or later becomes, cancelled) or
  when the host or the broker is disposed. A graceful stop does not cancel it, because the AudioSocket
  server's own stop ends the session. Sessions that arrive after the broker's stop or disposal are not
  dispatched — the server releases them when it stops — and a second `StartAsync` does not dispatch
  twice. This restores the published contract of `ISessionHandler.HandleSessionAsync`, "Runs the
  session until the AudioSocket disconnects or `ct` is cancelled", and the `IHostedService` contract the
  broker implements.
- **What a consumer observes changes.** A consumer's handler can now see its token cancelled at a
  non-graceful stop or at teardown; a handler that treats cancellation as a failure will report one
  there. The SDK's own handlers (`VoiceAiPipeline`, `OpenAiRealtimeBridge`) count a cancelled session as
  completed, so their metrics do not move. For `OpenAiRealtimeBridge` this holds also when the host's
  cancellation lands inside the read that returns only part of a vendor message, which 2.6.0 counted as
  failed (60 of 60 such cancellations, end to end through Asterisk), restoring 2.5.3's "A requested
  cancellation on a healthy connection … still count as completed": `openai_realtime.sessions.failed`
  falls by the host cancellations that land inside a partial read. `VoiceAiSessionBroker` now implements
  `IDisposable` through a public `Dispose()`.

### Fixed — hosts using the AudioSocket server or the OpenAI Realtime bridge threw when they shut down (#334)

- **`AudioSocketServer` and `OpenAiRealtimeBridge` ignore every disposal after the first.** The SDK's
  own registrations make the container dispose each of them twice, so every host that called
  `AddAudioSocketServer` — and therefore every `AddVoiceAiPipeline` host — or `AddOpenAiRealtimeBridge`
  ended `host.Dispose()` and `RunAsync()` with an unhandled `ObjectDisposedException`. The throw also
  cut the container's release short: singletons created before those components, the host's logger
  providers among them, were never disposed. Later disposals now return at once, as `IAsyncDisposable`
  requires.
- **`AudioSocketServer.StartAsync` with an already-cancelled token now serves its listener.** It bound
  the listener (`BoundPort` was set) but never started the accept loop, so peers connected and got no
  session. The accept loop now always starts; the server's own stop still ends it.

### Fixed — an AudioSocket or WebSocket connection that ended could unregister another call's live stream (#330)

- **Ari `AudioSocketServer`: a connection releases only the entry it registered.** A connection that
  ended removed its id from the registry by key alone, so a second connection presenting the same UUID,
  or a connection that had sent a second identification frame (the session takes the id of every UUID
  frame), could unregister another call's live stream. `GetStream` then missed that stream, and
  `ActiveStreamCount` and the `MaxConcurrentStreams` admission left it out. Each connection now
  releases, by value, only the entry it registered under the id it first identified with. Measured on
  2.6.0 over loopback: 10 of 10 in each ordering.
- **Both Ari servers hand a shared id on when its holder ends.** A connection that presents an id
  another live connection holds is still announced on `OnStreamConnected` and is still not findable
  while the holder is live. When the holder ends, the earliest waiting connection that is still open
  now takes the id over in one atomic replace, so a lookup never finds the id empty while a connection
  that presented it is open; a stop hands nothing over. Before, that connection stayed live and nothing
  could find it: 10 of 10 on loopback, and on Asterisk 22.9.0 and 23.4.1 through `AudioSocket()`,
  `Dial(AudioSocket/…)` and external media (5 of 5 each) and through chan_websocket (3 of 3).
  chan_websocket upgrades every call through one `websocket_client` connection on the same URI, so on
  `WebSocketAudioServer` this was the common case. `GetStream`'s XML doc now says which connection a
  shared id returns.
- **`Verbara.Sdk.VoiceAi.AudioSocket`: a late hangup no longer removes a session registered after a
  stop.** A session that `StopAsync` disposed could fire its hangup late and remove a same-id session
  that registered after the stop; that session then dropped out of `ActiveSessionCount`, the
  `audiosocket.sessions.active` gauge and the `MaxConcurrentSessions` admission, and the next stop did
  not dispose it — 47 to 88 of 200 in three probe runs on 2.6.0. The release now removes the entry only
  while it still maps to that session. A same-id connection that arrives while a session still holds its id is now
  served once that session ends; see *the Voice AI AudioSocket server serves a call that comes back with the same
  UUID* below.
- A waiting connection is now listed, counted and admitted against `MaxConcurrentStreams` from its accept; see
  *the ARI audio servers counted one stream per id and let every connection past MaxConcurrentStreams* below. A
  server that was over-admitting after such an ending now refuses at its configured limit. No public API changes.

### Fixed — the Voice AI AudioSocket server logged a call that came back as "Session limit reached", and counted every refused connection as accepted (#352)

- **`[AudioSocket] Session limit reached ({Limit}), rejecting connection` again means the limit was reached.** A
  connection that presented the UUID of a session still ending was refused with this Warning while one session was
  live, sending the operator after a capacity problem that did not exist. The Warning now appears only when the
  number of live sessions has reached `MaxConcurrentSessions`; a UUID still in use has its own Warning (below).
- **`audiosocket.connections.accepted` counts only accepted connections.** Every refused connection was counted as
  accepted and never as closed, so `accepted − closed` rose by one per refusal, and each refusal also opened an
  `audiosocket.session` activity. A refused connection now moves neither counter and opens no activity.
- **Every refusal writes a hangup frame before closing.** A refusal used to close the connection bare; with the
  caller's audio unread, that reset the connection and `AudioSocket()` failed the call. With the hangup frame,
  on Asterisk 20 and later `AudioSocket()` returns and the dialplan goes on (measured on 20.20.1, 22.9.0 and
  23.4.1). On Asterisk 18.26.4 any end from the server, a hangup frame included, fails the application and the
  call is hung up.

### Changed — the Voice AI AudioSocket server serves a call that comes back with the same UUID (#352)

- **A connection that presents the UUID of a session that is still ending is served.** Asterisk does not keep the
  AudioSocket UUID unique: a dialplan that runs `AudioSocket()` or `Dial(AudioSocket/…)` again with the UUID it
  saved, a transfer, and an AMI `Redirect` that re-enters the bot reconnect with the same UUID 0.1–7 ms after the
  previous connection ends, before the server had released it. The server refused that connection: 1–2.3 % of
  re-entries at rest, 12.5–21 % of `Redirect` + `Dial` transfers with 300 other calls on the server, and 25–50 % of
  the first 20 calls of a new process, depending on the route. The caller lost the bot's turn and, with the usual
  `Hangup()` after `AudioSocket()`, the call. The connection now waits, at most 1 second, for the previous session's
  hangup to finish and is then served: 0 of 1,600 re-entries refused at rest on Asterisk 22.9.0 and 23.4.1, and
  0 of 800 with 300 other calls on the server.
- **`OnSessionStarted` for a call that comes back is raised after every `OnHangup` handler of the previous session
  has returned**, so a consumer that keys its state by `ChannelId` never holds two live sessions under one UUID.
  While those handlers run, the previous session still holds its UUID and counts in `ActiveSessionCount` and the
  `audiosocket.sessions.active` gauge; keep `OnHangup` handlers short, since one that runs longer than the wait makes
  the call that comes back be refused.
- **A server at `MaxConcurrentSessions` serves a call that comes back**, since it takes its previous session's place.
- **A UUID still live after 1 second is refused** (two concurrent calls configured with one UUID): the connection
  receives a hangup frame, the server logs `ChannelIdInUse` at Warning naming the UUID and the milliseconds waited,
  and the call holding the UUID is untouched. Before, the duplicate was refused at once and logged as the session
  limit.
- No public API changes.

### Fixed — BREAKING: the ARI audio servers counted one stream per id and let every connection past MaxConcurrentStreams (#354)

- **`ActiveStreams` and `ActiveStreamCount` count every live call again.** Both Ari audio servers listed and counted
  one stream per id, and Asterisk does not keep the id unique: chan_websocket upgrades every call of one
  `websocket_client` connection on the same URI, and several AudioSocket connections can present one UUID. 10
  concurrent chan_websocket calls, all carrying audio, were counted and listed as 1 on Asterisk 20.20.1, 22.9.0 and
  23.4.1, and 10 AudioSocket calls on one UUID as 1. Every announced connection is now listed and counted until its
  ending is processed, including one that waits for an id another live call holds: 10 of 10, on every version.
  This restores "All currently active audio streams" and "Number of currently active audio streams".
- **`MaxConcurrentStreams` bounds the connections of both protocols together, from the accept.** The limit was
  compared with the number of registered ids after the accept, in a separate step: at a limit of 2, 10 of 10
  concurrent chan_websocket calls were admitted on every version; on loopback, one options instance shared by both
  servers admitted 4 (2 + 2), and a burst of 10 distinct AudioSocket ids admitted all 10 in 100 of 100 bursts. A
  connection now takes its place when it is accepted, before anything is read, in one atomic step, from a count
  shared by every server built with the same `AudioServerOptions` (as `AddVerbara` registers them), and gives it back
  once when it ends. Measured: exactly 2 admitted, with audio, on every route and version at a limit of 2; 2 across
  both protocols; 2 in 100 of 100 bursts on each protocol; and at N = 200 and N = 500 calls with the limit at N − 10,
  on Asterisk 22.9.0 and 23.4.1, exactly N − 10 announced, alive and counted, the other 10 refused, the count back
  to 0 after hangup and a second wave admitted in full, with admission latency (request → announced) p99 at most
  1.32× the previous release's at the same N. This restores "Max concurrent audio streams across both protocols".
- **A WebSocket connection that sends no upgrade within `IdleTimeout` (default 60 s) is closed**, and its place is
  given back, as the AudioSocket identification wait already was. This restores "Inactivity timeout before closing a
  stream" for a connection that never upgrades.
- **What a deployment sees.** A deployment that ran past `MaxConcurrentStreams` without knowing it (default 1000, now
  shared by both protocols) starts refusing at the limit. A refused connection is closed at accept, before anything
  is read, and is never announced; the SDK neither logs nor counts it. What Asterisk does with it, measured on
  20.20.1, 22.9.0 and 23.4.1:
  - a `Dial(WebSocket/…)` ends with `DIALSTATUS=CHANUNAVAIL` and `HANGUPCAUSE=3`, within 3.2 s with up to 500
    calls, and the dialplan goes on after it;
  - an ARI `externalMedia` over WebSocket answers HTTP 200, and the channel is then destroyed (`ChannelDestroyed`,
    cause 3) within 2.6 s;
  - an ARI `externalMedia` over AudioSocket answers HTTP 200, and the channel is destroyed within 83 ms (cause 0);
  - `AudioSocket()` returns within 11 ms and the dialplan goes on after it; the call is not failed.
- Until 2.7.0, `ActiveStreams` can list several streams with the same `ChannelId` on chan_websocket, and `GetStream`
  with a call's own id still finds none of them.
- No public API change.

### Fixed — a chan_websocket call on the JSON control format was cut right after MEDIA_START (#354)

- With `f(json)`, Asterisk names every control message in an `event` field, which the SDK's control-message model
  does not read. Reading the first one, `MEDIA_START`, threw an error nothing handled, so the WebSocket session
  stopped reading and Asterisk hung the call up: 0 of 5 calls alive two seconds later, in 10 of 10 runs on Asterisk
  20.20.1, 22.9.0 and 23.4.1. The session now drops a text frame it cannot read, as it already dropped malformed
  JSON, and keeps delivering the call's audio: 5 of 5 calls alive with audio, in 10 of 10 runs on every version. As
  `ChanWebSocketControlMessage`'s remarks say, binary frames carry the audio and text frames carry control messages.
- The call is no longer cut; `ControlMessages` stays empty until 2.7.0. It publishes none of Asterisk's control
  messages, in either format.
- No public API change.

### Fixed — a transport failure under an AudioSocket session looked like a hangup, and one accepted connection's failure could leak it or stop its server accepting (#337)

- **A transport failure under a live ARI AudioSocket session is logged and counted.** The session
  swallowed an `IOException` from its socket, so a connection reset mid-call and a normal hangup
  produced the same `Connected → Disconnected` sequence with no log and no metric. The session now logs
  the failure at Warning and counts it on `audio.transport.failures` (meter `Verbara.Sdk.Ari.Audio`).
  It still ends as `Disconnected`, so a consumer that handles the ending sees no change.
- **An accepted connection whose setup fails is closed and reported as that connection's error.** In
  the ARI outbound listener, the ARI AudioSocket and WebSocket audio servers and the FastAGI server,
  configuring an accepted socket ran in the accept loop, and in the AudioSocket and FastAGI servers so
  did taking its stream. A connection that failed there leaked its socket, or ended the accept loop for
  every later caller, because the loop read its `ObjectDisposedException` as the server's own stop. The
  setup now runs in the connection's handler, which closes the connection and reports it as a
  connection error; only the server's stop ends the loop. In FastAGI such a connection is not counted
  as a failed script, and not as an accepted connection.
- **`IAriOutboundListener.ActiveConnectionCount` no longer counts a connection an observer rejected.**
  An `OnConnectionAccepted` observer that threw left the closed connection counted; the listener now
  releases it and removes it from the count.
- These are guarantees for a socket that fails, not a report of an outage: no natural trigger was found
  on Linux (0 of 60 attempts), and every red run used a socket built to fail.

### Fixed — BREAKING: an AMI heartbeat timeout hung the connection instead of reconnecting (#327)

- **A Ping left unanswered past `HeartbeatTimeout` now ends the connection the way a peer-side close
  does.** With `AutoReconnect = true` — the default — the connection reconnects, which is what
  `AmiConnectionOptions.AutoReconnect` documents ("automatic reconnection on disconnect"). Before this
  fix the heartbeat called `DisconnectAsync`, whose cleanup waited for the heartbeat's own task: the
  call never returned, the socket was never released and no reconnect happened, so a half-open
  connection stayed dead for the life of the process. Measured against the published 2.6.0 package.
- **What a consumer observes changes.** After a heartbeat timeout with `AutoReconnect = true` the state
  goes to `Reconnecting` and the connection raises its reconnected event, where it previously stayed in
  a non-connected state for good. With `AutoReconnect = false` the timeout ends the connection in
  `Disconnected`, and a `DisposeAsync` that follows completes.
- **A connection lost without `AutoReconnect` now releases its socket** — after a heartbeat timeout or a
  peer-side close alike — and reports `Disconnected` only once the socket is released, passing through
  `Disconnecting` on the way. 2.6.0 left that socket open. A connection lost this way can still be
  connected again with `ConnectAsync`; one closed by `DisconnectAsync` or `DisposeAsync` cannot.

### Fixed — the AMI reconnect loop leaked its last socket when it gave up (#327)

- When the loop stops at `MaxReconnectAttempts`, the socket its last attempt created is now disposed,
  and the connection ends as a loss without `AutoReconnect` does. The number of attempts is unchanged.

### Fixed — an AMI connection that its caller ended could keep reconnecting, hang, or report `Disconnected` before it had let go (#335)

- **Ending a connection while it is reconnecting now ends it.** A `DisposeAsync` or `DisconnectAsync`
  issued during the reconnect loop left the loop dialling — forever with the default
  `MaxReconnectAttempts = 0` — and it logged in again once Asterisk came back. The connection now stays
  ended, as its `IAsyncDisposable` contract and `DisconnectAsync`'s summary ("Gracefully disconnect from
  the AMI") say, and as `ConnectAsync` already treated it by throwing `ObjectDisposedException` on a
  connection its caller ended. Measured against 2.6.0; `AriClient` had the same defect, fixed in 2.5.2.
- **An ending awaited from inside the connection's own event dispatch now returns.** A `DisconnectAsync`
  or `DisposeAsync` awaited from an `OnEvent` handler, or waited on from an observer, hung: it waited
  for the dispatch it was running in, the socket was never released, and every later ending returned
  without releasing it.
- **An action awaited while the connection ends is cancelled without waiting for the event handlers.** A
  `SendActionAsync` awaited from an event handler during an ending used to wait out `DefaultResponseTimeout`
  (2 s by default), because the ending waited for the handlers before it cancelled the pending actions. It now
  ends at once, with the same `OperationCanceledException`.
- **`State` reads `Disconnected` only once the socket is released**, and a `DisposeAsync` issued while
  another ending is still releasing waits for that release instead of returning with the socket open.
- **A connection whose `ConnectAsync` fails inside `AmiConnectionFactory.CreateAndConnectAsync` is
  released.** A rejected login, a refused connect or a missing protocol identifier left the socket open
  in `CLOSE_WAIT` on a connection the caller never received and so could not release. The original
  exception still reaches the caller unchanged, and a cancellation is still a cancellation.

### Fixed — BREAKING: `VerbaraServerPool` left the AMI connection behind every server it dropped logged in, and it logged in again after every Asterisk restart (#335)

- `RemoveServerAsync`, the duplicate-id path of `AddServerAsync` and the pool's `DisposeAsync` now
  dispose the AMI connection behind the server, including one handed in with `AddExistingServer`. Before,
  that connection kept its socket open, kept pinging, never logged off, and logged in again after every
  PBX restart — measured against 2.6.0 and against a real Asterisk 22. This restores what the pool is
  documented to do: "Remove and disconnect a server from the pool."
- **What a consumer observes changes.** A caller that kept using a connection after its server was
  removed, or after the pool was disposed, now finds it disposed. A server that `AddExistingServer`
  rejects stays the caller's.

### Fixed — BREAKING: an AMI reconnect discarded every channel it was tracking, stranding the calls that ended during the outage and splitting the ones that survived (#315)

- **An AMI reconnect no longer discards the call state it is holding.** The reload now reconciles
  Asterisk's snapshot against what the SDK holds instead of clearing the channel table and re-adding
  the survivors, and the difference is announced on the events consumers already subscribe to
  (`ADR-0062`). Four behaviours change for anyone holding call state across a reconnect, all of them
  measured before the fix rather than inferred:

  - **A call that ended during the outage now ends.** It previously stayed reported as in progress
    for the life of the process and produced no `CallEndedEvent` at all — the reload was its last
    possible notification, and Asterisk replays nothing after a reconnect (measured on 18.26.4,
    20.20.1, 22.9.0 and 23.4.1). The ending now travels the same path a hangup takes, so a consumer
    subscribed only to call endings receives it with no code change.
  - **A call that survived the outage is no longer split into several.** The reload now carries the
    `Linkedid` Asterisk reports, and a channel already held is reconciled rather than re-admitted, so
    one call before a reconnect stays one call after it. A consumer counting calls across a reconnect
    will see a different, lower, correct number.
  - **A reloaded channel now carries the state and caller number Asterisk reported.** The reload was
    reading `State` and `CallerID` headers that no supported Asterisk version sends, so every
    reloaded channel arrived in an unknown state with no caller id. Consequently, a call the reload
    reports as answered now opens as connected rather than as newly created — which also matters
    because a call left in the initial state past a dialing timeout is what this SDK's own
    reconciliation treats as an orphan.
  - **A restart is affected, not only a reconnect.** The first load shares this code path, so a
    process restarted against live traffic was multiplying calls and mis-stating their state in
    exactly the same way.

- **Two markers a consumer can read**, both in a session's `Metadata`, neither requiring any API
  change: `cause=reload` says an ending came from a reload rather than from an observed hangup, and
  `origin=reload` says a call was opened from a snapshot rather than seen to start. Where the SDK did
  not observe something it does not guess: a reload-produced ending carries **no** hangup cause
  (`null`, not `NotDefined`, which downstream classifiers read as an abnormal ending), and a call
  opened from a snapshot carries **no** answer time, so `TalkTime` and `WaitTime` are null and
  `Duration` counts from when the SDK learned of the call. `cause=reload` is the sibling of the
  `cause=orphaned` the reconciler already writes, so an existing consumer branch degrades into
  "the SDK could not observe this" rather than into "abnormal hangup".

- **The failure direction is a contract, not carefulness.** A reload that fails, is cancelled or is
  never answered ends nothing and leaves every held call untouched with its participants intact; and
  a call that arrives while the reload is still reading is never ended by that reload, because the
  snapshot is older than the call and says nothing about it. Both are requirements with tests, and
  every scenario in the capability was verified to fail under a mutation of the code it binds.

- `RequestInitialStateAsync` is public on `IVerbaraServer`, and its signature is unchanged, but a
  consumer calling it directly against a populated table now gets reconciliation where it previously
  only re-added. `LiveMetrics.ChannelsDestroyed` now also ticks for reload-driven removals, where the
  old clear-and-reload ticked nothing — a dashboard reading it will show a step at a reconnect that
  ends calls.

### Fixed — BREAKING: a call that ended could stay held for the life of the process, and its ending could be reported twice (#333)

- **Releasing ended calls no longer stops for good, and it also runs when calls arrive.** The session
  manager lets an ended call go once `CompletedRetention` (10 minutes by default) has passed
  (`ADR-0063`). An ended call whose leg reused its `linkedid` and then hung up — or whose `CompletedAt` a
  consumer cleared — left an entry the release could not evaluate, and release stopped there for the life
  of the process: after one such call, 200 of 200 later calls stayed held past retention, and
  `SessionHealthCheck` reported 100 (its cap) recent completed sessions with none of them inside
  retention. Such an entry is now discarded, and release also runs on each arriving call, so ended calls
  are let go without waiting for another call to end. This restores what `SessionHealthCheck` is
  published to do: "Reports active and recent completed session counts".
- **A call's ending is reported and counted once.** On the same shape, and for a leg that outlived its
  call's release, `CallEndedEvent` was raised twice, and `sessions.completed`, the duration and
  talk-time recordings and the call's span were each recorded twice. Each now happens once, as the
  Sessions package documents: an "observable stream of … `CallEnded` … events" and a
  `sessions.completed` counter described as "Total sessions completed". A reload that ends a call and
  admits a leg of it the SDK had not seen (the reload fixed above) likewise reports that call's ending
  once when the leg hangs up.
- **An agent's statistics count a call once.** Following from the previous bullet, `CallsHandled` and
  `TotalTalkTime` no longer count such a call twice (measured: 2 calls and 1 m of talk time for one
  30-second call), matching the "rolling statistics (calls handled, talk/hold/wrap-up time, idle)"
  described since 1.7.0.
- **The default in-memory store lets go of what the manager releases.** It kept every call for the life
  of the process — about 3,000 bytes per call, measured at 10,000 of 10,000 calls held past retention —
  and still returned a released call by id and by `linkedid`, and a late leg's save put it back. It now
  holds none of them, the same as running with no store. No published documentation described this
  behaviour before this release: `SessionOptions` carried no XML documentation in 2.6.0, and every
  published retention text is the Redis store's own option. `CompletedRetention` is now documented as
  the bound for both the manager and the default store; stores that provide durability keep their own
  retention.
- **What a consumer observes changes.** Once `CompletedRetention` has passed, an ended call is gone from
  the manager and from the default store: a lookup by id or `linkedid` returns `null` where it returned
  the call. A leg that arrives with an ended call's `linkedid` after the call was released starts a new
  call. Anything counting `CallEndedEvent`, `sessions.completed` or agent statistics sees one per call
  where it saw two on those shapes.
- `MaxCompletedSessions` is now documented as not a bound — `CompletedRetention` is the only one — and
  `WrapUpDuration` as not applied; the high-load tuning guide is corrected to match. Two gauges on the
  existing `Verbara.Sdk.Sessions` meter, `sessions.active` and `sessions.retained`, report the calls a
  manager holds that have not ended and the ended calls it still holds. No public API changes.

### Fixed — an answered queue call was counted as abandoned, and the queue-wait histogram did not measure queue waits (#336)

- **A queue call is answered when app_queue connects it.** `QueueSessionTracker` counted most answered
  queue calls as abandoned: on 17 call shapes captured from Asterisk 20, 22 and 23, 9 disagreed with
  Asterisk's own count on every version — Local, PJSIP, ringall and `app_agent_pool` members alike — and
  0 do now. A pooled agent that never acknowledged a call is no longer counted as answering it, and a call
  that overflows to a second queue no longer stays counted as waiting in the first. This restores what
  the tracker is published to do: "Tracks aggregate queue performance metrics from session domain
  events", the aggregate queue SLA it has carried since 1.7.0.
- **The SLA wait is measured per queue visit**, from the call's join to app_queue's connect in that
  queue. Against Asterisk 20, 22 and 23 it lands within one second of Asterisk's own `HoldTime`.
- **`CallConnectedEvent` is published once per queue visit, when app_queue connects the call**, including
  for queue calls that were never announced, and no longer again on a later bridge of the same visit. A
  call that never joined a queue is announced exactly as before. `CallConnectedEvent.WaitTime` and
  `CallSession.WaitTime` still report the time since the call was created.
- **`sessions.wait_time` records queue waits**, as its published description, "Queue wait time", says:
  one sample per answered queue visit, from the join to app_queue's connect — including a call answered
  by an agent the SDK knows by name, which recorded none — and none for an abandoned visit. A call that
  never joined a queue no longer records anything there; it used to record its time since creation each
  time a bridge reconnected it. On the captured shapes that is 10 samples per version where there were 3.
- **What a consumer observes changes.** Answered and abandoned counts, SLA percentages and anything
  built on `sessions.wait_time` show different values after the upgrade, and a `CallConnectedEvent`
  handler sees a queue call at app_queue's connect rather than at the agent's bridge. No public API
  changes.

### Fixed — a reconnect counted a caller still waiting in a queue as an abandon and a second offer, and a caller first seen by a reload lost the wait before it (#348)

- **A caller a reconnect finds still waiting in its queue keeps its visit.** After an AMI reconnect, the reload
  re-announced every caller waiting in a queue as a new join: `QueueSessionTracker` closed the visit it held as
  abandoned, counted a second offer and measured the wait from the reload. Such a caller is now counted once,
  with its wait from the join the SDK saw, and `CallQueuedEvent` is not published for it again.
- **A caller the SDK first learns of from a reload has its queue wait counted from when Asterisk says it
  joined**: the reload instant minus the `Wait` Asterisk reports for it. Its SLA wait, its SLA check and its
  `sessions.wait_time` sample include the time it waited before the reload, and land within one second of
  Asterisk's own `HoldTime`. When Asterisk reports no wait, the visit starts at the reload, as before. For such a
  caller, `CallQueuedEvent.Timestamp` is now the time Asterisk reports it joined, which can be earlier than the
  session's `CreatedAt` and its `CallStartedEvent`.
- **A caller that re-joined the same queue while the SDK was disconnected is counted as a new visit** when the
  reported wait places the re-join more than 2 s after the start of the visit the SDK held. The first visit is
  counted abandoned, as Asterisk counts a queue timeout, and the answered visit's wait runs from the re-join.
- **What remains:** when Asterisk reports no wait, or a re-join within 2 s of the visit the SDK held, a caller
  that left and re-joined the same queue during the outage is counted as one visit with its wait from the first
  join, where Asterisk counts two and an abandon. Queue visits that began and ended entirely during an outage are
  not counted.
- This restores what the tracker is published to do, "Tracks aggregate queue performance metrics from session
  domain events", the aggregate queue SLA it has carried since 1.7.0, and what `sessions.wait_time` is published
  as, "Queue wait time". `CallConnectedEvent.WaitTime`, `CallSession.WaitTime` and `CallSession.QueuedAt` keep
  their meaning, and Live's queue metrics are unchanged. No public API changes.

### Fixed — BREAKING: after an Asterisk restart a reload could lose every queue and agent, and a start the reconnect would repair failed (#349)

- **A load that reaches Asterisk before its modules are up asks again.** Asterisk accepts an AMI login before
  app_queue and app_agent_pool have registered `QueueStatus` and `Agents`, and until they have, it refuses both as
  an unknown command. The SDK read that refusal as an empty answer: a reconnect, or a start, whose login landed in
  that window left `VerbaraServer`'s queues and agents empty and logged nothing, and a queue came back only bare, at
  its next caller, without its strategy or its static members; the rest waited for the next reconnect. The load now
  asks again once Asterisk reports `FullyBooted` on the AMI session, or every 200 ms for an AMI user that does not
  receive it, for at most 10 s per load. A refusal of a request sent after the report is final: the module is not
  loaded. After a restart, a reload and the first load keep the queues, their members and the agents
  (measured on Asterisk 20.20.1, 22.9.0 and 23.4.1 in the reconnect's worst timing: 78 of 180 reloads lost the queue before,
  0 of 180 now). 2.6.0 lost the same, so this is not a regression.
- **A start the reconnect will repair no longer fails.** When the AMI session ends during `StartAsync`'s load, for
  example because Asterisk closes a session it has just opened while it starts, the load stops: it sends nothing
  more on that session, and it ends no call on a channel snapshot it did not finish reading. With `AutoReconnect`
  on and the connection reconnecting, `StartAsync` returns and logs a Warning, and the reload after the reconnect
  loads the state. It used to throw `AmiNotConnectedException: Not connected. Current state: Reconnecting`
  (measured on Asterisk 18.26.4 to 23.4.1: 60 of 60 starts
  threw before, 0 of 60 now, and the reload after the reconnect completed every time).
- This restores what the SDK publishes: the troubleshooting guide's "`VerbaraServer` clears and reloads all
  managers on reconnect via the `Reconnected` event. There may be a brief gap during reload.", and `StartAsync`'s
  "Initialize state by subscribing to AMI events and loading current state". The guide's *State lost after
  reconnect* now describes the load.
- **What a consumer observes changes.**
  - Asterisk sends `FullyBooted` only to an AMI user with `system` in `read`. A user without it, on a PBX where
    app_queue or app_agent_pool is not loaded, now waits 10 s on every load, the start's and every reload's, and each
    such load logs `[LIVE] QueueStatus never registered …` (or `Agents`) at Warning. With both modules absent it
    waits the 10 s once. Put `system` in the user's `read` line (`read = all` includes it) and the load does not wait.
  - A load whose login lands while Asterisk starts takes longer, by the time Asterisk still needs to finish
    starting (measured: median 86 ms, at most 235 ms, over 396 such loads).
  - `StartAsync` no longer throws when its session ends and the connection is reconnecting. With `AutoReconnect`
    off, or once the reconnect has given up or the connection was disconnected, it now throws
    `AmiNotConnectedException` when the session ends during the load's last request or while the load waits for
    Asterisk to finish starting, where it used to return with the state it had; it already threw for an ending
    during an earlier request. A start on a connection that is not established throws as before.
  - `RequestInitialStateAsync` throws `AmiNotConnectedException` when its session ends before the load completes,
    instead of returning a partial state.
  - An event-generating action pending when its AMI session ends (`SendEventGeneratingActionAsync`) now completes
    when the session ends, rather than at the reconnect's cleanup up to `ReconnectInitialDelay` later. It still
    yields the events received and no error, and a refused action still ends with no events and no error.
  - A reconnect reload cut short by its session ending logs `[LIVE] Reconnect reload interrupted` at Warning,
    instead of `[LIVE] Reconnect reload failed` at Error.
  - No public API changes.

### Fixed — BREAKING: VerbaraServer.ConnectionLost was never raised, and a Reconnected handler that threw could stop the live state from reloading (#353)

`VerbaraServer.ConnectionLost` and `IVerbaraServer.ConnectionLost` were documented as "Fired when the AMI connection
is lost or completed" (`VerbaraServer.cs:54` and `IVerbaraServer.cs:24` in `v2.6.0`), but nothing raised them for a
real loss. They are now raised once for each loss of the established AMI connection that the application did not
ask for: with no exception when the stream ended (Asterisk stopped or crashed, or the connection was reset), a
`TimeoutException` when the heartbeat's `Ping` went unanswered, or the reader's exception. The event comes after
the connection's `State` has left `Connected`, before the `Reconnected` of the same outage, whether `AutoReconnect`
is on or off; never for the application's own `DisconnectAsync`/`DisposeAsync`, and not again when the reconnect
gives up. `IAmiConnection.Reconnected` is now delivered to each handler in turn, so a handler that throws is logged
and no longer keeps the handlers after it, the live server's reload among them, from running.

**What changes for you:**
- Handlers subscribed to `ConnectionLost` start running, once per outage, on a thread-pool thread.
- `Reconnected` is delivered in order behind them, one handler at a time: a slow `ConnectionLost` handler, or an
  earlier slow `Reconnected` handler, delays the handlers after it and the live state's reload; it never delays the
  reconnect itself. Keep handlers short.
- A `Reconnected` handler that throws no longer stops the others; one that used to be skipped now runs.
- The server logs `[LIVE] AMI connection lost: live state is stale until it reconnects and reloads` at Warning.

Measured against Asterisk 20.20.1, 22.9.0 and 23.4.1 (stop, kill, reset, pause, network cut, rejected credentials):
exactly one `ConnectionLost` per outage in 195 of 195, before its `Reconnected` in 180 of 180, none on the
application's own dispose (30 of 30), against none at all in the same 195 outages before the fix. With a throwing
`Reconnected` handler subscribed before the live server, the state reloaded in 30 of 30 runs; before the fix it never
did, and the server kept 6 channels and 1 queue caller that Asterisk no longer had (30 of 30). Behind an 8 s
`ConnectionLost` handler the connection came back 4.1–5.9 s after a crash and the reload followed 2.2–4.0 s later,
when the handler returned. No public API changes. See *Detecting an AMI loss* in `docs/guides/troubleshooting.md`.

### Fixed — the push bus never counted an event dropped by a full buffer (#328)

- `asterisk.push.events.dropped` now increments, tagged `reason=buffer_full`, once for every event a
  full channel evicts under `DropOldest` or `DropNewest`. It previously moved only when a publish found
  the bus already closed, because an eviction still reports the write as accepted — so one slow
  subscriber could make every subscriber lose events with no count and no log line. Operators alerting
  on this counter will now see counts where they saw none; nothing about which events are kept changes.
- A publish that loses the race with disposal is now tagged `reason=writer_closed`, where it was
  tagged `buffer_full`. The `filter_rejected` tag the metric's documentation listed was never emitted
  and is no longer documented.

### Fixed — BREAKING: a speech vendor that went silent after the end of input held the call (#346)

- **The eight WebSocket speech clients fail when the vendor goes silent after the end of input.** The
  Deepgram, AssemblyAI, Cartesia and Speechmatics recognizers and the Cartesia, Deepgram, ElevenLabs and
  LMNT synthesizers now end with `SpeechProviderFailureException` (`Signal = Transport`) when the vendor
  sends nothing for 10 seconds after the end of input; every frame it sends restarts the wait. Before,
  such a vendor held the stream open indefinitely: in the Voice AI pipeline, with any one of the eight
  providers mute, the session handler ran on after the caller hung up and after the AudioSocket server
  stopped (8 of 8). This restores what the SDK publishes: `ISessionHandler.HandleSessionAsync` "Runs the
  session until the AudioSocket disconnects or `ct` is cancelled", `VoiceAiPipeline` "Returns when the
  session ends or the token is cancelled", and 2.5.0's "a provider failure now reaches the caller instead
  of an empty stream".
- **What a consumer observes changes.** A single gap of more than 10 seconds after the end of input,
  which used to complete, now fails as a transport failure (measured on Cartesia TTS: a 12-second gap
  completed before and fails at 10 seconds now). A vendor that keeps sending, however slowly, is not cut.
- **The bound is reported also when it runs out in the instant a frame arrives.** The stream used to
  complete as though the vendor had finished, with the synthesis or the transcript cut short. The frame
  is now delivered and the stream then fails with `SpeechProviderFailureException` (`Signal = Transport`);
  the part already read of a message larger than 64 KiB (the Cartesia and ElevenLabs synthesizers) is not
  delivered. A frame carrying a final transcript or a synthesizer's final flag that arrives as the bound
  runs out is a tie, and a tie is a failure: the frame is delivered and the stream fails, because the
  bound found the vendor silent. A close, or a message by which the vendor ends the stream, that arrives
  in the same instant still ends it as the vendor said.

### Fixed — a speech vendor, the OpenAI Realtime bridge or ARI that never answered a connect held the call (#347)

- **A connection upgrade the far end never answers fails like a failed connect.** The eight WebSocket
  speech clients and the OpenAI Realtime bridge now end a connect that gets no answer within its bound
  with `SpeechProviderFailureException` (`Signal = Handshake`), the failure a refused upgrade already
  takes. Before, six of the clients threw an `OperationCanceledException` with the caller's token still
  live, which their contract reserves for a cancellation the caller asked for ("Cancellation is never
  reported as a provider failure", as 2.5.0 put it), and the Deepgram recognizer, the ElevenLabs
  synthesizer and the bridge waited without limit, holding the session handler after the hangup and
  after the AudioSocket server stopped.
- **`AriClient` keeps reconnecting when a reconnect dial is never answered.** A dial with no answer now
  ends within 5 seconds and the loop dials again, as `AutoReconnect` ("Auto-reconnect WebSocket on
  disconnect") and `MaxReconnectAttempts` ("0 = unlimited") document. Before, one unanswered dial ended
  reconnection for good.
- **`AriClient.DisconnectAsync` and `DisposeAsync` return within 5 seconds** when Asterisk does not
  answer the close, and the client reads `Disconnected`. Before, 97 of 100 immediate disconnects stayed
  `Disconnecting`.

### Changed — `AriOutboundConnection.DisconnectAsync` waits at most 5 seconds for the close (#347)

- A graceful close that the far end does not answer now gives up after 5 seconds. Before, it waited
  until the listener's `ConnectionIdleTimeout` (5 minutes by default) closed the connection. Nothing
  published promised either wait, so this is a change, not a fix, and it breaks nothing.

### Added — `ConnectTimeoutSeconds` on `DeepgramOptions` and `ElevenLabsOptions` (#347)

- The connect bound of the Deepgram recognizer and the ElevenLabs synthesizer, in seconds, default 5 —
  the same option and default the other six speech clients already carry.

### Fixed — an originate's dial events threw inside the AMI dispatcher (#331)

- For an AMI `Originate`, Asterisk's `DialBegin` and `DialEnd` carry only the dialed side
  (`DestChannel`/`DestUniqueid`) and no calling channel. The server's event observer passed the absent
  `Uniqueid` to `ChannelManager.OnDialBegin`/`OnDialEnd`, whose parameter is declared non-null, and the
  resulting `ArgumentNullException` was swallowed by the AMI dispatcher — 9 per replay of a 12-call
  capture on Asterisk 20.20.1, 22.9.0 and 23.4.1, up to two per originate. Such an event is now skipped.
  No call, channel or event a consumer observes changes: the captures replay to identical calls with
  and without the fix. A process that exports .NET runtime metrics stops counting those exceptions in
  `dotnet.exceptions`.

### Fixed — `Verbara.Sdk.Data.Npgsql` did not restore in a project that references it directly (#329)

- A `Microsoft.NET.Sdk` project that referenced `Verbara.Sdk.Data.Npgsql` 2.5.1 or 2.6.0 failed
  restore with `NU1605` (a package downgrade, an error by default). The package pinned
  `Microsoft.Extensions.DependencyInjection.Abstractions` to 10.0.9 while also requiring
  `Microsoft.Extensions.Logging.Abstractions` at the central version, which itself requires the higher
  `DependencyInjection.Abstractions` (10.0.11 in 2.5.1, 10.0.12 in 2.6.0); NuGet picks the direct
  10.0.9 and reports the downgrade. The package now declares `DependencyInjection.Abstractions` at the
  same central version as the rest of the SDK. Measured on packed builds: a clean console project fails
  on the old package and restores, builds and runs on the new one. ASP.NET Core projects and the
  packages that depend on `Data.Npgsql` (`Sessions.Postgres`, `Cluster.Postgres`, `Hosting`) were not
  affected, because they already resolve the higher version.

### Fixed — the OpenAI Realtime bridge speaks the API OpenAI serves, and a session ends when the caller hangs up (#338)

- **Sessions open again.** The bridge sent the retired beta opt-in header and the beta session shape,
  and OpenAI now refuses both: every session was closed with `4000` (`beta_api_shape_disabled`) and the
  caller heard nothing. The bridge now opens sessions in the generally available shape and reads the
  generally available event names.
- **The default model is one OpenAI serves.** The default moves from `gpt-4o-realtime-preview`, which
  the endpoint closes with `4004` (`model_not_found`), to `gpt-realtime`. The README and the example
  follow. A consumer that pins a retired model id must pick a listed one.
- **`VadMode.Disabled` disables turn detection.** The bridge omitted the setting, which leaves the
  vendor's default detection on; it now sends `"turn_detection": null`.
- **A session ends when the caller hangs up.** The bridge now closes toward the vendor and waits at
  most 10 seconds for its answer, with the wait paused while a function call runs. Before, it waited on
  the vendor indefinitely, and the session never completed or recorded a duration. This restores what
  2.5.3 documents: "the session still ends when its input loop ends".
- **A function call still running at the hangup runs to its end without failing the session.** Its
  result is no longer sent to a vendor session that is closing, which used to fail the session, and
  `RealtimeFunctionCalledEvent` is still published.
- **When reading the caller fails, the bridge closes toward the vendor by the same rule** and the
  session ends as a failure with the read's error. Before, it waited on the vendor until the host
  cancelled it.

### Fixed — BREAKING: a Realtime session that OpenAI closes with a failure code ends as a failure (#338)

- As soon as the vendor closes with a failure code, `HandleSessionAsync` throws
  `SpeechProviderFailureException` (`Signal = CloseCode`, `Code` = the vendor's close code) and the
  session counts in `openai_realtime.sessions.failed`, published as "Total OpenAI Realtime sessions that
  failed with an error". Before, such a session counted in `openai_realtime.sessions.completed`,
  published as "completed successfully", and did not end until the caller hung up.
- **What a consumer observes changes.** This narrows the 2.5.3 bullet "a close frame from the far end
  still count[s] as completed" to a normal close (`1000`) and a close that carries no code; `1001` and
  every other code are now failures. A dashboard of failed Realtime sessions rises by the sessions the
  vendor ended with an error.

### Added — `openai_realtime.sessions.close_unanswered` (#338)

- `RealtimeMetrics.SessionsCloseUnanswered` counts sessions whose close the vendor did not answer
  within 10 seconds after the caller hung up. Each is also counted in
  `openai_realtime.sessions.completed`, and the bridge logs a Warning for it.
- The count holds also when the bound runs out inside the read that returns only part of a vendor
  message: a frame larger than the bridge's 64 KiB read buffer, or the first fragment of a message. Such
  a session used to count in `openai_realtime.sessions.failed` instead, every time the bound ran out at
  that instant, and in 3.7–12.7 % of unanswered closes in an unforced race with such messages.

## [2.6.0] - 2026-09-24

### Changed — `Microsoft.ML.OnnxRuntime` moved from 1.28.0 to 1.30.0 (#296)

`Verbara.Sdk.VoiceAi.TurnDetection` references it without `PrivateAssets`, so a consumer resolves the
new version transitively and the turn detector runs its inference on it. The bundled
`smart-turn-v3.2-cpu` model and every published accuracy figure are unchanged — the runtime moved, not
the model. Recorded because a runtime dependency a consumer resolves is not an internal detail; the
only precedent for recording a bump (`Microsoft.SourceLink.GitHub` in 2.5.1) was an advisory, and this
one is a deliberate choice to state the reach rather than the reason.

### Changed — BREAKING: `ExternalMediaActivity` could not reach an AudioSocket stream by any configuration (#305)

`ExternalMediaActivity` accepts an `AudioSocketServer` in its constructor and then polls
`GetStream(Channel.Id)` for the stream. It could never hit. Measured against a real Asterisk 22.9.0
and 23.4.1, which behave identically:

- With the activity's **defaults**, `POST /channels/externalMedia` returns 200 and a **UnicastRTP**
  channel. Nothing connects to the AudioSocket server, and the poll waits out its 30-second timeout.
- Setting `Encapsulation = "audiosocket"` returns `HTTP 400 transport must be 'tcp' for audiosocket
  encapsulation`, because the activity sends `transport` only when a caller sets it.
- Supplying the transport too returns `HTTP 400 data can not be empty`.

And underneath those, the identifiers never matched. Asterisk's `data` parameter becomes the UUID in
the identification frame — the value the stream table is keyed by — while `channelId` becomes the ARI
`Channel.Id`. A probe with two distinct, byte-order-asymmetric UUIDs settles which travels:

```text
channelId = 0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9
data      = f9e8d7c6-b5a4-3928-1706-f5e4d3c2b1a0

channel.id : 0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9
HEX        : 01 00 10 f9 e8 d7 c6 b5 a4 39 28 17 06 f5 e4 d3 c2 b1 a0
UUID on the wire == channelId ? False    == data ? True
```

- **`CreateExternalMediaAsync` gains a `channelId` parameter** on `IAriChannelsResource` and
  `AriChannelsResource`. Asterisk documents it as the unique id to assign the channel on creation, and
  spells it camelCase among snake_case siblings — a misspelling is ignored silently, so the URL test
  asserts the literal.
- **The activity derives its request from the server it was handed.** AudioSocket encapsulation
  implies `transport = "tcp"`, and one freshly minted UUID goes to both `channelId` and `data`, so
  `Channel.Id` **is** the key. The mint is canonical lowercase, and that is load-bearing: the table is
  an ordinal dictionary keyed by `Guid.ToString()`, and an uppercase identifier creates a channel
  whose stream cannot be found.
- **An `AudioSocketServer` supplied against a non-AudioSocket encapsulation is now refused** at the
  start, instead of creating an RTP channel and reporting a connection failure thirty seconds later.
- **The contract text now says what the key is.** `IAudioServer.GetStream` said "Get an active stream
  by channel ID" — on the interface and, verbatim, on both shipped implementations. It now names the
  key and its form for each, including that `WebSocketAudioServer` keys on the last segment of the
  request URL instead. That second mismatch is real and is tracked separately, with a probe as its
  first task rather than a design.

**What a consumer must do.** Recompile, and name the cancellation token if you passed it positionally.
The parameter was **appended** rather than placed first among the optionals, deliberately: every slot
from `encapsulation` to `data` is `string?`, so inserting ahead of them would have rebound each
argument one place over and gone on compiling — wrong values on the wire with no diagnostic anywhere.
Appending produces `CS1503`, which is loud. Anyone implementing `IAriChannelsResource` gains a member.

**Migration guide:** [`docs/guides/externalmedia-channel-id-migration.md`](docs/guides/externalmedia-channel-id-migration.md)
— required by ADR-0028 for a minor that carries a breaking change.

### Changed — BREAKING: AudioSocket spoke a protocol Asterisk does not, so neither server ever completed a handshake (#302)

Both AudioSocket implementations read a **four**-byte frame header. Asterisk sends **three**: one byte
of type and two of big-endian length. Both also believed `0x01` meant an audio frame and `0x00` meant
the identification frame. Asterisk sends the opposite.

So the very first packet — `01 00 10` followed by sixteen bytes of UUID — was read as an audio frame
whose length came out of the UUID's own bytes. The identification never arrived, the session never
started, and Asterisk closed the connection two seconds later with `Reached timeout after 2000 ms of no
activity`. That was true of `Verbara.Sdk.Ari.Audio.AudioSocketServer` and of
`Verbara.Sdk.VoiceAi.AudioSocket.AudioSocketServer` alike, since 2.0.0.

This is measured, not inferred. A probe against a real Asterisk 22.9.0 with the real
`res_audiosocket.so`, originating a real call, captured 1,411 frames across several runs: the
identification frame above, audio as `10 01 40` plus 320 bytes, and DTMF as `03 00 01 31`. The header
was one type byte and two big-endian length bytes in every one of them, with zero trailing bytes.

- **Frame types now carry the values Asterisk sends**: `Hangup = 0x00`, `Uuid = 0x01`, `Dtmf = 0x03`
  (new — captured, and previously unhandled by both), `Audio = 0x10`, `Error = 0xFF`. `Silence = 0x02`
  is **removed** from both enums and with it `AudioSocketSession.WriteSilenceAsync`: `res_audiosocket.h`
  defines no such frame. `AudioSlin12` through `AudioSlin192` were already right and do not move.
- **The ARI enum had a second, independent defect**: it mapped `0x10` to `Error`, which is the real
  audio type, and its read pump returns on `Error`. It would have torn the session down on the first
  audio frame even with a correct header.
- **The ARI UUID parse now reads big-endian**, which the capture confirms and which this repo's own
  design note already required. The VoiceAi side already did.
- **The format is now pinned by the captured bytes**, in one fixture shared by both packages'
  tests. Until now every test in both packages built its input with the code under test, which is a
  loop that passes whatever the wire really carries — 25 encoding sites across the two packages fed 39
  tests that asserted the wrong bytes and stayed green for six months.
- **The functional dialplan gains an `AudioSocket()` extension**, which it never had. That absence is
  what let this live: the lane covered FastAGI, Stasis, queues and echo, so nothing ever reached either
  AudioSocket server.

**What a consumer must do.** Recompile. Both enums are public and enum values are inlined at compile
time, so a pinned build keeps the old numbers. No consumer can have depended on them for anything that
worked, because the old values describe a protocol no Asterisk speaks — but that is a reasoned claim,
not a measured one, and anyone who implemented this SDK's dialect in their own client will need to move
with it. `PublicAPI.Shipped.txt` is untouched in both packages; the changes are recorded in
`PublicAPI.Unshipped.txt` as removals plus replacements.

**Migration guide:** [`docs/guides/audiosocket-wire-format-migration.md`](docs/guides/audiosocket-wire-format-migration.md)
— required by ADR-0028 for a minor that carries a breaking change.

ADR-0017 is superseded: it described an 18-byte header, frame types in neither enum, and per-connection
codec negotiation the code never implemented.

### Changed — both ARI audio servers survive an accept failure, and `IsRunning` now means a stop has begun (#300)

`AudioSocketServer.AcceptLoopAsync` and `WebSocketAudioServer.AcceptLoopAsync` were the last two accept
loops in this repository with no failure path. Both put their `try` outside their `while` and caught
only the stop, so an accept that failed while the server was still running — descriptor exhaustion, a
kernel out of buffers, a connection aborted in the backlog — faulted the loop task. Nothing awaits that
task until `StopAsync`'s `SuppressThrowing` at shutdown, no `UnobservedTaskException` handler exists
anywhere here, and the runtime discards it. The server stopped accepting with **no log line at all**,
its socket still bound and `IsRunning` still reporting `true`.

They now do what ADR-0056 R6 requires and what `AriOutboundListener` (#291) and `FastAgiServer` (#298)
already do: a stop ends the loop, and a failure the server can survive is logged once at Error through
a new `AcceptLoopFailed` event, after which the loop goes on accepting — waiting 100 ms and doubling to
a 5 s cap between consecutive failures, back to 100 ms after the next successful accept.

**`IsRunning` changes meaning on two shipped public types, and that is the larger half of this change.**
The classification above reads the server's own running state to tell a stop from a failure, and that
only works if the state is lowered *before* the stop aborts the pending accept. Both servers did the
opposite: `IsRunning = false` was the penultimate statement of `StopAsync`, after `Stop()`, after
`CancelAsync()` and after awaiting the accept loop. It now reads `false` from the moment a stop
**begins** rather than from the moment it completes.

- The flag is an `Interlocked`-guarded field published through `Volatile.Read`. It was a plain
  auto-property written by the stopping thread and read by the loop's thread with no barrier.
- That guard also makes a second `StartAsync` a no-op. It used to bind a second `TcpListener` and
  overwrite the cancellation source, the listener and the loop task, leaking all three and leaving the
  first loop running against a source nothing could cancel.
- It removes a latent hazard as well: a throw anywhere in the old teardown would have skipped the clear
  and left the server reporting itself running for good. The clear is now unconditional and first.
- `DisposeAsync` improves rather than stays neutral — a disposal landing while a stop is in flight used
  to read `true` and enter a second concurrent `StopAsync`; it now reads `false` and skips.
- Inside this SDK the only readers are each server's own `DisposeAsync`. `IAudioServer` does not expose
  `IsRunning`, so `CompositeAudioServer` and the hosted service never read it and a consumer needs the
  concrete type. A consumer polling it to learn when a stop finished was already racing — `StopAsync`
  returns an awaitable — but the window moves.

Neither loop writes a terminal state for a failure it survives: the listener is still bound and still
accepting. Neither server has a health check, and a persistent accept failure is therefore visible only
in the log — recorded rather than left to be discovered.

No API change: the backoff constants, the `TimeProvider` seam and the accept seam are all `internal`.

### Changed — the FastAGI accept loop survives a failure it can survive, instead of dying in silence (#298)

`FastAgiServer.AcceptLoopAsync` put its `try` outside its `while` and caught exactly two types, both the
stop path. `TcpListener.AcceptTcpClientAsync` wraps `Socket.AcceptAsync`, whose contract also carries
`SocketException` — so an accept that failed while the server was still running faulted the loop task,
which nothing awaits until `StopAsync`'s `SuppressThrowing` at shutdown. With no
`UnobservedTaskException` handler anywhere and the runtime's default of discarding them, the server died
with **no log line at all**.

It was the quietest of the three, because it also misled. `AgiServerState.Faulted` is documented as
"Listener faulted (address in use, fd exhaustion)", but the loop never wrote it — the only
`SetState(Faulted)` is in `StartAsync` — so `AgiHealthCheck` went on reporting
`Healthy("AGI server listening")` over a dead loop, on a socket still in LISTEN, while Asterisk
connected and got nothing.

The loop now classifies its endings the way ADR-0056 R6 requires. A stop still ends it. A failure the
server can survive — EMFILE/ENFILE, ENOBUFS, a connection aborted in the backlog — is logged once at
Error through a new `AcceptLoopFailed` event, and the server goes on accepting after a wait that doubles
from 100 ms to a 5 s cap and returns to 100 ms on the next successful accept. The discriminator is the
server's own `IsRunning`, never the loop's token: `StopAsync` writes `Stopping` as its first statement,
before it aborts the pending accept, so the state cannot be late where the token can.

- **The loop does not write `Faulted`, deliberately.** Under this change the listener is still bound and
  still accepting, and `Faulted` would make `StartAsync` refuse to start over a loop that is still
  working. So a *persistent* failure still reads `Healthy` through `AgiHealthCheck`: what an operator
  gains here is the Error line, not a state transition. Turning a retrying server into `Degraded` is a
  separate decision about what `AgiServerState` means.
- The backoff also keeps `StartAsync` returning. This server starts its loop without `Task.Run`, so
  without a yielding await on the failure path a persistent failure would spin inside `StartAsync`
  rather than behind it — measured, as the mutation that removes the wait wedges a test host at 98%
  CPU rather than going red.
- No API change: the backoff constants, the `TimeProvider` seam and the accept seam are all `internal`.
- The same defect remains in `Ari/Audio/AudioSocketServer` and `Ari/Audio/WebSocketAudioServer`. Both
  set their running flag *after* awaiting the accept loop rather than before aborting it, so this
  filter cannot be transplanted to them until that ordering is corrected. Tracked, not fixed here.

### Fixed — `AudioSocketServer` left a connection open when it was accepted in the moment the server stopped (#281)

`AcceptLoopAsync` handed each accepted connection to its handler through `Task.Run(…, ct)`, gated on the server's
stopping token. That token cancels a work item that has not started yet, so a stop landing between the accept and the
hand-off — or between the hand-off and the thread pool picking the item up — dropped the handler entirely. The handler
is the only owner of an accepted connection: all three of its dispose sites sit inside the method the token could
skip, and such a connection never joins the session table, so `StopAsync` never saw it either. The connection stayed
open with no owner until its socket handle was eventually finalized, and the far end kept a connection a stopped
server would never read from or answer.

The hand-off is now unconditional. The stopping token still travels into the handler as an argument, so a connection
taken over while the server is stopping is closed at once — and closed quietly, because it missed no deadline and
failed in no way — rather than at the end of the wait for the identifying frame. Both of this repo's accept loops now
hand over the same way; `AriOutboundListener` already did.

- A connection whose socket had **already** failed at that moment now reaches the handler's catch-all and is logged
  once as a connection error, at Error, where before nothing ran and nothing was logged.
- No counter, gauge, activity or event changes. These connections never reached `ConnectionsAccepted`,
  `ActiveSessionCount` or `OnSessionStarted` before the fix and do not reach them after it.
- No public API change, and the difference is visible only while the server is stopping.

### Fixed — BREAKING: a caller hanging up mid-playback was reported as a synthesis failure (#284)

`VoiceAiPipeline` wrote every synthesized chunk to the audio session from inside the same `try` whose last clause
books a synthesis failure. So the most ordinary way a call ends — the caller hangs up while the assistant is still
speaking — found the session already torn down on the next write and was accounted as though the synthesizer had
broken. An ending nobody in the process asked for is a termination of the playback, not a fault of the provider
(`Sdk/ADR-0057`).

**`tts.syntheses.failed` changes meaning, downwards.** A turn the caller hung up on no longer counts there, no longer
publishes a `PipelineErrorEvent` with `Source = PipelineErrorSource.Tts`, no longer logs
`VoiceAi pipeline error [Tts] …` at Warning, and no longer ends its `voiceai.tts.synthesis` activity with status
`Error`. A dashboard of TTS failures will fall for any deployment where callers hang up during playback — which is
most of them — and a pager tuned to that counter stops firing on normal call endings.

- The ending is accounted exactly as a barge-in is, and is visible in the log at Debug: *"Playback stopped for
  channel …: the audio session had already ended"*.
- Playback now stops rather than draining the rest of the answer: the pipeline releases the synthesizer's sequence
  for that turn instead of synthesizing audio nobody can hear.
- **Unchanged, and pinned by controls:** a failure the synthesizer itself raises, a transport failure while the
  session is still connected, a barge-in, disposal, and the caller cancelling its own token. The catch is scoped to
  the single write call, so none of them is absorbed.
- No public API change. `voiceai.sessions.*` is unaffected — the exception never reached the session layer.

### Fixed — BREAKING: a session save in flight at shutdown was governed by a token only an aborted start could cancel (#286)

`SessionManagerHostedService` stored the token the host hands `StartAsync` and gave it to
`CallSessionManager`, which runs **every** session save under it — not only the ones at shutdown. That
token's documented meaning is that the *start* was aborted, and the host releases its source when the
start returns, so after a completed start nothing could cancel it. A save still running when the host
stopped was therefore never cut short: it outlived the shutdown budget and was abandoned when the
process exited. The shutdown filter added in 2.5.2 could not fire in the phase it was written for.

The service now owns the source behind that token. A graceful stop does not cancel it — an in-flight
save is exactly what a shutdown budget is for — and the host cancelling its own stop token, meaning
the shutdown is no longer graceful, cancels it through a registration. Disposal cancels before
releasing, behind an idempotency gate.

- **What an operator sees:** a save in flight when the host stops now keeps the host's shutdown
  budget and is cut short when that budget expires, instead of running under a token nothing could
  cancel. A save begun after the service is disposed ends at its first cancellation check rather than
  running on.
- Unchanged: aborting a *start* no longer cancels the token every save runs under, which is what the
  host's `StartAsync` token was being read to mean.
- **Known gap, unchanged by this release:** the multi-server registrations
  (`AddVerbaraSessionsMultiServer` and `AddVerbaraSessionsMultiServerBuilder`) register no hosted
  service, so their manager's persistence token stays `default` — never cancellable, so those
  deployments see strictly more persistence errors at shutdown, never fewer. Recorded rather than
  closed (`Sdk/ADR-0059`).
- No public API change: the service is `internal sealed` and `SetShutdownToken` is `internal`, so no
  `PublicAPI` surface moves and nothing downstream recompiles.

### Fixed — BREAKING: a first `ConnectAsync` that never connected left `AriClient` reporting `Connecting` for good (#291)

`AriClient.ConnectAsync` wrote `Connecting`, dialled the events socket, and wrote `Connected` on the next
statement. A throw from that dial skips the next statement, so `Connecting` was the last state the instance ever
published: the events loop starts *after* the dial and the reconnect loop is reached only from it, so a first
dial that fails starts nothing that could write again. `State` said an attempt was in progress when none was and
none would be, for the life of the client.

The dial now sits in a `try`/`finally` that catches nothing. An attempt that ends without a connection leaves a
terminal state, and which terminal state is decided by who ended the attempt — read from the caller's own token,
never from the exception (`Sdk/ADR-0056`).

- **`State` is the only observable that moves, and moving it is a break for anyone who reads it.** After a
  failed first connect it now reads `Faulted` — a refused upgrade such as `401` or `503`, nothing listening, a
  name that does not resolve — or `Disconnected` when the caller cancelled the attempt. Every one of them left
  `Connecting` before.
- **This amends the 2.5.3 entry *"`AriClient` kept reconnecting after Asterisk refused its credentials"*.** Its
  last bullet reads *"An initial `ConnectAsync` answered `401` still throws `WebSocketException` to the caller
  and leaves `State` at `Connecting`"* — the throw is still exactly that, and the state it names is not. The
  same entry told consumers to *"watch `State` or the health check"* because observers get no `OnError` when the
  loop stops, so this moves something callers were pointed at.
- **`AriHealthCheck` reports the same status and a different message.** `Connecting`, `Faulted` and
  `Disconnected` all fall to its `Unhealthy` arm, so a failed first connect was Unhealthy before and is Unhealthy
  after. Only the interpolated text moves, from `"ARI state: Connecting"` to `"ARI state: Faulted"` or
  `"ARI state: Disconnected"`.
- **The exception reaches the caller unchanged** — same type, same message, same stack. Nothing is caught; the
  `finally` holds one state write and one read of the caller's token, neither of which can throw. It runs before
  the exception is observable to the awaiting caller, so a caller's own `catch` already reads the terminal state.
- `IsConnected` is unchanged. It was false under `Connecting` and is false under both terminal values, so
  `DisposeAsync`'s `if (IsConnected)` behaves exactly as it did.
- The terminal value is a statement about that attempt, not a gate on the next one: `ConnectAsync` writes
  `Connecting` before it reads anything, so a retry on a faulted client proceeds as the first attempt did.
- No counter, gauge, activity or event changes, and no public API change — no new type, no new member, no
  changed signature, and `AriConnectionState` itself is untouched.

**Migration guide:** [`docs/guides/ari-connection-state-and-accept-loop-migration.md`](docs/guides/ari-connection-state-and-accept-loop-migration.md)
— required by ADR-0028 for a minor that carries a breaking change.

### Changed — BREAKING: `AriOutboundListener` keeps accepting after an accept fails (#291)

`AcceptLoopAsync` wrapped its whole `while` in a `try` whose last clause was `catch (SocketException) { }`,
outside the loop. One transient accept failure while the listener was meant to be running — `EMFILE`, `ENOBUFS`,
a connection aborted in the backlog — ended the loop silently and for good, with `IsRunning` still reporting
`true` over a socket still in `LISTEN`. The kernel kept completing handshakes nobody would ever read, so an
outbound connector hung instead of being refused, and `StartAsync` could not restart the listener because it was
still marked running.

Such a failure is now logged at Error as *"[AriOutbound] Accept failed — the listener stays bound and accepts
again after a backoff"*, waited out, and the loop **keeps accepting**. The wait doubles from 100 ms up to a 5 s
cap with each consecutive failure and starts over after a successful accept — the same schedule
`Verbara.Sdk.VoiceAi.AudioSocket`'s `AudioSocketServer` took in 2.5.3.

- **What an operator sees under a persistent failure:** one Error line per failed accept, at most 12 a minute
  once the wait reaches its cap, instead of a listener that reports `IsRunning` true and accepts nothing. A
  connection that arrives during a wait stays in the listen backlog until the wait ends.
- The stop path is unchanged and still ends the loop at once. `StopAsync` clears the running flag before it
  stops the listener, so an accept aborted by that stop is told apart from a failure by `IsRunning`, never by the
  token.
- The rest of this change is behaviour-preserving triage of the 22 CodeQL alerts open under
  `src/Verbara.Sdk.Ari`: every swallowed exception now says in a comment what it absorbs, two hand-written
  disposes became `using` statements, and two nested conditions were merged. 20 of the 22 close. The two
  `catch (IOException) { }` blocks in `AudioSocketSession` are deliberately left open with a written finding
  rather than dismissed.
- No public API change here either: the backoff bounds, the accept seam and the `TimeProvider` constructor the
  wait runs on are all `internal`.

**Migration guide:** [`docs/guides/ari-connection-state-and-accept-loop-migration.md`](docs/guides/ari-connection-state-and-accept-loop-migration.md)
— required by ADR-0028 for a minor that carries a breaking change.

## [2.5.3] - 2026-09-13

### Fixed — BREAKING: `VoiceAiPipeline` counted a synthesizer's own cancellation as a completed synthesis

When a synthesizer cancelled itself while no one had asked it to, `VoiceAiPipeline` booked that turn as if a
barge-in had cut it short. That happens with an elapsed `HttpClient.Timeout`, or with a provider's own connect
deadline such as Deepgram's `ConnectTimeoutSeconds`, when neither the caller's token nor a barge-in cancelled the
synthesis. The caller heard nothing for the turn, and the pipeline reported a successful synthesis with no error
anywhere. The turn is now reported as a synthesis failure.

- **`tts.syntheses.failed` and `tts.syntheses.completed` change meaning.** Such a synthesis now counts in
  `tts.syntheses.failed` instead of `tts.syntheses.completed`, so a dashboard of TTS failures will rise for a
  provider that times out.
- Instead of `SynthesisEndedEvent`, the turn publishes one `PipelineErrorEvent` with
  `Source = PipelineErrorSource.Tts` and the exception. It also logs
  `VoiceAi pipeline error [Tts] for channel {ChannelId}: {Message}` at Warning, and ends its `voiceai.tts.synthesis`
  activity with status `Error`. The same holds when the synthesizer had already yielded audio before it cancelled
  itself.
- The session keeps running and still completes. Nothing is rethrown, `voiceai.sessions.*` counts the session as
  before, and the failed turn is still left out of the conversation history.
- Unchanged: a genuine barge-in, disposing the pipeline during a synthesis, and the caller cancelling its token. If
  a barge-in has already cancelled the synthesis by the time the provider's own cancellation is classified, the turn
  still counts as a barge-in.

### Fixed — `WebSocketAudioServer` left a session open after its subscriber threw or its channel id was taken

When an `OnStreamConnected` subscriber threw, the session stayed registered with its socket open. It kept counting
against `ActiveStreamCount` and `MaxConcurrentStreams` until another connection ended or the server stopped. It is
now removed and disposed at once, which closes the peer's socket and completes its `StateChanges`.

A connection whose channel id was already registered never disposed its own session. That session is now disposed
when the connection ends, and the registered session stays in place.

Each connection now cleans up only its own session. Before, every connection that ended swept the whole table and
disposed any session that was no longer connected.

- `StopAsync`, `DisposeAsync` and `AriAudioHostedService.StopAsync` now wait for every connection handler, so a
  session whose client is still connected is already disposed when they return.
- If the token passed to `StopAsync` is cancelled first, it stops waiting and disposes the sessions still
  registered. `AriAudioHostedService` passes the host's shutdown token.
- `DisposeAsync` and `StopAsync()` without a token still wait without a bound, including for a subscriber that has
  not returned.
- Handlers dispose their sessions concurrently, so `StateChanges` completes on handler threads rather than on the
  caller's.
- `WebSocketAudioSession.DisposeAsync` now disposes only once when it is called concurrently, for example by the
  server and by a consumer holding the session as an `IAudioStream`.
- Disposing a session whose peer never answers the close frame now gives up after 2 seconds and aborts the socket.
  Before, it could wait for that answer forever.

### Fixed — `OpenAiRealtimeBridge` sent broken JSON for a function error holding a backslash or a control character

When an `IRealtimeFunctionHandler` threw, the bridge built the `function_call_output` by splicing the exception
message into `{"error":"..."}`, escaping only the double quote. A backslash started an escape sequence, so
`C:\temp\new` decoded to a tab and a line break, and a trailing backslash swallowed the closing quote. A tab, a line
break or any other character below U+0020 made the output invalid JSON. `RealtimeFunctionCalledEvent.ResultJson`
carried the same text.

- The output is now serialized, so it is valid JSON for every message. Its `error` value decodes to the exception
  message whenever that message is well-formed UTF-16; a lone surrogate decodes as U+FFFD, which is what reached the
  model before.
- A handler exception whose `Message` returns null used to throw `NullReferenceException` inside the bridge's own
  catch block. No output was sent, the session faulted, `openai_realtime.sessions.failed` rose and `SessionError`
  was logged. The bridge now sends the exception's type name as the error, and the session carries on.
- **For some messages the output text changes, although it was already valid.** The output is written with a
  relaxed encoder, so apostrophes, plus signs, `<`, `>`, `&` and letters in the Basic Multilingual Plane still reach
  the model as the handler wrote them. These characters are now written as `\uXXXX` escapes that decode to the same
  character, so the model reads the escape text:
  - DEL and U+0080 to U+009F;
  - space separators other than U+0020, such as the U+202F that en-US short times like 10:30 AM carry;
  - U+2028, U+2029 and U+FEFF;
  - private-use and unassigned code points;
  - every character outside the Basic Multilingual Plane, such as an emoji.
- Unchanged: the output of a handler that returns normally, which frames are sent and in what order, and every
  log, metric and event id for a handler that throws with a message.

### Fixed — BREAKING: a Realtime session whose connection died mid-stream counted as completed

When the far end dropped the connection in the middle of a session, `OpenAiRealtimeBridge` ended its output
loop silently. Once the input loop ended, the session counted in `openai_realtime.sessions.completed`, and the
caller got a normal return. The receive failure now reaches `HandleSessionAsync` instead.

- **`openai_realtime.sessions.failed` changes meaning.** It now also counts sessions whose connection died
  mid-stream, including when the host cancels the session after the connection has already died. These sessions
  used to count in `openai_realtime.sessions.completed`, so a dashboard of failed sessions will rise.
- `HandleSessionAsync` now rethrows the failure as `WebSocketException` with
  `WebSocketErrorCode.ConnectionClosedPrematurely`, logs `SessionError` and sets the session activity to `Error`.
  `VoiceAiSessionBroker` logs the fault as well.
- A requested cancellation on a healthy connection and a close frame from the far end still count as completed,
  and the session still ends when its input loop ends.

### Fixed — `AriClient` kept reconnecting after Asterisk refused its credentials

When Asterisk answered a reconnect with `401 Unauthorized`, `AriClient` logged `[ARI] WebSocket error` at Error and
`[ARI] Reconnecting: ...` at Warning, then dialled again. With the default `MaxReconnectAttempts` of 0 it never
stopped: `State` stayed `Reconnecting`, `AriHealthCheck` reported Degraded, and `ari.reconnections` kept rising.
The check meant to stop on refused credentials caught an `HttpRequestException`, which `ClientWebSocket` never
raises for a refused upgrade.

- The first reconnect answered `401` now logs `[ARI] Reconnect rejected: status_code=401, not retrying` at Error,
  moves `State` to `Faulted`, and stops dialling. `AriHealthCheck` reports Unhealthy, and `ari.reconnections` stops
  at the refused attempt.
- **A `401` on reconnect is now final for that client instance.** Before, the loop reconnected on its own if
  Asterisk accepted the credentials again on a later attempt. Observers still get no `OnError` or `OnCompleted`
  when the loop stops; watch `State` or the health check.
- Unchanged: other refused upgrades, such as `403` and `503`, transport errors and a dropped events socket are still
  retried with the existing backoff and `MaxReconnectAttempts`. An initial `ConnectAsync` answered `401` still
  throws `WebSocketException` to the caller and leaves `State` at `Connecting`. ARI REST calls answered `401` still
  throw `AriException`.

### Changed — Examples dispose their Ctrl+C token source, and a failing example exits non-zero

Thirteen examples never disposed the `CancellationTokenSource` their Ctrl+C handler cancels; they now do. In all
fourteen that handle Ctrl+C, the handler skips `Cancel` once the source is cancelled, so a second Ctrl+C during exit
cannot reach a disposed source.

`AmiAdvancedExample`, `AriChannelControlExample`, `AriStasisExample`, `BasicAmiExample`, `LiveApiExample` and
`MultiServerExample` no longer catch every exception just to print its message. A failure, such as no Asterisk to
connect to, now ends the example with the runtime's exception report and a non-zero exit code, instead of
`Error: <message>` and exit code 0. Each one still disconnects in its `finally`.

### Fixed — `CallSessionManager` logged a save cut short by a stop during startup as a persistence failure

With `Verbara.Sdk.Hosting`, a stop requested while the host was still starting cancelled the session manager's
shutdown token. That covers `StopApplication`, SIGTERM or Ctrl+C during startup, and `HostOptions.StartupTimeout`
elapsing. Every session save that the token cut short, or that started after it was cancelled, was logged at Error
as `Failed to persist session {SessionId}` with an `OperationCanceledException`. Such a save now ends without a log
entry. It is still not retried.

- Any other failure of `SessionStoreBase.SaveAsync` is still logged at Error. That includes a cancellation raised
  while the shutdown token is live, such as a store-side timeout.
- A normal stop after startup completed never cancelled this token, so it did not log this error before and does
  not now.

### Changed — `QueueManager.GetQueueObjectsForMember` reads the member's queue set live

It is still lazy and returns the same queues. It now walks the member's queue set directly instead of a locked
copy, so a queue added to or removed from that member during enumeration may or may not appear.

### Changed — `AudioSocketServer` waits between failed accepts

After an accept failure other than a cancellation, `AudioSocketServer` still logs `AcceptError` and keeps
accepting. It now waits before the next attempt: 100 ms at first, doubling up to 5 s, and back to 100 ms after a
successful accept. `StopAsync` cancels a pending wait at once.

- Under a persistent failure, such as running out of file descriptors, the log grows by at most 12 entries a
  minute. Before, it grew by one entry per retry, without limit.
- A connection that arrives during a wait stays in the listen backlog until the wait ends.

### Fixed — `AudioSocketServer` logged a client that never sent its UUID as a connection error

In `Verbara.Sdk.VoiceAi.AudioSocket`, a client that connected and sent no UUID frame within
`AudioSocketOptions.ConnectionTimeout` was logged at Error as `[AudioSocket] Error handling connection`, with an
`OperationCanceledException`. It is now logged at Warning, as designed:
`[AudioSocket] Connection did not send UUID frame within timeout, closing`.

- Stopping the server while a connection still waited for its UUID logged that Error once per waiting connection.
  Those connections are now closed with no warning and no error.
- An exception after the UUID arrives, including an `OperationCanceledException` from an `OnSessionStarted`
  subscriber, is still logged as a connection error. A connection that ends before sending its UUID still does not
  count as an accepted session.

## [2.5.2] - 2026-09-13

### Fixed — A bidirectional NATS bridge opened a second connection and never closed it

With `NatsBridgeOptions.Subscribe` set, `NatsBridge` opened two NATS connections instead of sharing one between
its publisher and its subscriber, and the subscriber's connection stayed open after `StopAsync` and dispose, once
per bridge instance. The public constructor built the default connection factories twice, each build with its own
shared connection. It now builds them once, so the bridge holds one connection and closes it on stop; the public
API is unchanged. A new integration test counts client connections through the NATS monitoring endpoint
(`/connz`): 2 while running and 1 after stop and dispose before the fix, 1 and 0 now.

- `NatsConnectionPublisher` no longer swallows exceptions from `NatsConnection.DisposeAsync`, so
  `NatsBridge.StopAsync` now logs them through its existing dispose-failure warning (event id 6), which that empty
  catch had kept from ever firing. No test makes `NatsConnection.DisposeAsync` throw, so that path is not exercised.

### Fixed — BREAKING: `AmiConnection.ConnectAsync` completed as Connected when cancelled during version detection

After login, `ConnectAsync` asks Asterisk for its version, falling back to a CLI command and then to "Unknown".
Both fallbacks also caught the `OperationCanceledException` raised when the caller cancelled `ConnectAsync`, so
the connect completed as Connected with version "Unknown"; with `AutoReconnect` on, the reader loop, already bound
to the cancelled token, exited at once and handed over to the reconnect loop. `ConnectAsync` now throws
`OperationCanceledException` once the caller's token is cancelled. A probe that fails or times out on its own still
falls back as before, so `ConnectionTimeout` and `DefaultResponseTimeout` behave as they did.

### Fixed — Disposing `AriClient` during a reconnect left the reconnect loop running

`AriClient.DisposeAsync` did not stop a reconnect that was already backing off. The loop kept going, dialled
Asterisk again after disposal and never disposed the new WebSocket. Disposal now stops it, and
`AriClientStateTests` pins that.

### Changed — `BasicAmiExample` stops gracefully on Ctrl+C

Its wait used a cancellation token nothing could cancel, so its `finally` never disconnected on Ctrl+C. Ctrl+C
now cancels the connect, the ping and the wait alike, and the example disposes its cancellation source.

### Changed — CodeQL triage: behaviour-preserving cleanups, and a functional test that now proves its name

- `LiveStateRecoveryTests.ChannelManager_ShouldClearOnReconnect` now proves that `VerbaraServer` clears tracked
  channels on reconnect: it creates a tracked channel, cuts the AMI link through Toxiproxy before restarting
  Asterisk, and fails with the clear disabled. The previous version originated to an extension the functional
  dialplan does not have, so its channels were hung up at once and none was tracked when Asterisk restarted; it
  passed even with the clear disabled.
- `ConfigFileReader` resolves relative `#include` paths with `Path.Join`; absolute includes are unchanged and now
  tested. `SessionReconciler.TryMarkTimedOut` merges its nested guard with the same short-circuit order.
  `VerbaraOpenTelemetryBuilder` shares one add-if-absent helper. The AMI source generators read field-name
  mappings with LINQ; the code they generate for `Verbara.Sdk.Ami` is byte-identical before and after.
- Swallowed shutdown exceptions in the AMI and VoiceAi STT loops now say why in a comment. VoiceAi disposes its
  synthesis and resampler sources with using declarations, and `MelSpectrogram.Compute` is split into its
  log-scale and normalize steps.
- Tests dispose what they own, drop unused locals and compare a float confidence with a tolerance.
  `WebhookSubscriberExample` disposes its `HttpListener`, and `MultiServerExample` no longer resolves a logger it
  never used.

### Fixed — Twelve shipped packages skipped package validation, and nothing noticed

Package validation is the only check in this repo that catches an unintended binary break, and twelve of the
29 packages were not running it. `Verbara.Sdk.Cluster.Postgres`, `.Cluster.Primitives`, `.Data.Npgsql`,
`.OpenTelemetry`, `.Push`, `.Push.AspNetCore`, `.Push.Nats`, `.Push.Webhooks`, `.Resilience`,
`.Sessions.Postgres`, `.Sessions.Redis` and `.VoiceAi.TurnDetection` each set
`<EnablePackageValidation>false</EnablePackageValidation>` in its own project file. A package that is not on
nuget.org yet has no baseline to compare against, so each opt-out was right the day it went in (2026-04-13 …
2026-05-23) — and none was removed once the package shipped. A project with validation off downloads no
baseline, runs no API compatibility check and packs green, so the 2.5.1 release-hygiene entry's "all 29
packages pack clean against it" was true of packing, and validation covered 17.

- **All 29 are validated now.** The twelve opt-outs are removed. Against the 2.5.1 baseline, pack downloads all
  29 baselines and reports no `CP` or `PKV` diagnostic. None of the twelve was compared when its releases were
  cut; compared afterwards against 2.4.0, pack reports no `CP` or `PKV` diagnostic either, and the releases
  before 2.4.0 remain unchecked.
- **A guard keeps it that way.** `scripts/ci/check-package-validation-coverage.sh` fails when a shipped project
  skips validation although its package is on nuget.org at the baseline version. That is the moment validation
  becomes possible, so a new package can still opt out, and the PR that moves the baseline past its first
  release has to drop the opt-out. The guard reads MSBuild's evaluation rather than grepping the project,
  because validation can be switched off without that spelling: in an imported props file, through another
  property, by `PackAsTool` or `DisablePackageBaselineValidation`, by a per-project baseline, or with ` true `
  written with spaces. Letting validation run but report nothing counts as skipping it: `RunApiCompat` in any
  spelling MSBuild reads as false (`no`, `off`, `!true`, …), or a suppression file generated during pack
  (`ApiCompatGenerateSuppressionFile`, or its older name `GenerateCompatibilitySuppressionFile`, reading as
  true) — each measured to pack green over a removed public method. It runs in the required
  `Pack Warnings Gate`, so it blocks the PR that adds an opt-out; 106 checks run in `Coverage Script Tests`,
  and 14 more against real MSBuild run next to the guard (ADR-0055 addendum "all 29 packed, but only 17 were
  validated").
- **Still not checked:** anything decided after evaluation or by a global property that pack sets — a target
  that switches validation off before `Pack`, a condition on `_IsPacking`, `-p:EnablePackageValidation=false`
  on the pack command line; `CP` findings suppressed one at a time through `NoWarn` or a committed
  `CompatibilitySuppressions.xml`; and behavioural breaks, which no API comparison sees. Ten of the twelve
  still have an empty `PublicAPI.Shipped.txt` — everything they have released is listed as unshipped — and
  that is not repaired here (ADR-0023, addendum 2026-09-12).

### Fixed — BREAKING: every resampler came out 6 to 15.6 dB quieter than it went in

`ResamplerCoefficients` built each polyphase filter from `sin(2π·Fc·x)/(π·x)`, an impulse response that already
carries its passband scale, and then multiplied it by `2·Fc·L` under a comment saying this made the gain unity.
The scale was applied twice, so every branch summed to about `2·Fc` instead of 1, and every rate pair
`ResamplerFactory` supports attenuated what it resampled. Measured before the fix with DC and a 300 Hz tone:

| Pair (both directions) | Output level |
|---|---|
| 8 kHz ↔ 16 kHz, 24 kHz ↔ 48 kHz | −6.0 dB |
| 8 kHz ↔ 24 kHz, 16 kHz ↔ 24 kHz, 16 kHz ↔ 48 kHz | −9.5 dB |
| 8 kHz ↔ 48 kHz | −15.6 dB |

- **Output is now at the input level.** The filter is scaled by `L` alone. Every branch of all twelve tables
  sums to 1 within 2.8e-5. DC comes out at 0.0000 dB on every pair, and 300 Hz and 1 kHz within 0.09 dB.
- **BREAKING in the plain sense.** No API changes, but the same PCM in now produces louder PCM out, by the figure
  in the table. Affected:
  - `OpenAiRealtimeBridge`, in both directions, whenever the caller rate is not 24 kHz. An 8 kHz or 16 kHz call
    reached the model 9.5 dB low and heard the model's reply 9.5 dB low; a 48 kHz call lost 6.0 dB each way.
    With `VadMode.ServerSide`, the default, OpenAI's voice activity detection now hears an 8 kHz or 16 kHz
    caller 9.5 dB louder than in 2.5.1, so speech start and barge-in may trigger on quieter sound than before.
    That consequence was not measured against the live API.
  - `SmartTurnDetector`: its 8 kHz → 16 kHz resample fed the model's mel front-end 6.0 dB low. Its silence and
    barge-in checks read the 8 kHz input directly and are unaffected.
  - Any direct `ResamplerFactory` or `PolyphaseResampler` caller.
- **Remove any gain added downstream to make up for the loss.** Otherwise the audio is boosted by the same
  amount, and near full scale it clips: `Process` saturates to the 16-bit range rather than wrapping.
- **The fix also removes headroom the bug was hiding.** In 2.5.1 every measured output peaked at least 4 dB
  below its input. Speech normalised to 0 dBFS now clamps a few samples at inter-sample peaks: at most 12
  samples in 3.76 s, by up to 0.75 dB, and none once normalised to −1 dBFS. Full-scale square waves and steps
  overshoot by up to 2.4 dB and are clamped.
- **Turn detection barely moves.** On the suite's model test (six frames of a 440 Hz tone, then silence) the
  end-of-turn probability goes from 0.7287846 to 0.7286941, EndOfUtterance both times. On four recorded speech
  clips at 8 kHz, every EndOfUtterance fired on the same frame before and after the fix; the largest probability
  shift was 0.681 → 0.651.
- **The tests now check level instead of coefficient values.** The tests that pinned coefficient values give
  way to level tests on all twelve pairs: every branch sums to 1; DC, 300 Hz, 1 kHz and 0.8 of the lower
  Nyquist come out at the input level; image and alias rejection at the tested tones is no worse than before.
  A pair added to the factory without level rows fails the suite, and with the old factor restored 60 of the
  project's 155 tests fail. The frame-continuity test's fixed bound of 2000 sat just above a real step at full
  level (1928 inside a frame); the bound is now computed from the tone.

Not changed: the filter's shape. Each table is multiplied by one constant, so rejection at the tested tones
moves by at most 0.017 dB. Images of a tone at 0.65 of the lower Nyquist are 88.5 to 89.9 dB down (106.7 dB for
24 kHz → 16 kHz), and aliases of tones at 1.4 to 2.1 times the output Nyquist are 83.6 to 89.0 dB down. Closer
to the output Nyquist every decimating pair rejects far less, before and after the fix: 24 kHz → 8 kHz returns
a 5 kHz component at 3 kHz only 23 dB down, and 48 kHz → 8 kHz only 12 dB down. Rejection reaches 80 dB at
about 1.25 times the output Nyquist for 24 kHz → 16 kHz, 1.35 times for 16 → 8 and 48 → 24 kHz, 1.5 times for
24 → 8 and 48 → 16 kHz, and 2 times for 48 → 8 kHz. The five pairs that filter with a single 32-tap branch at
the input rate (16 → 8, 24 → 8, 48 → 8, 48 → 16 and 48 → 24 kHz) also roll off before the band edge, by −0.33 to
−2.92 dB at 0.8 of the output Nyquist.

### Fixed — A release is no longer blocked by checks that say nothing about its build

`v2.5.1` did not publish on its first attempt. `publish.yml`'s provenance gate refuses a commit with
any non-green check run, and it counted `release-hygiene.yml`'s — a workflow that runs on the push
landing the release commit, a minute before the tag exists, and so reports "staged but never tagged"
on exactly that commit, by design. The gate printed `1 failure` and `14 success` without naming the
check, and nothing reached nuget.org until both runs were re-run by hand. Had the hygiene run landed
after the tag instead, its ApiCompat Baseline check would have failed — the new tag outranks the
baseline — and blocked the gate the same way.

- **The gate now ignores `release-hygiene.yml`'s check runs, identified by workflow path.** Each check
  run is mapped to its check suite and to the workflow run that owns it. Check-run names are not
  unique — two appear twice on the 2.5.1 commit itself — so a check called `Publish Liveness` in any
  other workflow still counts. The job gains `actions: read` to read workflow runs.
- **Dependabot's update runs are ignored too.** They attach to whatever commit is the HEAD of `main`
  when they start and often end `cancelled`; `v2.5.0`'s commit carries one, which would refuse a
  re-run of that publish. Their GitHub-assigned path, `dynamic/dependabot/dependabot-updates`, is one
  no workflow file in the repository can have, and no other dynamic workflow is ignored.
- **It fails closed.** A check from an app with no workflow run is not ignored; unreadable or wrongly
  shaped input blocks the release; and if nothing completed is left after the exclusion, the gate
  still fails with "nothing proves this commit was ever built".
- **A failure names what failed.** Each non-green check run is reported with its workflow path, and
  what the gate ignored is reported as a notice instead of applied silently.
- **The rules are tested on the PR that edits them.** They moved from inline workflow shell into
  `scripts/ci/check-release-provenance.sh`, covered by `scripts/tests/test_release_provenance.sh` in
  the always-run `Coverage Script Tests` job: the exact 2.5.1 shape, its mirror, a hygiene failure
  beside a real one, a cancelled Dependabot run, a borrowed check name, pagination and malformed
  input. Renaming `release-hygiene.yml` fails that job on the renaming PR. Replayed against the real
  check runs attempt 1 saw, it passes.

Still not checked: that any particular workflow ran — one green completed check run that neither
ignored workflow produced is enough evidence, including one from an app with no workflow run. Nor a
failed check that is being re-run: the latest attempt replaces it as soon as the re-run starts. The
fix takes effect from the next release, because a tag push runs `publish.yml` as it exists in the
tagged commit. ADR-0055 addendum (2026-09-12).

### Changed — CodeQL no longer reports notes on code the .NET SDK generates

633 of main's 1,082 open CodeQL alerts (at `99162772`) were in code the .NET SDK's own source generators
write under `obj/**/generated/`: 613 from System.Text.Json, 19 from Microsoft.Extensions.Options and 1 from
System.Text.RegularExpressions. All were maintainability notes (`cs/useless-cast-to-self` 443,
`cs/useless-upcast` 184, `cs/missed-ternary-operator` 5, `cs/nested-if-statements` 1) about code no change
here can reach. A CodeQL `paths-ignore` cannot exclude them: it is not honoured for a compiled language
analysed from a traced build, which is what `codeql.yml` runs.

- **Analyse, filter, then upload.** `Analyze (C#)` runs `analyze` with `upload: failure-only`, passes the
  SARIF through `scripts/ci/filter-codeql-sarif.sh`, and `upload-sarif` sends the result under the same
  `/language:csharp` category, so every other alert keeps its history and the generator ones close as fixed.
- **Only the .NET SDK's generators.** A result can be removed only if its primary location is under the first
  `obj` segment of its uri, at the first `generated` segment after it, in a folder whose name starts with
  `System.` or `Microsoft.`. Output from this repository's own generator (`Verbara.Sdk.Ami.SourceGenerators`)
  stays analysed whatever subfolders its hint names use, and the harness fails a PR that gives a project here
  a `System.*` or `Microsoft.*` name.
- **Never a security result.** Even there, a result is removed only if its rule resolves in the run's `tool`
  and carries neither a `security` tag nor a `security-severity`. A result whose rule does not resolve, whose
  references contradict each other, or whose rule metadata has the wrong type is kept, with a `::warning::`.
- **Fails closed.** Input that is not one readable SARIF 2.1.0 log makes the filter exit 2 and write nothing,
  so the job goes red and nothing unfiltered is uploaded. A failed analysis still uploads its diagnostics.
- **Tested.** `scripts/tests/test_filter_codeql_sarif.sh` runs 448 checks in `Coverage Script Tests`, both
  conditions in both directions. On main's SARIF the filter keeps 449 of 1,082 results and prints no warning.
- **Still not checked:** that exactly those 633 alerts close. The first analysis of `main` after this lands
  shows it (ADR-0051 addendum, 2026-09-12).

### Fixed — The session-store guide no longer publishes figures nothing measured

`docs/guides/session-store-backends.md` published session-store figures that no record held and no
test checked, and where 2.5.1's re-measurement of both session-store rows did reach them they were
wrong: a Redis save at ~250 µs against p50 30 µs, Postgres reads at 5-10 ms against a `GetAsync` p50
of 48 µs.

- **Deleted, not restated:** the backends table's `<0.1 ms` / `<1 ms` / `5-10 ms` read latencies,
  and the Benchmarks table's InMemory column and its `GetAsync`, `GetActiveAsync (1,000 active)` and
  `SaveBatchAsync (100 sessions)` rows. Nothing in the repository records a measurement of InMemory,
  `GetActiveAsync` or a 100-session batch. `GetAsync` is measured, in the `benchmark-analysis.md`
  addendum, but the record binds neither backend's, so the guide points there; and the read latencies
  claimed every read where the only read with a committed measurement, `GetAsync` over loopback, has
  Postgres at p50 48 µs. The read-latency column now says what a read costs, in words checked against
  each store's source, and the decision-guide bullets that leaned on "sub-millisecond" and "5-10 ms"
  state each backend's actual trade-off instead.
- **Bound:** the guide's Benchmarks section now publishes only the record's Redis and Postgres
  `SaveAsync` p50 and 500-session batch, with their date and runtime, and
  `PerformanceTableCoherenceTests` fails the build when that section stops stating any of them as a
  whole figure. It checks the section as a whole, not each table row, so a figure placed under the
  wrong backend, or an unbound figure added beside the bound ones, still passes
  (`docs/claim-registry.md`). The percentiles stay in the addendum, which the record does not bind.

### Security — A line break inside an AMI action or an AGI command is now rejected before anything is written

On the wire an AMI header ends at CR LF, an action ends at an empty line, and an AGI command ends at LF, so a CR
or LF inside a value turned one action or command into several. That matters wherever an application passes
externally sourced text into an AMI field or an AGI command.

- **Where it is checked.** `AmiProtocolWriter.WriteActionAsync` and `WriteFieldsAsync` check the action name, the
  ActionID and every field key and value, and `FastAgiWriter.SendCommandAsync` checks the command, before the
  first byte reaches the `PipeWriter`. Every public path goes through them: `IAmiConnection.SendActionAsync`,
  `SendActionAsync<TResponse>` and `SendEventGeneratingActionAsync` (on its first `MoveNextAsync`); the login in
  `ConnectAsync`; `AgiChannel.SendCommandAsync` for command objects and raw strings, and its convenience methods;
  and AsyncAGI over AMI, where the command travels as an AMI field value.
- **What the caller sees.** An `ArgumentException` whose message names the field, or its position when the key
  itself holds the break, and never includes a value. After a send rejects a line break nothing is left pending,
  no lock is held, and the connection or channel stays usable. A configured username with a line break makes
  `ConnectAsync` fail the way any other login failure does: the Login action is not sent.
- **Valid input is unchanged on the wire.** Every other character is written as before, including other control
  characters and U+0085, U+2028 and U+2029, whose UTF-8 bytes contain no CR or LF: all 148 generated AMI actions
  and all 53 AGI command types produce byte-identical output before and after. `AmiProtocolWriterBenchmark` shows
  no slowdown and no added allocation per action. A null action name, ActionID or `WriteFieldsAsync` field
  sequence now throws `ArgumentNullException` before anything is written.
- **If you pass externally sourced text into AMI fields or AGI commands**, strip or reject line breaks before
  calling. Code that catches exceptions broadly around a send now sees an `ArgumentException` there.
- **Not changed:** with Debug logging (AGI) or Trace logging (AMI) enabled, the command or field text is logged
  before the check runs, so a rejected value can still reach a log sink.

## [2.5.1] - 2026-09-12

### Fixed — Nine public claims were false, and now something executes them

`README.md` sells this SDK on numbers, and a number nobody executes decays silently: the code
changes, the figure does not, and the first person to find out is a prospective user. Auditing every
quantitative claim in the living public docs turned up nine that were already wrong.

| claim | published | actual |
|---|---|---|
| AMI parse throughput (`README.md`) | 1.53M events/sec, 653 ns | **1.62M / 617.6 ns** — the published pair was the *pre-patch* figure, so the SDK understated itself by 6% |
| turn-detection CPU latency | ~12 ms | **26.18–37.30 ms** depending on utterance length — the figure came from a vendor blog measuring raw ONNX on a different model version |
| ADR count | 37 | 53 |
| `EventPumpCapacity` default (`docs/README-technical.md`) | 10,000 | **20,000** — a reader sizing a buffer off the docs halved it |
| "**all** VoiceAi packages expose an `ActivitySource`" | all | **3 of 7** — falsifiable against the very array the sentence cites as proof |
| Push packages | 2 | 4 |
| AMI surface (`docs/README-technical.md`) | 111 actions, 215 events | 148, 278 |
| package count (`docs/README-commercial.md`, `CONTRIBUTING.md`) | 28 | 29 |
| headline version (`README.md`) | v2.2.1 | 2.5.0, tagged |

**What now executes.** `docs/claim-registry.md` is the single answer to "is this claim guarded?" —
every quantitative figure in the living public docs, with a declared class and its guard.
`PerformanceTableCoherenceTests` binds each README Performance figure to a committed measurement
record and fails the build when they drift; a second test refuses a *new* table row that ships
without a record entry, because walking the record alone would let one through. The bundled ONNX is
pinned by content hash — by hash and not by length, because upstream's v3.1-cpu and v3.2-cpu are two
bytes apart and a length pin would pass a silent downgrade from 94.26% to 90.66% accuracy. And
`Tests/Verbara.Sdk.Benchmarks/baseline.json` gives the weekly performance workflow a baseline to diff
against, closing the `|| true` hole where a benchmark that never ran read as green.

**Numbers deleted rather than restated.** The turn-detection latency figure is gone from the README
and not replaced: it is measured now, but its benchmark has no calibrated band yet, and publishing an
enforceable claim with no gate behind it is the habit this change exists to break. asterisk-java's
GitHub star count is gone too — a third party's metric about a third party's repository, wrong the
day after it is written. Both deletions are recorded with what would bring the number back.

**Accuracy is now stated as upstream's measurement**, cited to their per-version benchmark rather
than to a model card that states no figure at all, and bound to the shipped artifact by the hash pin.

No `PackageVersion` bump and no `v*` tag: this change touches docs, tests, benchmarks, one scheduled
workflow and three lines of packaging metadata — no shipped `src/` behaviour, so there is nothing to
publish to nuget.org.

### Fixed — A cancelled caller asking for blank text now faults on every TTS surface

`CartesiaSpeechSynthesizer` and `SpeechmaticsSpeechSynthesizer` took their blank-text `yield break`
**before** observing the caller's token, so a consumer that had already cancelled received an empty
sequence — the same answer as "nothing to say", with no other signal in the SDK to tell the two
apart. `streaming-session-lifecycle` states the opposite: a requested cancellation takes precedence
over the sequence ending quietly. Both now observe the token at iterator entry (#230), where
Deepgram, ElevenLabs and Lmnt already did.

- **Behaviour change, bounded to one input on two surfaces.** It cannot affect an enumeration whose
  token is not already cancelled, and it cannot affect a cancelled enumeration of non-blank text —
  that already threw from the transport. Blank text with a live token is unchanged everywhere: zero
  frames, no session opened, no request issued.
- **Enumerated by selectable path, not by provider name.** The finding that opened this change named
  four synthesizers and one defect. The package ships six classes over seven paths — Lmnt carries two
  transports behind one guard — and re-measuring all seven found the same defect on Speechmatics as
  well. A closed provider list under an open contract hides the surfaces nobody looked at
  (ADR-0052); the coverage added here is one test per path, including Azure, which satisfies the
  contract with no guard of its own because its cancellation surfaces from `HttpClient`.
- **Both guards are witnessed.** Removing either turns exactly one test red — its own — and leaves
  the rest of that surface's suite green.

### Added — Cancellation is now witnessed with frames in flight, on all eight WebSocket surfaces

The class A/B sweep left the eight WebSocket fakes with seven cancellation tests between them and
recorded that as a gap. Measured again here, the gap is sharper than the bullet said: **none of the
eight cancelled a session that had frames in flight** (#227). Six hand
`StreamAsync`/`SynthesizeAsync` a pre-cancelled token, so the entry guard fires and no socket is
ever opened; the seventh cancels on a live socket the fake is holding *silent*; the eighth —
Cartesia TTS — had no cancellation test at all. Nothing in the suite could tell a cancellation from
a stream that had already finished.

- **`OutboundFrameGate`** (`Verbara.Sdk.TestInfrastructure`) — an opt-in decorator on
  `WebSocketTestServer` that stops the server writing after its Nth outbound message. Stated once on
  the shared substrate rather than as eight per-fake knobs, because "hold the next frame" is a
  property of the transport and not of any vendor's protocol; with no gate armed the session gets
  the raw socket, so no existing test can be perturbed by it. `WebSocketTestServer` also exposes
  `SocketState`, which only one of the eight fakes previously had.
- **Eight mid-flight cancellation tests**, one per surface: cancel from inside the caller's own
  `await foreach`, one transcript or one audio chunk in, with the fake parked on a frame it cannot
  deliver. Each asserts four things — the throw came out of the subject with the consumer holding no
  token (ADR-0052 F3), exactly one item had reached the caller, the server socket was `Open` at that
  instant, and the fake still had a frame in hand. Neutralising the hold turns all eight red on the
  *third* of those: the caller drains the whole stream first (7, 8, 9 and 6 chunks — every frame the
  four TTS recordings contain) and only then sees the token. It still throws
  `OperationCanceledException` while doing it, which is why the six pre-existing tests that assert
  only "it threw" could not have caught this.
- **Cartesia TTS gained the cancellation test it never had.** Its throw comes from
  `ClientWebSocket.ConnectAsync` rather than an entry guard — the other three TTS synthesizers open
  with `ThrowIfCancellationRequested` — measured 10/10, and it carries the linked connect token, not
  the caller's. `TaskCanceledException` derives from `OperationCanceledException`, so the contract
  holds and no `src/` change was needed.
- **Four `CloseSent` witnesses.** `while (ws.State is Open or CloseSent)` in each STT fake's receive
  loop is what keeps it reading across the fake's *own* `CloseOutputAsync`, for the one read that
  receives the client's close frame. No shipped recognizer sends one, so the fence had no possible
  witness; the new tests drive each fake with a raw `ClientWebSocket` instead. Dropping the disjunct
  fails **4 of 133** tests — the four just added. The four whose name is about half-closing stay
  green, because they assert `false` against clients that never half-close and cannot tell a fake
  that watches for the frame from one that stopped looking.

### Removed — `DeepgramTtsFakeServer.HangForever`

The sweep found it unreachable — declaration plus its own `if`, no assignment anywhere — and kept it
on the argument that a mid-stream cancellation test on that surface would need it. That test now
exists and does not: the hold it needs is on the fake's outbound side mid-delivery, which is a
different condition from a session that answers nothing at all. The property and its dead branch are
gone (#227). `LmntWsFakeServer.HoldOpenUntilDisposed` stays and is **not** the same finding — it is
set by a test and does execute; what it lacks is any assertion that can distinguish it from
`await receiveTask` (re-measured 10/10 green with the swap in place, now against both of that
surface's cancellation tests).

### Added — Release hygiene: the two states that produce no signal now produce one (ADR-0055)

`publish.yml` only runs on a tag push and `ci.yml` drops its post-merge run, so between them nothing
looks at the repo after a PR lands until somebody pushes a tag. The 2.4.0 → 2.5.0 cycle spent that
blind spot well: 88 commits, 19 of them touching `src/`, a month between tags, and one CHANGELOG
section that reached 117,711 of GitHub's 125,000-character release-body cap. Nothing was red, because
nothing was looking.

- **`scripts/ci/check-publish-liveness.sh`** — fails when a version is staged but never tagged, and
  when unreleased shipped content has been waiting past a budget (14 days, or an `[Unreleased]`
  section past 90% of the release-body cap). The budget is the design: this repo cuts tags by hand
  roughly monthly, so unreleased content is the *normal* state, and a check that failed on its mere
  existence would be red most of every month. Replayed against that cycle it is quiet on 2026-08-02
  and fails on 2026-08-15 — ten days before the tag actually went up. Adapted from Sdk.Pro's script
  of the same name rather than copied; Pro auto-releases on every push, so its calibration destroys
  the signal here.
- **`scripts/ci/check-apicompat-baseline.sh`** — `PackageValidationBaselineVersion` is the only thing
  in this repo that catches an unintended binary break, and it goes stale after every release without
  anything noticing: it sat at `2.1.0` while 2.2.x, 2.3.x and 2.4.0 shipped, passing the whole time.
  It now ratchets to the newest published tag, and also fails if that baseline is not resolvable on
  nuget.org. Moved to **2.5.0** here; all 29 packages pack clean against it.
- Both run in a new **`release-hygiene.yml`** on `push: main` and weekly — a notification, not a
  merge gate, because blocking a PR on "a release is overdue" would stop unrelated work. Both carry
  39 unit tests in `Coverage Script Tests`, since a broken guard fails the same way the bug it guards
  against fails: silently, green.

### Fixed — The release provenance gate no longer depends on how the tag was created

`repos/.../commits/<sha>/check-runs` cannot resolve a sha that is not a commit, and on a tag push
`$GITHUB_SHA` is only reliably a commit when the tag is **lightweight** — for an annotated tag it can
be the tag object's sha. This repo has published annotated tags before (`v2.2.1` and `v2.3.0` are the
most recent), so the gate would have failed a perfectly good release for a maintainer reaching for
`git tag -a` out of habit. It now peels `${GITHUB_SHA}^{commit}` first, which is a no-op on a
lightweight tag and correct on an annotated one.

### Fixed — Both session-store figures were re-measured, and the Postgres single-save figure was measuring the WAL flush

The two session-store rows of `README.md`'s Performance table were re-measured on 2026-09-12 — same
instrument and machine model as April, five runs each, median published — and both are now bound to
the committed record, with their own date and runtime stated under the table and checked by
`PerformanceTableCoherenceTests`.

- **Redis was understated ~2.6× on single saves and ~1.4× on batch**: now **~33.3K saves/sec
  (p50 30 µs) / batch 91,021 sess/sec**, where the table said ~12.6K (p50 79 µs) / 65,738. The Redis
  store's code did not change in between; the StackExchange.Redis 2.12.14 → 3.1.13 bump is a
  plausible, unverified cause.
- **Postgres batch was understated by 42%**: the measured **13,489 sess/sec** is 42% above the
  published 9,491. That rise is not credited to the Dapper removal: the runtime, PostgreSQL, Npgsql,
  Docker and the kernel all moved too (see the addendum to `docs/research/benchmark-analysis.md`).
- **Postgres single-save latency is unchanged — ~500 saves/sec (p50 1.97 ms) — because it is the
  measuring machine's WAL flush rate**: one fsync per commit, ~2.0 ms on that storage, not SDK code.
  The old attribution to JSONB parsing and indexes was wrong.

### Security

- **`Microsoft.SourceLink.GitHub` bumped `10.0.301` → `10.0.303` to clear
  [GHSA-23fw-v26w-5fgq](https://github.com/advisories/GHSA-23fw-v26w-5fgq)** (CVE-2026-62900) —
  MEDIUM, CVSS 5.9, CWE-212 information disclosure in `Microsoft.Build.Tasks.Git`, which
  `Microsoft.SourceLink.GitHub` brings in at its own version. **Advisory drift, not a change of
  ours**: it was published 2026-09-08, after `main`'s last green run, and under
  `TreatWarningsAsErrors` NuGet audit's `NU1902` is a build error — so every `src/` project failed to
  restore, the merge queue ejected the next pull request to reach it, and the weekly
  `perf-regression.yml` run would have failed at build. **The package runs at build time only**:
  `Directory.Build.props` references it with `PrivateAssets="all"`, so it is not a dependency of any
  published package, and the `repository` URL in the published `Verbara.Sdk` 2.5.0 `.nuspec` carries
  no credentials. `Verbara.Sdk.Pro` and `Verbara.Platform` reference no SourceLink package and are
  unaffected.

## [2.5.0] - 2026-08-24

### Fixed — Tests: eight WebSocket fakes carried fences nobody had watched fail, and four of them could hang forever

`ADR-0045` gave the in-process fakes four rules, and two of them — answer on a protocol sentinel,
hold open on the fake's own token — no guard can reach. Reading a fence proves nothing: the converted
suite's hold-open flag was `await receiveTask` for months while every test over it stayed green. So
each of the thirteen fences across the four STT and four TTS fakes was **removed, the suite run, the
failure recorded verbatim, and the fence restored** (#216). Eight hold; five hold nothing, each for a
different reason. Wall clock before and after, through the same 30-run harness: **zero** — the
median moved 18 ms and 13 ms, about one standard deviation of its own sample, and is reported as
noise rather than as a result.

- **An idle run is not a measurement.** Three of the four TTS sentinels are green when deleted on an
  idle 24-core box and red only under load: ElevenLabs 6/6 green idle, 9/10 red saturated; Deepgram
  0/6 idle, 5/5 saturated. A single-regime protocol would have written three live fences down as
  dead — the same error the converting change made, running the other way. None of the STT fences is
  load-gated, and the mechanism is visible: their absence leaves a capture property permanently
  `null`, which is an assertion failure, not a race.

- **Four STT fakes could hang forever, and now fail in 10 s instead.** Neither side of an STT session
  carried a read bound. Suppressing one frame — the client's terminator sent as `Binary`, so the
  fake's `Text` branch never fires — left a single test running past a 90 s kill and its whole class
  past 600 s, against 101 ms restored. All four fakes gained a `SessionReceiveCeiling` linked to the
  server token; with it, the same probe fails 12 tests at exactly `[10 s]`. The **client** side is
  untouched and is the real exposure: no recognizer's receive loop has a timeout either, so a live
  vendor that goes silent without closing parks `StreamAsync` — routed to `longevity-soak-and-chaos`
  rather than fixed under a test change.

- **A throwing reachability probe is worthless on this substrate, which invalidated evidence
  mid-sweep.** `WebSocketTestServer` catches every session-handler exception and still completes
  `SessionCompleted`, so a throw at an *end-of-session* branch is indistinguishable from the session
  ending normally — while the same throw mid-session goes loudly red (measured: 15 of 125 tests).
  Both fences worth probing sit at the end. One verdict here had been justified that way and was
  re-proved on a repo-wide grep instead; the probe idiom for this substrate is `Environment.FailFast`
  plus a positive control that makes it fire.

- **The `CloseSent` half-close detector is true, live, and unwitnessed — in all four STT fakes.** The
  comment above it, duplicated verbatim four times, describes a real defect; the branch it guards is
  provably unreachable against the client as it ships (probes across 625 test executions), and the
  assertion it feeds is a negative one. Removing it does not turn that test red — **it turns it
  vacuous**, which no pass/fail sweep can see. Kept, and now labelled as a regression tripwire rather
  than as coverage.

- **Two hold-open flags are correct and cannot be shown to be.** `DeepgramTtsFakeServer.HangForever`
  has no consumer anywhere in the repo — declaration and its own `if`, no assignment.
  `LmntWsFakeServer.HoldOpenUntilDisposed` is reachable and live, but with no client half-close there
  is nothing to end the receive loop, so `await receiveTask` parks exactly as long as the hold-open
  does: unfalsifiable, not verified. Both now say so in source. `LmntWsFakeServer` gained the
  `SocketState` observable so its cancellation test can state what actually held at the cancel, and
  the test's unverified prose claim was replaced by what measurement supports.

- **No suite cancels a session with frames in flight.** Eight fakes, **seven** cancellation tests —
  `CartesiaSpeechSynthesizerTests` has none at all. Six throw before the socket opens; the seventh,
  `LmntSpeechSynthesizerWsTests`, cancels on a live socket it has first silenced
  (`AudioFramesToSend.Clear()`) and asserts `WebSocketState.Open` held at the cancel. So
  `HoldOpenUntilDisposed` does have a consumer — one that stays green whether or not the hold works
  — and `HangForever` is the flag with none. Named as a coverage gap rather than papered over, and
  closed by `voiceai-midstream-cancellation-coverage`.

  *This bullet originally read "eight cancellation tests, every one throwing before the socket
  opens — which is why neither hold-open has a consumer". The gap is real; the count and the shape
  were not, and one of the two flags is consumed. Corrected before release rather than after, since
  2.5.0 is untagged. The archived change keeps its original wording as a period-correct record.*

### Fixed — Tests: the pipeline harness waited 15 s on a clock the pipeline never reads

Thirteen `Task.Delay` barriers paced the three `VoiceAiPipeline` test files — 300 ms after sending
frames, 500 ms for a response, 2 s to be sure a synthesis was still in flight (#214). `ADR-0045` says
a harness waits on a signal the subject emits; this change finds those signals, and negative-tests
every one of them. **15.18 s → 0.35 s** for the assembly (76 tests), 30/30 green idle and 30/30 under
CPU saturation. `sync-fence-baseline.json` drops the three files to zero.

- **Three sentinels, and the third was missing from the proposal.** `ITurnDetector.Analyze` — which
  the monitor loop calls synchronously, once per frame, on its own thread — orders frames; a
  synthesizer that parks between chunks orders the synthesis window. Neither can speak for the
  recognition, handler and synthesis work that runs *after* an end-of-utterance decision, which is
  what most of the barriers actually covered. The pipeline's own event stream is the third, and a
  wait on the end of a response cycle **counts the error event as an ending** — otherwise the one
  test exercising a failing stage is the one test left hanging. The delta spec was amended rather
  than worked around.

- **The detector sentinel decorates, it does not substitute.** Seven of the eight harness helpers
  register no `ITurnDetector` at all, so the pipeline builds its own `SilenceTurnDetector`.
  Scripting a fake in its place would have deleted the coverage those tests exist for;
  `ObservingTurnDetector` forwards every decision unchanged and signals per frame.

- **Two barriers were deleted, not replaced.** `SilenceTurnDetector` advances its utterance, silence
  and voice durations by one frame *per `Analyze` call* — it counts frames, not elapsed time — so the
  `Task.Delay(20)` pacing between sends was ordering nothing at all.

- **Ten signals were removed one at a time; four fail, six do not.** The six are reported rather than
  deleted, because 3.1 and 3.8 are the same helper shape in two files and only 3.1 fails: the wait is
  real, and what makes the difference is that the TTFA assertions all land on the first chunk. The
  underlying finding is recorded — four of these tests assert less than their names claim, and
  `await pipelineTask` is not a substitute for a cycle-end wait, since a session that ended by
  truncation also ended (`ADR-0053`). Each of the six was then re-run 15× under full CPU saturation:
  0/15 failures.

### Fixed — BREAKING: a successful barge-in faulted the session, and a cancelled pipeline session was counted as a failure

The two `VoiceAiPipeline` defects `ADR-0053` found and deliberately left for their own change (#212).
`ADR-0054` records the contract: **one owner for the synthesis token, and one answer for a cancelled
session.**

- **`_ttsCts` had four users and two owners.** `PipelineLoop` created and disposed it, `DisposeAsync`
  disposed the same field again, and the barge-in path snapshotted it, null-checked it and cancelled
  it. `CancellationTokenSource` throws `ObjectDisposedException` from `Cancel` after `Dispose` **even
  when it was already cancelled**, so **a successful barge-in — a feature working — was booked as a
  failed session and rethrown at the caller**. The field now has one owner: `PipelineLoop` creates
  and disposes it, everyone else may only ask it to cancel, and a gate nulls the field *before* the
  source is released. Whichever side wins, the loser sees a live source or a null field — never a
  disposed one.

- **`DisposeAsync` now cancels rather than releases**, and completes the event subject rather than
  disposing it. Both loops outlive the call and publish as they unwind; `OnCompleted` has already
  dropped every observer, so those publishes are silent, where `Dispose` made each one throw. That
  was a second, independent path to the same defect, reached through the barge-in's own event.

- **`voiceai.sessions.failed` changes meaning.** A cancelled session — a host shutdown, a caller
  timeout — used to land there, and now lands in `voiceai.sessions.completed`. `HandleSessionAsync`
  also **stops rethrowing on cancellation**. Both match what `OpenAiRealtimeBridge` has done since
  `ADR-0053`: one `ISessionHandler` interface, one number. This is the same family of telemetry break
  as `openai_realtime.sessions.failed` below, in the opposite direction — a dashboard counting
  shutdowns as failures will drop.

- **Two regression tests, ordered by construction, each failing on its own half.** The synthesizer
  parks between chunks and says so; the turn detector — which the pipeline calls synchronously, once
  per frame, on the monitor loop's own thread — says which frame it just decided on. No delay is
  involved in any ordering. Reverting only the `catch` fails the cancellation test; reverting only
  the ownership change, or only the subject-dispose removal, fails the barge-in test. The barge-in
  racing `PipelineLoop`'s own `finally` has **no seam that is not a sleep** — the window is a field
  read and the next statement — so it is closed by construction and said so in `ADR-0054` rather than
  papered over with a delay.

### Fixed — BREAKING: a hangup that overtook the first read faulted the audio stream; a cancel during session setup vanished from telemetry

Two defects in `Verbara.Sdk.VoiceAi`, one shape: state read after the code that owns it has already
torn down (#210). Both were recorded — and deliberately not fixed — while converting the Realtime test
suite under `ADR-0045`, because that change touched no `src/`. `ADR-0053` states the contract they now
follow: **a session's ending is classified by who ended it**, not by where it landed.

- **`AudioSocketSession.ReadAudioAsync` was an `async` iterator that read session state.** An
  iterator body does not run at call time — it runs on the first `MoveNextAsync`. A hangup arriving
  in between disposed the session's `CancellationTokenSource`, so the consumer's first read threw
  `ObjectDisposedException` **with an empty `ObjectName`**, discarding up to 256 already-received
  frames. The window is as wide as the gap between accepting a session and enumerating it. It now
  delivers the buffered audio and ends. **A `catch (ObjectDisposedException)` around this call
  becomes unnecessary** — it stays correct for the case it was written for, but no longer fires on
  ordinary hangups.

- **Measuring the other four orderings turned one defect into three.** A far-end hangup landing
  mid-enumeration was already correct (200/200). But an *owner* `DisposeAsync` landing there threw
  `OperationCanceledException` 200/200, because disposal never fired the hangup — so **a routine host
  shutdown was booked as a failed session**. And a socket EOF with no hangup frame released neither
  the `TcpClient` nor the `CancellationTokenSource`, leaving `IsConnected` reading `true` on a
  session its owner's registry had already dropped. Both are fixed on the same teardown path.

- **`ObjectDisposedException` now means one thing only: the owner disposed, then someone read.** It
  is thrown **from the call** rather than from a later `MoveNext`, and it names the type. A read
  method that must throw eagerly cannot be an iterator, so it is now a wrapper around a private
  iterator core that reads no session lifetime state at all.

- **`OpenAiRealtimeBridge` had a setup window outside its own handler.** `ConnectAsync`, the
  write-lock acquisition and the `session.update` send took the session token while sitting *above*
  the `try` whose cancellation filter existed for exactly them — and the `finally` owning the clean
  close, `SessionsCompleted`, `SessionDurationMs` and `SessionEnded` was attached to the inner try.
  A cancel there escaped as a fault and the session **vanished from telemetry**, having already
  incremented `SessionsStarted`. The two `try`s are now one, so there is exactly one site per
  instrument and widening the region cannot double-count. The far end departing mid-playback is
  handled where the write happens, for the same reason.

- **`openai_realtime.sessions.failed` will start reading non-zero** for genuine connect failures
  (refused, TLS, HTTP 4xx). Those previously escaped with **no accounting at all**, so a dashboard
  that has always read zero will move without the failure rate having changed.

- **Six regression tests, all ordered by construction rather than by delay.** The AudioSocket edge is
  the FIN: the transport dispose is the *last* statement of the teardown, so draining the peer's read
  to EOF is a happens-after edge on the whole teardown and cannot invert. The bridge's is a listener
  that accepts the connection and never writes the `101`, so only the token can end the connect. With
  `src/` reverted all six fail; 60/60 green across 30 runs idle and 30 under CPU saturation. The
  Realtime assembly now disables test parallelisation because its metric assertions read untagged
  process-wide instruments — measured cost **0.55–0.58 s against 0.34–0.35 s**, both under the 0.8 s
  `ADR-0045` recorded.

### Fixed — Tests: the Realtime suite waited 25 s to reach assertions that never needed a clock

Five bridge tests handed `HandleSessionAsync` a `CancellationTokenSource(5s)` and asserted whatever
had accumulated when it expired; three function-calling tests sat on `Task.Delay(300)`; the fake
server paced itself with 30/5/100 ms sleeps. The project ran in **25.87–26.06 s across thirty runs**
— a 0.19 s spread, which is the signature of five tokens expiring on schedule rather than of work
being done. `ADR-0045` turns the three recurring defects in this layer into contracts: a fake answers
on a **protocol sentinel**, holds open on its **own cancellation token**, and hands tests a
**snapshot** of captured frames.

- **The fake now waits for the client's `session.update` before answering**, and closes when its
  events are delivered. It also moves onto the shared `WebSocketTestServer`, which owns its port from
  the moment it binds — so the check-then-bind probe `HttpListener` forces (mitigated but
  unremovable under `ADR-0044`) is deleted rather than carried over. The old path called `CloseAsync`
  while its own receive loop had a receive outstanding: measurement showed the close *frame* reaches
  the peer but the handshake never completes, pinning each session handler for **4.99 s** waiting on
  a reply it could not read. That, not the delays, was where the wall clock went.

- **The tests' session token now carries no timer at all.** Every bound is a
  `WaitAsync(SignalTimeout)` whose expiry is a `TimeoutException`, so no test can still pass by
  timing out. **25.9 s → 0.8 s**, 59/59 green, 20/20 under CPU saturation.

- **Two assertions were replaced rather than ported, because they were measuring the fake.** A
  response `Duration > Zero` held only because the fake slept 5 ms between the two events; it now
  checks the interval between the two events the bridge published. `Bridge_UnknownFunction_DoesNotCrash`
  gained a positive sentinel — an absence assertion with no signal is satisfied by a bridge that
  never ran — plus the absence check its name always claimed.

- **Both fences are negative-tested, and one result was sharper than expected.** Restoring the delays
  fails the `session.update` fence 1-in-5 under load; clearing the hold-open flag does not merely
  weaken the cancellation test, it fails it 3/3 with `CloseSent` instead of `Open` — the recorded
  defect, reproduced on demand.

- **Two Governance guards, so neither class depends on review.** `FakeServerCaptureScanner` reports a
  fake handing out a collection its receive loop writes, discriminating by *who writes* rather than by
  member name, so configuration collections stay writable with no ignore list. `CancellationProvenanceScanner`
  enforces `ADR-0052` F3 — a cancelled token must not reach `ToListAsync`/`ToArrayAsync`/`WithCancellation`
  — and is negative-tested against history rather than a fixture: restoring the ten pre-fix cancellation
  tests makes it report exactly those ten. `sync-fence-baseline.json` drops from 329 barriers to 321.

- **Two production-side findings are recorded and deliberately not fixed here**, since this change
  touches no `src/`: a hangup that overtakes `AudioSocketSession.ReadAudioAsync`'s first `MoveNext`
  throws `ObjectDisposedException`, and one unguarded `await` in `OpenAiRealtimeBridge` before its
  loops start turns a cancel there into a faulted session. **One suite is converted; the other eight
  WebSocket surfaces are a separate sweep** — the Class C guard already covers all of them, Class A
  and Class B have been swept only here.

### Fixed — BREAKING: cancelling a synthesis truncated the stream in silence on two TTS surfaces

`ADR-0050 E6` said cancellation is never a failure — not counted, not wrapped, not thrown — and two
HTTP read loops implemented that literally, catching `OperationCanceledException` and ending the
sequence with `yield break`. The accepted `test-determinism` requirement said the opposite:
`SynthesizeAsync` SHALL surface `OperationCanceledException` at the next iteration boundary. Both
clauses were accepted, and nothing in CI compares an ADR against a living spec, so they disagreed
with nothing able to notice. `ADR-0052` settles it toward the spec: cancellation stays
not-a-failure, but it may not end the caller's sequence silently, because a truncated stream is
indistinguishable from a whole one — the exact shape ADR-0050 exists to retire.

- **`SpeechmaticsSpeechSynthesizer` and `LmntSpeechSynthesizer` over HTTP now propagate.** A caller
  that enumerates a cancelled synthesis with a plain `await foreach` used to receive a short stream
  and no exception; it now receives `OperationCanceledException`. Eight other
  `catch (OperationCanceledException)` sites in the same packages are deliberately unchanged — the
  discriminator is what the `catch` ends, not which package it sits in, so send and teardown paths
  keep swallowing.
- **Neither defective path had a cancellation test: the suite was not blind here, it was absent.**
  Speechmatics TTS had none at all, and LMNT's built its subject on `LmntTransport.WebSocket` and so
  never entered the HTTP loop. The requirement's scenario enumerates "(Deepgram, ElevenLabs, Lmnt)"
  under a normative sentence that binds every TTS synthesizer, and a closed enumeration under an open
  contract is how a surface goes uncovered while the suite reads complete. Two tests were written
  against the still-defective code and confirmed red for want of a throw before the fix went in.
- **Ten existing cancellation tests could not have failed either, and are repaired too.** Every one
  enumerated with `ToListAsync(cts.Token)`; `ToListAsync` checks that token itself at each iteration
  boundary, so it throws whether or not the subject does, and the assertion passes over a
  `yield break` identically to a propagated throw. All ten now enumerate with
  `CancellationToken.None`, so the token reaches the subject alone. All ten were green before and
  stay green — they were never the ones holding the line, which is how the defect survived beside
  them.

### Added — the conformance probe can now run, which it could not before

`scripts/probe-provider-conformance.py` shipped the *method* — the redaction, control and depth
rules, unit-tested and gated. It did not ship a line of network code, while its own docstring said
"the network calls live in the runner at the bottom". Every live run behind this record was
therefore an ad-hoc script written for the occasion and thrown away, so "probed with both controls"
rested on a procedure — which is the exact thing the record exists because nobody could reproduce.

- **The live runner.** Eight surfaces, three arms each — shipped, wrong path, invalid credential —
  addressed exactly as the shipped clients address them, since a probe built from vendor
  documentation agrees with a client built from the same misreading and finds nothing. `--probe
  <surface>` or `--probe all`. Hand-run and deliberately not wired to CI: it needs credentials and
  paid egress, and a probe nobody reads is a cost rather than a control. Module-level imports stay
  stdlib-only so the CI script suite keeps running without a dependency install; the RFC 6455
  primitives are borrowed from the capture tool by path rather than re-implemented, but the read
  loop is the probe's own, because that tool raises on a non-`101` and discards the close code and
  here both of those *are* the measurement.
- **All eight fixed surfaces re-probed, 2026-08-19**, with both controls on the same host in the
  same run. Full table in `docs/guides/provider-wire-conformance.md`. LMNT WebSocket gained the
  wrong-path control it had been missing — `/v1/ai/speech/stream-does-not-exist` answers `403` at
  the upgrade, so the arm can fail — and moves from `live + credential control` to
  `live + both controls`. AssemblyAI's route re-measured as still *not controllable*: an
  undocumented path served a complete session, transcript included. Speechmatics STT's
  `101`-then-close-`4001` reproduced on demand.
- **Two ways the instrument itself was wrong, found by running it.** It counted any non-JSON HTTP
  body as audio regardless of status, so a Speechmatics `401` with a 172-byte error body reported
  `172 B audio` against the *invalid-credential* arm — a control that appears to have produced
  speech. And it reported Cartesia TTS as having gone idle with the vendor sending nothing further,
  which reads as a vendor defect and was the probe's: the vendor had sent `done` and held the
  context open while the probe kept reading a socket the shipped client would already have left.
  `probe_ws` now stops at the terminator the shipped client breaks on. Both are recorded rather than
  quietly patched, for the same reason the redaction failure is: an instrument never caught being
  wrong has usually never been checked.
- **A third instrument was wrong, and this one failed loudly.** The governance guard that checks
  every shipping provider against the conformance record located the *Client type* column by
  position — the second cell of every Markdown table in the file — which was true while the file
  held only the two surface tables. Adding a third made it read `` `101`, `transcript` then `done` ``
  as a client type and fail the reverse-direction check naming it an orphaned row: right to fail,
  wrong about why. The column is now found by its header and a table that does not name it is
  skipped whole, which is also strictly stricter than what it replaced.

### Changed — the functional matrix now runs in the merge queue, not on every PR push

CI cost, not SDK behaviour: no package, public API or test was touched. Median `pull_request`
validation was **29.0 min** and a landing cost ≈ **60 min** in series, with tail outliers of 51.4 and
170.4 min. The critical path was two jobs stacked by one YAML edge — Unit Tests (9.0) → Functional
Tests (19.7) — where `needs: unit-tests` dated to the first CI commit with no recorded rationale.
Across **457 runs (2026-05-06 → 2026-08-18)** the functional job was the failing job on **zero** of
the 57 failed runs, and passed on all ~410 runs where it executed.

- **The heavy Testcontainers steps run on `merge_group` only**, widening the bot-only skip ADR-0039
  already carved. The full `[22, 23]` Asterisk matrix still gates every landing, so what moves is
  when a regression is reported — queue time instead of PR time. A `ci:functional` label opts a
  branch back in. The guard stays at **step** level and the PR matrix still expands, because a
  job-level skip strands the matrix-suffixed required check forever (#104/#105).
- **`functional-tests` no longer waits for `unit-tests`**, so the two heavy suites start together —
  this is what shortens the queue leg, 29.7 → ~20.5 min.
- **`ci.yml` and `codeql.yml` cancel superseded `pull_request` runs.** Nothing cancelled before:
  zero `cancelled` conclusions in 457 runs, which is how one run came to sit 2 h 22 min with Unit
  Tests merely queued. `merge_group`, `push:[main]` and the weekly CodeQL schedule are never
  cancelled.

Expected: **PR green ~29 → ~10 min, a landing ~60 → ~31 min.** Recorded as ADR-0051.

### Fixed — the shipped Speechmatics default voice was not a voice, and one Deepgram id does not exist

Both catalogs were transcribed from vendor documentation on 2026-05-03 and nothing re-read them
afterwards. Two entries had rotted by August, and neither was findable by reading the code: nothing
in the build compared a string constant against the roster of the service that receives it.

- **`SpeechmaticsOptions.Voice` defaulted to `eleanor`, which the service does not offer.** The
  vendor publishes four voices — `sarah`, `theo`, `megan`, `jack` — and rejects none of them nor
  anything else: `POST /generate/{anything}` answers `200 audio/wav`. Byte comparison cannot settle
  what it synthesised, because the service is stochastic and one voice asked twice for one sentence
  returns different audio of different length. Median fundamental frequency can: the four documented
  ids resolve to four speakers at **88 / 109 / 180 / 195 Hz** with a within-voice spread under 5 Hz,
  while `eleanor` measures **92 Hz** — indistinguishable from `jack` and from two deliberate
  nonsense segments. `eleanor` was never being honoured; every caller on the default was already
  hearing Jack. **The default is now `jack`, so the configuration describes what the service does
  and the audio callers receive is unchanged.**
- **The account-scoped `GET /voices` is not a usable roster and is no longer treated as one.** It
  named a single voice while three others demonstrably synthesised as distinct speakers. This
  supersedes the reading recorded earlier in this release.
- **`DeepgramVoices.Helios` carried `aura-2-helios-en`, which returns `400 "No such model/version
  combination found."`** There is no Aura 2 Helios; the voice exists only in Aura 1. The constant is
  now `HeliosLegacy = "aura-helios-en"`, which synthesises. Deepgram fails loudly on a bad id, so
  this one was always going to surface at runtime — unlike the Speechmatics default, which could
  not. **`Helios` itself stays, as an `[Obsolete]` alias carrying that same working id**: dropping a
  public `const` is a binary break (ApiCompat `CP0002` against the baseline), so callers who kept the
  old name keep compiling, and recompiling repairs the call instead of only renaming it. **With
  `TreatWarningsAsErrors` on, they do not**: the alias is the only new obsoletion in this release, and
  `CS0618` becomes an error like any other. It therefore carries `DiagnosticId = "VSDK0001"`, so that
  build can suppress this one rename with `<NoWarn>VSDK0001</NoWarn>` rather than silencing every
  obsoletion in its tree.

### Added — the catalogs are now checked against the vendors that have to accept them

- **`SpeechmaticsVoices`** — the four ids, each carrying its measured pitch, plus `IsKnown`. The
  comparison is **ordinal on purpose**: measured the same day, `sarah` returns the 180 Hz speaker
  while `Sarah` and `SARAH` return the ~90 Hz fallback, so case-insensitive matching would wave
  through a value the API silently ignores.
- **`SpeechmaticsOptionsValidator` now validates the voice at startup**, because the service never
  will. `SpeechmaticsOptions.AllowUnlistedVoice` opts out for callers who need a voice added to the
  preview after this release.
- **`VoiceCatalogConformanceTests`** (`Category=Realtime`, credential-gated, skips rather than
  passes when unconfigured) — walks every `public const string` each catalog declares and checks it
  against the live vendor roster: `GET /v1/ai/voice/list` for LMNT, `GET /v1/models` for Deepgram.
  Speechmatics has no usable roster, so that surface is checked acoustically instead, carrying both
  controls: the four voices must separate, and an unknown segment must land on the fallback. Verified
  by re-injecting both historical defects and watching three of the four tests go red.

### Changed — two catalogs now say what they are

- **`DeepgramVoices`** gains 16 measured ids and closes the 2026-05-03 `TODO(multilingual)`: one
  masculine and one feminine voice for German, French, Italian, Japanese and Dutch, read from the
  live catalog, plus Colombian, Latin American and Peninsular Spanish. Live counts are recorded
  (en=53, es=17, it=9, nl=9, de=7, ja=5, fr=2) so the subset is visibly a subset.
- **`LmntVoices`** states plainly that its six entries are a curated telephony subset of the
  vendor's 44 system voices, not the roster — any id from the vendor's list is supported. All six
  were re-checked live and still exist.
- The Speechmatics capture plan in `scripts/capture-provider-recording.py` follows the new default,
  and the fixture beside it was re-captured at `/generate/jack`.


### Added — two governance guards so provider conformance stops depending on memory

Every wire defect fixed in this release shipped past a green suite, and two of the habits that would
have caught them were prose in an ADR. They are build failures now. Both guards parse `src/` with
Roslyn from `Verbara.Sdk.Governance.Tests`, which carries **zero** `ProjectReference`s by design — a
guard that compiles against the thing it governs can be broken by the same edit it is meant to catch.

- **A production provider endpoint must be declared once** — in the provider's options type or a
  single named constant — never written inline at a call site. Fails naming file and 1-based line.
  Two sites remain exempt behind an inline `// endpoint-allow: <CATEGORY> — <reason>` marker with a
  closed category set, and the exemption tally is an exact-count ratchet, so a third cannot appear
  without a reviewer seeing the number change. Re-deriving that list against the current tree found
  the 2026-08-15 inventory of four sites was stale: three had already been remediated by this
  release's own route fixes.
- **Every provider client type must have a row in the conformance record**
  (`docs/guides/provider-wire-conformance.md`, which gains a **Client type** column). Fails naming
  the type and the file that declares it. The guard checks presence, never verdict — `not
  characterised` is a legal, passing status, because what must be impossible is shipping a provider
  whose conformance is simply unstated. It runs in reverse too: a row naming a type that no longer
  exists in `src/` also fails.

No shipped behaviour changes. `ADR-0048` gains a dated addendum recording what the probes settled
after the decision was written — including that AssemblyAI STT admits **no route control that can
fail**, so its route claim is discarded while its credential and frame evidence stand.

### Documented — Speechmatics TTS: one open question answered, one wrong answer withdrawn

- **The voice is selected by the path segment; a `voice` field in the body is ignored.** Measured by
  reintroducing the conflict deliberately, in both directions, six samples per arm. The field the
  route fix dropped was one the vendor was never reading.
- **The voice segment admits no control that can fail** — every segment returns `200 audio/wav`,
  nonsense included, apparently falling back to whatever voice the account is entitled to. A
  misconfigured `Voice` therefore degrades **silently**: the caller gets audio in some other voice
  and is never told. The route control on this surface is sound, so this is a control gap on a path
  *parameter*, not on the route — `ADR-0048 A6` records that D2 applies per varied dimension.
- **Consequently the earlier claim that the shipped default voice is validated is withdrawn.** It
  rested on that voice returning `200` on a route that returns `200` for anything. This entry left the
  default unchanged pending an operator decision, because the vendor's authoritative `GET /voices` is
  credential-gated and account-scoped. **That hold was lifted later in the same unreleased cycle** —
  see *Fixed — the shipped Speechmatics default voice was not a voice* above, where the default became
  `jack` once the vendor was measured to publish exactly four voices and the shipped value was not
  among them. The two entries are not in conflict once read in order: a `200` never proved the default
  was right, and the later run proved it was wrong.
- **Two measurement instruments were refuted before either produced a usable reading**, which is
  recorded because both fail silently on any route of this shape: byte identity does not
  discriminate here (same request twice → same length, different hash), and byte length only
  discriminates after the within-condition spread is measured (lengths move in exact 1536-B quanta,
  spread up to 4 608 B, so one sample per arm compares noise and still prints a verdict).

### Documented — the Class B frame-assembly fix was repairing a live defect, not a margin

The `EndOfMessage` assembly both Class B receive loops gained was filed as protection against a
length-dependent exposure that the short probe sentence could not reach. Measured against both
vendors on 2026-08-18, that premise was wrong: **ElevenLabs answered the 44-byte probe sentence with
a 75 015-byte message**, already larger than the 65 536-byte receive buffer, and answered a 2 085-byte
input with 58 such messages, the largest 293 720 B. **Cartesia never exceeds 8 681 B**, across 559
messages on the same long input. One vendor fragments routinely, the other never does, and neither
was inferable from the other. Worth naming where it hid: this surface was on record as "~115 KB
across 4 frames, ~29 KB average" — the average was reported and the maximum was not, so a threshold
crossing sat inside a published measurement.

### Added — the fixture capture tool speaks WebSocket, and the first session corrected two fixtures

`scripts/capture-provider-recording.py` could only capture request/response surfaces, so every
WebSocket provider's fixtures were authored from vendor documentation. It now drives sessions too,
over a minimal RFC 6455 client written in-tree — the tool is stdlib-only by rule, and a fixture tool
behind a `pip install` is one that stops being run. The codec is separated from the socket so the
parts that fail silently are pure functions under unit test.

A session is not a request, and the plan shape says so: it names the frames it wants by a predicate
over the parsed message and writes one fixture per frame **actually observed**. A frame the service
did not send produces no file and reports that it did not — filling that gap from documentation is
the failure this protocol exists to prevent, and the first Cartesia STT session showed why:

- The service sends **`is_final: false`** on `flush_done`. The authored fixture asserted `true`, and
  that flag was the entire reason it existed — it was the shape a broken type filter would leak
  through as an empty final result. The authored frame is kept under its own name as an explicitly
  adversarial case (the vendor's docs declare the field, so a filter that trusts it must survive it)
  rather than deleted in favour of the benign recording.
- The `words[]` entries and `text` carry a **leading space** the authored frame did not. The field
  set and types matched the documentation exactly; the values did not.

Four frames — `transcript`, `flush_done`, `done`, `error` — are now `class: "recorded"`, and the
Cartesia STT fake answers the terminator with the recorded acknowledgement instead of closing bare.
The **interim** transcript stays authored: `ink-whisper` answered a 3.6-second utterance with a
single final transcript in both an unpaced and a real-time-paced session, which its sidecar now
records in place of a stale claim that no capture credential existed.

### Documented — LMNT HTTP: the version header is kept at `1.0`, and now for a measured reason

`LmntTtsOptions.ApiVersion` stays at `1.0` even though the vendor's docs show `1.2` on the same
header. Probed 2026-08-18 with every form field held at the shipped defaults and only the header
varied: `1.0`, `1.2`, the header **omitted entirely**, `9.9` and `banana` all returned `200
application/vnd.lmnt.audio-int16` with a headerless PCM payload. The header **admits no control that
can fail**, so a bump would be an unmeasured change dressed as a fix. Not claimed: that the header is
ignored — three dimensions on one route's success path were compared, nothing more.

### Changed — BREAKING: a provider failure now reaches the caller instead of an empty stream

Eight WebSocket speech clients — Cartesia TTS, ElevenLabs TTS, LMNT TTS (WebSocket), Deepgram TTS,
and Deepgram, Speechmatics, AssemblyAI and Cartesia STT — ended a failed session by completing
normally with nothing in it. **This ships in a minor and never in a patch**: code that compiles
unchanged behaves differently, because a call that used to go quiet now throws. That is the point of
the change (`Sdk/ADR-0050`).

- **Three separate doors let a failure out silently, and every one of the eight had all three open.**
  (1) The frame allow-list: a receive loop keeping only the message types it wanted dropped the
  vendor's error frame into the same discard branch as lifecycle noise. (2) **The close code was read
  and thrown away** at all eight — a session the vendor ended `1002`, `1008` or `4001` was
  indistinguishable from one that finished. (3) `catch (WebSocketException) { break; }` turned a
  socket dying mid-stream into normal completion. A surface with a clean allow-list was still silent
  through the other two, which is why the audit widened from the five sites first found to eight.

- **Two new exception types, both rooted at `System.Exception`.** `SpeechProviderFailureException`
  means *the vendor reported a failure*, and carries a `Signal` — `ErrorFrame`, `CloseCode`,
  `Handshake` or `Transport` — plus the vendor's own code and text where the wire supplied them.
  `SpeechProviderEmptyResultException` means *the session ended clean and empty*. Both derive from
  `SpeechProviderException`, which exposes `Provider`. The two types are **evidence about what
  happened, not a retry policy**: nothing in this SDK decides for a caller which of them is worth
  retrying.

- **Cancellation is never a failure.** A caller cancelling its own token, or a barge-in cancelling
  synthesis, ends the stream as it always did. Neither type is raised.

- **Recognition and synthesis are deliberately asymmetric on "empty".** A synthesis that yields no
  audio has failed. A *recognition* that yields no transcript has not — turn detection flushes on any
  trigger, so noise with no speech is a session that correctly produced nothing. The STT rule
  therefore fires only when the vendor sent **no message of any kind**, not when it sent lifecycle
  messages and no words. Each STT surface carries both tests, so the distinction cannot rot.

- **New counter, additive: `tts.syntheses.silent`** on the existing `Verbara.Sdk.VoiceAi.Tts` meter,
  tagged `voiceai.provider`. It counts a synthesis that completed with zero audio chunks, was not
  cancelled and raised nothing — which the eight clients above can no longer do, so what it actually
  reports is the residual they cannot reach: an HTTP-backed synthesizer, or any third-party subclass
  of the public `SpeechSynthesizer` base, returning silence in silence. **`tts.syntheses.failed`
  changes meaning** for anyone already listening: it now absorbs provider failures that used to be
  counted as completed syntheses. That is a correction, not a regression — those sessions had failed.

- **Two branches are closed without a measured frame behind them, and say so in the code.** Deepgram
  validates a credential with `HTTP 401` at the WebSocket upgrade on both its surfaces, so no live
  session has ever produced an in-band failure frame there; those two error-frame branches are written
  from the vendor's published schema and are labelled as such rather than left looking like captures.
  Every other frame and close code under test is one a live probe recorded.

- **Unchanged on purpose: LMNT's HTTP transport still surfaces a non-2xx status as
  `HttpRequestException`.** No measured defect stands behind retyping it, and doing so would be a
  second behavioural break riding along with this one.

- **Two test fakes were rebuilt to make the socket-death case testable at all.** `HttpListener` plus
  `ws.Abort()` hangs on Linux — measured here as a single ElevenLabs test taking **9 m 49 s** against
  753 ms for an already-migrated class — so the ElevenLabs TTS and Deepgram STT fakes moved onto the
  shared `TcpListener`-based test server. The ElevenLabs suite now runs in 673 ms. Deepgram STT had no
  abort test before this: not one asserting the wrong thing, none at all, because its fake could not
  abort without hanging.

### Fixed — BREAKING: Speechmatics STT put a space in front of every full stop

`SpeechmaticsSpeechRecognizer` rebuilt each segment by joining `results[*].alternatives[0].content`
with a single space, unconditionally. Speechmatics publishes three signals that say how its tokens go
together, and the client read none of them: `language_pack_info.word_delimiter` on
`RecognitionStarted`, each result's `attaches_to`, and `metadata.transcript` — the vendor's own
assembled segment. Measured live on 2026-08-18, an utterance the service transcribed as
`"…this morning, and it"` reached the caller as `"…this morning , and it"`, and the Spanish fixture in
this repo assembles to `"… mañana ."` where the vendor's own text reads `"… mañana."`.

**BREAKING** in the plain sense: `SpeechRecognitionResult.Transcript` now carries different characters
for the same session. Anything matching on transcript text — keyword spotting, intent routing, test
assertions — should be re-checked.

- **The vendor's `metadata.transcript` is now the transcript**, trimmed. The trim removes inter-segment
  glue and nothing else: the service pads finals (`"The "`, `"team reviewed "`, `"…looks good. "`) so
  they concatenate without a separator, and a per-result value carrying a trailing space would make
  this the only provider in the SDK that does.

- **Local assembly survives as the fallback for a message carrying no `metadata.transcript`**, and it
  is fixed there too: it joins with the delimiter the language pack declared and suppresses it for a
  result marked `attaches_to: "previous"`. The rule is *use what the vendor declared*, never
  *special-case punctuation* — a pack declaring an empty `word_delimiter` assembles with no separators
  at all, which a punctuation special case would get wrong.

- **Confidence still comes from `alternatives[0].confidence`**, averaged, even though the text no
  longer comes from that walk. The two used to be produced by one loop, and a test pins that
  separating them did not quietly change what the published number means.

- **The authority rule is pinned by a constructed divergence, and the honest reason is recorded.**
  Across eleven live transcript messages the vendor's trimmed text and the corrected local assembly
  agreed character for character — so at first *nothing failed* when the vendor's text was ignored
  altogether. That silent pass is the shape this work exists to remove, so a frame whose
  `metadata.transcript` its own tokens cannot produce now stands behind the rule. No measured frame
  contains such a divergence, and the test says so rather than implying the vendor rewrites segments.

- **Four new source-generated DTOs**, all `internal`: the `RecognitionStarted` message and its
  `language_pack_info`, the transcript `metadata`, plus `type` and `attaches_to` on a result. No
  reflection, registered in `VoiceAiSttJsonContext`.

### Fixed — BREAKING: Speechmatics TTS was the sixth synthesizer, and it kept neither half of the empty-result contract

`SpeechSynthesizer.SynthesizeAsync` declares two promises in XML docs that ship to consumers of this
package: a session that ends cleanly having produced no audio raises `SpeechProviderEmptyResultException`,
and `text` that is empty or whitespace yields nothing *without asking any provider for anything*. Five
synthesizers kept both. `SpeechmaticsSpeechSynthesizer` kept neither — its read loop was
`if (read == 0) yield break;` with no accounting, and the file contained no whitespace guard at all. Its
closest analogue is LMNT's own HTTP loop, which does both, so this was never a transport limitation; the
ADR-0050 sweep closed eight WebSocket surfaces and this HTTP-only one was never in that scope. Same
breakage class as the entry above: a call that used to go quiet can now throw.

- **The whitespace half fixes a defect the live route reproduces.** Probed on 2026-08-18,
  `POST /generate/{voice}` answers an empty or whitespace `text` with `200 audio/wav` and **7 724 bytes**
  — and those bytes are not silence: 3 817 of the 3 840 samples are non-zero, 0.24 s of audible audio.
  A caller the contract promised silence was therefore billed for a request and handed speech. The guard
  stops at "empty or whitespace" and deliberately does not widen to punctuation-only text, which the same
  probe showed returns the same body: the contract's words are what they are, and "text a human would not
  read aloud" is a judgement no measurement supports.

- **The empty-result half closes a published-contract gap, not a reproducible vendor failure, and the
  code says so.** The same probe never saw an empty body — the smallest response was a 44-byte RIFF header
  plus 7 680 bytes of data. The guard counts **bytes, not samples**: a header-only response carrying zero
  samples would still pass it, because catching that means parsing the container, which this provider
  deliberately does not do, and nothing measured says the vendor emits one.

- **Both guards are negative-controlled.** Removing them fails exactly the two new tests and nothing else
  — 2 red, 9 green — so neither is passing on an assertion some other test already made.

### Fixed — BREAKING: AssemblyAI realtime STT rejected every session a telephony caller could start

`AssemblyAiSpeechRecognizer` sent **one WebSocket message per frame the caller yielded**. AssemblyAI
enforces a message-duration window and answers anything outside it with
`{"type":"Error","error_code":3007,"error":"Input Duration Error: Input Duration Violation: 20.0 ms.
Expected between 50 and 1000 ms"}`, then closes the session. An Asterisk AudioSocket source yields
20 ms frames, so every such session died — and died silently, because the receive loop keeps only
transcript messages and drops the error frame on the floor. Measured end-to-end through the shipped
client on 2026-08-17: 3.2 seconds of speech in, an empty transcript out, **no exception**.

- **The client now coalesces caller frames into the vendor's stated 50–1000 ms window**, emitting as
  soon as the floor is reached so the added latency is bounded by one message. It **splits at the
  ceiling** as well: a single 2000 ms message draws the same `3007`, so both ends are enforced, and the
  ceiling is reachable from one caller frame rather than only from accumulation.

- **BREAKING for anyone who set `AssemblyAiOptions.SampleRate`: the caller's `AudioFormat` now wins.**
  The option is read only when the format carries no rate, matching what `SpeechmaticsSpeechRecognizer`
  already did and what Deepgram and Cartesia do outright. This client was the only one of the four that
  ignored the format it was handed, and it matters beyond consistency: the service computes each
  message's duration from the rate the client **declared**. The same 800-byte messages of the same
  8 kHz audio transcribe 10/10 declared as `8000` and die `3007 Input Duration Violation: 25.0 ms`
  declared as `16000`. The declared rate and the coalescing thresholds now come from one value, so that
  divergence is not expressible rather than merely fixed.

- **`AssemblyAiOptions.SampleRate`'s summary said the service "expects 16000"** — stronger than the
  evidence. A session declaring `8000` over 8 kHz audio recovered all ten digits of a ten-digit
  utterance. The summary now says what was measured, and marks the option as the fallback it is.

- **The trailing remainder is padded with silence, and sending it as-is was measured working first.**
  A lone sub-floor message at the end of a stream is tolerated, three runs of three. It is rejected
  anyway: three consecutive sub-floor messages drew `3007` with zero finals, so the tolerance is real,
  thin and nowhere stated, and when it breaks it costs the whole transcript rather than the tail.
  Padding keeps every message inside the window the vendor *states*; zeros are silence in signed 16-bit
  PCM, so it cannot invent a word where dropping the remainder could clip one.

- **Verified through the shipped client with the before arm in the same session.** Fed 20 ms frames of
  8 kHz audio with `SampleRate` left at its `16000` default on purpose, the remediated client returns
  **10/10** digits in one final; the pre-fix client through the same harness minutes later returns
  **0/10** with zero finals and zero partials.

- **The suite now asserts on the bytes the client sends.** The fake discarded `result.Count` on its
  binary branch and kept only a frame counter, and no test in this repo asserted on the size of audio
  sent to any provider — a fake that cannot fail a client sending 20 ms messages is what let this ship.
  It now records every complete binary message's length, accumulating until `EndOfMessage` so a
  fragmented message is not read as several short ones. Reverting the declared rate fails exactly one
  test and nothing else; removing the coalescing fails four while that rate assertion still passes; and
  sending the tail short fails three of those four.
### Fixed — Tests: six provider fakes never saw a credential, so no test could catch an auth defect

Every WebSocket provider client carried a second, test-only constructor taking a `fakeServerPort`, and
it did more than redirect the origin: behind `if (_fakeServerPort is null)` it also **suppressed the
auth header** and rebuilt the **route and query**. The production expression was therefore executed by
production alone and by no test at all — which is the structural reason a credential defect could ship
past a green suite in this layer.

- **The blindness was measured before it was removed.** With every auth header in the six clients
  renamed to a header no vendor reads, the two provider suites returned **187 passed, 0 failed**.
  Renaming `Authorization` was invisible. After the change the same mutation fails **six tests, one per
  client** — that delta is the evidence, not the green suite.

- **The fix is this repo's own precedent, not a new invention.** `SpeechmaticsSpeechRecognizer` already
  had no test seam: its tests reach a fake by setting `BaseUri`, the same knob an operator uses for a
  regional endpoint. All six clients now have that shape, the `fakeServerPort` overloads are gone, and
  the credential headers are set unconditionally — so every test executes the line production executes,
  header name, scheme and value included.

- **Two query copies had already drifted, silently.** Deepgram STT's under-test URI omitted `model` and
  `language` entirely, so the suite was watching a request production never sends; ElevenLabs put a
  hard-coded `test-voice` in the route where production puts `VoiceId`. Each client now builds its URI
  in one expression, and both parameters are asserted from non-default values.

- **`ElevenLabsOptions` and STT `DeepgramOptions` gained `BaseUri`**, validated `^wss?://` like the
  other providers'. Required for the route to flow through shipped code, and an operator gap in its own
  right: neither client could be pointed at a regional or self-hosted endpoint.

- **What is deliberately still unasserted:** each vendor's *rejection* shape for a bad key. Speechmatics
  answers 101 then `4001 not_authorised`; the other five have not been observed, and inventing five
  guesses would be worse than asserting none.

Unit lane after the change: **3 094 tests** across 30 projects, 0 failures, 0 warnings.

### Fixed — Tests: a state transition awaited on a clock, and two suites competing for one port

The sweep behind the two-fakes entry below continued into the rest of the class. Two more defects, both
confirmed by forcing the interleaving, plus a correction to what that sweep concluded about a third fake.

- **A test waited 100 ms for the state it is named after.**
  `WebSocketAudioSessionTests.ReadPump_ShouldTransitionToDisconnected_WhenCloseFrameReceived` slept and
  then asserted; at 0 ms it fails. It now waits on `StateChanges`, the observable it was already
  subscribed to — the same file had been waiting that way elsewhere, so this was an inconsistency inside
  one file. Checked in the other direction too: with the close frame removed the wait now throws a
  `TimeoutException` in 5 s instead of asserting on an empty list. Two sibling barriers were controlled,
  passed at 0, and left alone.

- **Two test assemblies competed for TCP 4573, and only one of them said so.**
  `FastAgiIntegrationTests` must use that port — the Asterisk dialplan dials back to it. The other
  holder was invisible: `AddVerbara` registers the AGI hosted service unconditionally, so any started
  host binds `AgiPort`, and two `GracefulShutdownTests` tests that never speak AGI left it at its 4573
  default. No file in the test tree contains the string. Both now ask for an ephemeral port; a
  hard-coded 14573 elsewhere in the same class, sitting under a comment that called it ephemeral, went
  with them.

- **The overlap is measured, and the CI comment that denies it is wrong.** In the failing run
  `Verbara.Sdk.IntegrationTests` and `Verbara.Sdk.FunctionalTests` overlapped for 36 s;
  `RunConfiguration.MaxCpuCount=1` does not serialise the projects the way `ci.yml` claims, and four
  other assemblies interleave in the same log. Two mechanisms were refuted before the right one was
  accepted — neither a socket in `TIME_WAIT` nor an accepted leg still open blocks the re-bind; only two
  live listeners conflict. Verified as a property, not a green test: polling `ss` while those tests run
  shows 4573 listening on unfixed `main` and never with the fix.

- **A per-timer control does not clear a fake.** `RealtimeFakeServer`'s three timers each pass 59/59
  alone; zeroed together the suite fails — 3 tests in one run, 1 in the next, which is what a race looks
  like. The load-bearing one is the pre-close wait, and what holds the suite up is the sum of the slack,
  not any single delay. Left to ADR-0045 §3.2, which already owns replacing it: the causal close
  condition is "the client has sent everything it will", which the fake cannot derive.

- **The two fakes' replacement ceilings no longer carry an allowance.** Both were unmarked `Task.Delay`
  calls, so the sync-fence baseline still grandfathered those files at 1 — the barriers were gone but
  the room to add new ones was not. They now carry `// fence-allow: GUARD-TIMEOUT` and both entries are
  0. Unit lane after the change: 3 086 tests / 30 assemblies, 0 warnings.

### Fixed — Tests: two fakes answered on a timer, and one of them ejected a PR from the merge queue

`CartesiaFakeServer` and `ElevenLabsFakeServer` replied after a fixed `Task.Delay(30)` instead of
waiting for the client's request. Nothing ordered the receive loop against the answer path, so on a
loaded runner the fake sent its audio, its terminator and its close before the loop had recorded what
the client sent — the client's stream completed, and an assertion on the request read a prefix of it.

- **The cost is measured, not hypothetical.** CI failed
  `CartesiaSpeechSynthesizerTests.SynthesizeAsync_ShouldSendADistinctContextId_PerRequest` on the
  merge-queue ref and the PR was ejected from the queue. The same commit had passed the same test on
  the PR ref minutes earlier: runner load was the only variable.

- **Both fakes now wait on the protocol.** Cartesia waits for the request, since its client opens one
  `ClientWebSocket` per `SynthesizeAsync` and one request per session is the whole signal. ElevenLabs
  waits for the empty-`text` end-of-input, because that client sends three messages and the assertions
  are on the ones after the first. Each keeps a receive-loop-ended arm so a client that sends nothing
  is still answered, and a generous ceiling whose only job is to keep a fake from hanging a suite.

- **Confirmed by forcing the interleaving both ways.** Setting the delay to 0 fails 10/10 on Cartesia
  and 5/5 on ElevenLabs; with the waits in place the delay is gone entirely and the TTS suite is green
  20/20 idle and 15/15 with twice as many spinners as cores, unit lane 3 081 tests / 30 assemblies.

- **The same control refused a third fake — per timer.** `RealtimeFakeServer`'s equivalent timer
  passes 5/5 at delay 0, so it was left untouched. That verdict is narrower than it first read: the
  fake has three timers and zeroing all of them together does fail. See the continuation entry above.

- **Why an earlier sweep for this exact class missed them, and it is two different reasons.** The
  Cartesia refutation was correct when it was made and expired a week later, when the first test to
  issue two requests against one fake instance was added. The ElevenLabs one was simply wrong: its
  observing test predates the sweep by three months, with the same assertion it has today. A
  refutation resting on "no test observes it today" has a shelf life, and nothing re-runs it.

### Fixed — BREAKING: Cartesia realtime STT could not open a session at all

`CartesiaSpeechRecognizer` connected to `wss://api.cartesia.ai/stt/websocket` with **no query string**
and sent its configuration as an opening JSON frame. Both halves were wrong. The service reads session
parameters from the query and closes `1008 Missing sample_rate` without one — twelve runs on
2026-08-16, twelve rejections — and it has no opening message at all, answering JSON on that socket
with `Invalid client message: Unrecognized text message "{…}". Expected one of: "finalize", "done",
"close"`. The rejection is in band, behind a successful `101`, which is why a probe that stopped at the
handshake recorded this surface as healthy while no session had ever opened.

- **`model`, `language`, `encoding` and `sample_rate` now travel in the query string**, where this
  service reads them. `sample_rate` comes from the `AudioFormat` passed to `StreamAsync` rather than
  from options, because it describes the audio actually being sent.

- **`CartesiaSttInitMessage` is deleted, not left unsent** — the DTO and its `[JsonSerializable]`
  registration are both gone. A type that only ever produced a message the vendor rejects is not
  dead weight to keep for symmetry with the other clients.

- **Measured through the shipped client with a control in the same run.** The URI as previously
  shipped was rejected `1008` seconds before the fixed client recovered **10/10** spoken digits in one
  final transcript, same key, same host — so the difference is the query string and cannot be the
  account or the day. Repeated five consecutive times at the shipped 5-second connect default: 10/10
  each time.

- **The test asserted the wrong channel, which is how this survived a green suite.** The fake checked
  the *body* of an opening frame the vendor never reads; it now records the upgrade's request-target
  and asserts the four parameters there, plus that no configuration frame is sent at all. Both new
  assertions were verified by reverting each half of the fix in turn — each failure lands on exactly
  one test.

### Fixed — two of the four streaming STT clients returned no final transcript at all

Every streaming STT client ended its input the same way: stream the audio, then `CloseOutputAsync`.
The comment above one of them stated the belief the other three shared — *"signal end-of-audio
(half-close) so the server flushes any pending transcript"*. Nobody had measured it. Measured on all
four surfaces on 2026-08-16, against one utterance of ten spoken digits replayed byte-identically
into every arm, it is false on three and actively destructive on two: **Speechmatics and AssemblyAI
emit partials all session and then end with zero finals.** A caller consuming only finals — the normal
way to consume this API — got nothing from either provider.

- **All four clients now send the vendor's in-band terminator as a text frame and leave the output
  side open**, letting the vendor end the session: `{"type":"CloseStream"}` (Deepgram),
  `{"message":"EndOfStream","last_seq_no":N}` (Speechmatics — the send loop counts audio chunks
  because the terminator has to name the last one), `{"type":"Terminate"}` (AssemblyAI), and the bare
  word `done` (Cartesia, which answers any JSON on that socket with
  `Expected one of: "finalize", "done", "close"` — that rejection is how the accepted commands were
  established, not a documentation page).

- **The half-close is removed, not supplemented, and that is a measured distinction.** The obvious
  remedy — keep the half-close, add the terminator — was run as its own arm and is exactly as bad as
  the half-close alone on both broken surfaces. Adding the terminator without removing the close
  would have looked like a fix and shipped the defect.

- **Deepgram is remediated too, although it was measured unaffected** (10/10 digits with the
  half-close, without it, and with both). Leaving one site different for no behavioural reason costs
  the next reader a re-derivation before they dare touch it. The arm that makes that a result rather
  than an untested assumption is the known-wrong control: a torn-down transport scored 8/10 there, so
  the instrument does detect a lost tail.

- **Verified against the shipped clients, not a probe reproducing them.** The remediated
  `SpeechmaticsSpeechRecognizer` and `AssemblyAiSpeechRecognizer` each recovered **10/10** digits with
  one final; the half-close restored in the same source files, run through the same harness minutes
  later, returned **0/10** and zero finals on both. Running only the fixed build would have measured
  the day rather than the change.

- **Cartesia's `CloseOutputAsync` needed a timeout, because it can hang on a socket the peer has
  abandoned.** That timeout is gone with the call it guarded — a text frame on a dead socket fails
  rather than blocks.

- **The receive loops were left alone on purpose.** All four already read while the socket is `Open`
  *or* `CloseSent`, so they were never why a final arrived too late. One unchanged line changed
  meaning instead: the close frame that ends the loop is now the vendor deciding the session is over,
  not the vendor answering a close we sent before it had finished transcribing.

- **The first version of the tests for this was blind, and the fix to that shipped with it.** Each
  fake stopped reading at the terminator — so a client that half-closed immediately behind it looked
  clean, and the new assertions passed against exactly the defect they exist to catch. The fakes now
  keep reading (`or CloseSent`), and `WebSocketTestServer.SessionCompleted` gives the tests a
  deterministic join point instead of a race: `StreamAsync` returns as soon as the server closes,
  which can be before the server has read what the client sent just before that. Re-verified by
  injecting both destructive arms into all four clients — eight arms, eight detections.

Named so it is not mistaken for done: **Cartesia's fix was asserted by its fake and unmeasured on the
wire**, because that client could not open a session at all — it connected with no query string and the
vendor closed `1008 Missing sample_rate`. Its live verification was deferred to that fix. **That caveat
is now retired**: the query string is fixed (entry above) and the same shipped client returns 10/10 on
the wire, so all four surfaces in this entry are measured rather than three. The way it failed is still
its own finding: zero results, dead in half a second, and no error reaching the caller
(`Sdk/ADR-0049` D1, observed end-to-end through a shipped client for the first time). Also unchanged:
AssemblyAI still sends one message per caller frame and so still fails any caller feeding frames
shorter than the vendor's 50 ms floor.

And the trade this makes, stated rather than left to be found: no client here sends a close frame any
more, so a session now ends only when the **vendor** closes it. The unbounded wait is not new — the old
code also sat in `ReceiveAsync` waiting on a peer that might never answer — but its backing is weaker,
because RFC 6455 obliges a peer to echo a close frame and nothing obliges a vendor to end a session.
**All four are now measured ending it**, Cartesia included once its query string was fixed: it answers
the terminator with a `{"type":"done"}` frame and closes `1000` about 158 ms later, and through the
shipped client the session ends 172 ms after the last audio frame. A drain deadline is still
deliberately **not** shipped, but the reason has changed from a missing measurement to a stated one:
no surface in this package acknowledges a terminator and then holds the session open, so there is
nothing to calibrate a timeout against. Cartesia remains the one surface with a sibling command
(`finalize`) whose purpose is to flush *without* ending the session; the client does not send it, and
the first surface measured acknowledging-without-closing is what should trigger building the bound.

### Fixed — BREAKING: Speechmatics realtime STT could not open a session at all

The long-lived API key travelled as a `?jwt=` query parameter, which the service does not accept.
The rejection is **in-band** and that is what made it invisible: the upgrade succeeds with `101` and
the socket is then closed `4001 not_authorised`, so nothing about the handshake looked wrong, the
client surfaced no exception, and the caller received an `IAsyncEnumerable` that completed normally
and empty. The provider was unusable as shipped, with no containment — and its suite was green,
because `SpeechmaticsFakeServer` had no way to look at the credential.

- **`SpeechmaticsSpeechRecognizer` now authenticates with `Authorization: Bearer <ApiKey>`** on the
  upgrade request, and the credential is gone from the URL. Measured live 2026-08-15, three arms,
  same credential, same host, seconds apart: `?jwt=<API key>` (what shipped) → closed
  `4001 not_authorised`; `Authorization: Bearer <same key>` → accepted, reached
  `RecognitionStarted`; `?jwt=<temporary key minted at the vendor's management endpoint>` → also
  accepted. The third arm was measured and **not** taken — it adds a request before every session, a
  key lifetime to manage, and an HTTP dependency to a type that has none — but it is what **refutes**
  the competing explanation: the same credential opened a session through two channels, so the key
  was never missing a realtime entitlement. The defect was the scheme.

- **`SpeechmaticsOptions.ApiKey`'s XML doc shipped the broken scheme to consumers** — "Passed as the
  `jwt` query parameter". Corrected in the same commit, along with a note that this is a long-lived
  key and nothing here needs refreshing.

- **The test-only seam is gone, not just ungated.** `SpeechmaticsSpeechRecognizer` had an
  `internal` constructor taking a fake port and branched on it when building the session URI, so the
  URI expression that ships was executed by no test at all — every assertion about the session URL,
  "the credential is not in it" included, was made against a line that only ran under test. The
  branch and the constructor are deleted; the suite reaches its fake through `BaseUri`, the same
  option an operator sets to pick a region, and now drives the shipped expression. Gating anything
  behind a "is this a test?" check is precisely what leaves a fake unable to see what it exists to
  check, and the cheapest fix for that shape is usually to remove the check rather than widen it.

- **The shared WebSocket test substrate could not assert on a credential at all.**
  `WebSocketTestServer.ReadUpgradeRequestAsync` parsed the upgrade headers for `Sec-WebSocket-Key`
  and discarded the rest, so no fake built on it could tell an authenticated connection from an
  anonymous one. It now returns the full header set and `WebSocketTestSession` exposes it.

- **Confirmed rather than assumed:** the live `RecognitionStarted` top-level field set is exactly
  `{message, orchestrator_version, id, language_pack_info}`, with `word_delimiter` nested *inside*
  `language_pack_info` — which is what the committed fixture already held. The fixture was right and
  nothing in it changes; its provenance sidecar moves from documentation-derived to confirmed, for
  those names and that nesting and for nothing else. Also recorded, and **not** a defect: every
  session opens with an `Info` frame carrying sixteen fields against a DTO that declares two. The
  receive loop skips it by design; modelling it is `provider-dto-robustness-fences`' question.

Named so it is not mistaken for done: the swallowed `Error` frame on this same loop is untouched
(`Sdk/ADR-0049` D1 — it is what makes an in-band rejection silent), as are the three assembly signals
the client ignores (`word_delimiter`, `attaches_to`, `metadata.transcript`). The fixed client had not
itself been run live when this was written — the three arms were a probe reproducing what it now
sends, a reconstruction rather than the artifact. **That has since been closed** by the half-close
re-probe in the entry above: the shipped `SpeechmaticsSpeechRecognizer` reached a full transcript live
on 2026-08-16, which is not possible unless its `Authorization: Bearer` channel authenticated.

### Fixed — BREAKING: ElevenLabs and Cartesia TTS never returned a byte of audio

Two providers, five defects, and every one of them a total failure that a green test suite had been
certifying as correct. Both clients connected, sent a request, completed without error and handed
the caller an empty stream. Measured live 2026-08-16, each defect isolated as the only variable in
its own arm.

- **Neither client ever read the frame the audio arrives on.** ElevenLabs delivers base64 in
  `audio` on a JSON text frame; Cartesia delivers base64 in `data` on a `type="chunk"` text frame.
  Both receive loops yielded only `WebSocketMessageType.Binary` and skipped or barely parsed text.
  **Zero binary bytes arrive on either surface** — so this was not a client preferring the wrong
  branch, it was a client reading a branch that receives nothing. ElevenLabs now decodes through the
  new `ElevenLabsAudioOutput`; Cartesia through `CartesiaTtsServerMessage`, which replaces
  `CartesiaTtsControlMessage` (that type modelled `type` alone — enough to recognise the terminator,
  blind to the frames carrying the audio, so the client that stopped correctly had never started).
  Unmodelled siblings — the two alignment structures, `flush_id`, `step_time`, the echoed
  `context_id` — are tolerated rather than modelled, because nothing here consumes them.

- **Both clients half-closed the socket immediately after the request**, and either vendor reads
  that Close frame as "abandon the request". With the half-close as the only variable: ElevenLabs
  **0 B and close `1006`** against **86 193 B and close `1000`**; Cartesia **0 frames** against
  **7 chunks, 32 694 B, 1.022 s**. In both cases the request itself was already the end-of-input
  signal, so the half-close was a second, contradictory one. Third and second confirmed instances of
  the class LMNT opened — see the entry below.

- **Cartesia's request omitted `context_id`, which the endpoint requires.** It answers
  `{"type":"error","status_code":400,"done":true,"error":"context_id is invalid: …"}` and sends no
  audio. One fresh id per request; a constant would defeat the only thing the field does. A prior
  hypothesis that `"continue": null` caused the rejection was **refuted** by an A/B — both forms
  produced the identical error — so `CartesiaTtsRequest.Continue` is deliberately left as it was
  rather than changed on a guess.

- **Both loops now assemble until `EndOfMessage` before parsing, and without that the fix above
  would have introduced a new defect.** No receive loop in `Verbara.Sdk.VoiceAi.Tts` or
  `Verbara.Sdk.VoiceAi.Stt` read `result.EndOfMessage` at all. That was a harmless margin while
  audio arrived as binary frames the client sized (Deepgram: 1920 B against a 64 KiB buffer). It
  does not transfer to text frames the **vendor** sizes: ElevenLabs averaged ~29 KB of base64 per
  frame, Cartesia carried 32 694 B across seven, and one frame past the 65 536-byte buffer arrives
  fragmented — at which point a per-read parse hands JSON a truncated document. The failure is
  length-dependent, which is why no short probe and no fixture in either suite had ever reached it.

- **Both fakes were certifying the defects.** `CartesiaFakeServer` sent binary frames because that
  is what the client read; `ElevenLabsFakeServer`'s alignment flag existed to prove the client
  *skipped* the very message that carries the audio. Neither matched the endpoint, so a green suite
  proved only that client and fake agreed with each other. Both now answer the measured way by
  default, keep the binary path behind a `Transport` knob, gained a `TextFrameFragmentBytes` knob so
  fragmentation is reachable without a 64 KB fixture, and record the client's Close frame instead of
  tolerating it. New fixture `cartesia-tts/chunk-frame.json` holds the measured key set verbatim;
  no vendor value was stored, so it stays `synthetic`.

  Non-vacuity was checked by mutation, not by inspection: restoring either half-close fails a test,
  ignoring `EndOfMessage` fails a test, reverting either loop to binary-only fails five, and an
  empty `context_id` fails two.

Controls, both surfaces, same run: Cartesia — wrong path `HTTP 404`, invalid credential `HTTP 401`,
both at the handshake. ElevenLabs — wrong path `HTTP 403` (not the `404` every other surface
answers; a wrong-path control has to be read, not pattern-matched), invalid credential in-band, then
close `1008`.

**Not fixed here, and named so it is not mistaken for done:** on both providers a vendor error frame
still ends the stream silently, leaving the caller an empty result and no exception. That is
`Sdk/ADR-0049` D1, it changes observable behaviour, and it belongs to the D1 remedy rather than to a
frame-format fix.

**BREAKING:** callers of `ElevenLabsSpeechSynthesizer.SynthesizeAsync` and
`CartesiaSpeechSynthesizer.SynthesizeAsync` now receive audio. No API signature changed.

### Fixed — BREAKING: LMNT TTS has never worked either, on either transport

- **`LmntSpeechSynthesizer` no longer sends `"model": null`, which the WebSocket endpoint rejects
  outright.** `LmntTtsOptions.Model` defaults to `null` and the init message serialized it
  explicitly; the API validates that field against a literal set, refuses an explicit null, and
  closes `1002 protocol error` after sending **zero audio frames**. WebSocket is the default
  transport, so this was every LMNT caller at stock configuration, since the provider shipped.
  `LmntInitMessage.Model` now carries `[JsonIgnore(Condition = WhenWritingNull)]` and the field is
  absent unless configured.

  **This corrects an earlier, narrower reading.** The HTTP route defect below was scoped on the
  premise that "only callers who opt into HTTP are affected, because `Transport` defaults to
  `WebSocket`". Probing the WebSocket surface showed the default path was independently broken.
  Both transports failed, for unrelated reasons, for everyone.

- **`SendWsRequestAsync` no longer half-closes the socket after `eof`, which cost all the audio.**
  The client sent its four request frames and then called `CloseOutputAsync(NormalClosure)`. The
  endpoint reads that Close frame as "abandon the request": measured A/B on 2026-08-15 with the
  half-close as the only variable, it returns **0 bytes** and the receive loop ends
  `ConnectionClosedPrematurely`, while the identical sequence without it returns 30 688 B — 0.959 s
  of 16 kHz PCM — and the server closes `NormalClosure` on its own. `eof` is already the
  end-of-input signal; the half-close was a second, contradictory one.

  **This is a third independent blocker on the default transport, and it was nearly missed.** The
  `model: null` fix above was verified with a probe that reproduced the init message but not the
  client's close sequence — so it proved the message was acceptable, and nothing more. Fixing only
  those two would have shipped a WebSocket path that still produced silence. The rule that follows:
  a probe that reproduces the *message* is not a probe of the *client*.

- **The HTTP transport POSTs to `/v1/ai/speech/bytes`, not `/v1/ai/speech/generate`.** The shipped
  route answers `404 {"detail":"Not Found"}` — byte-identically to a path that does not exist,
  confirmed against a wrong-path control on the same host, with an invalid-credential control
  returning `403 {"error":"Invalid API key"}` (`Sdk/ADR-0048`, `Sdk/ADR-0049` D4). Probed live
  2026-08-15.

  The form-encoded body is **kept**. The vendor documents JSON, and this fix was planned to switch,
  but a form body posted to the corrected route returns `200` with a byte-identical payload — so the
  encoding was never part of the defect, and changing it would have been an unmeasured edit riding
  along with a measured one.

### Changed — BREAKING: `LmntTtsOptions.Format` now defaults to `pcm_s16le`

- **The default moves from `raw`, which does not mean raw PCM on every transport.** Measured
  2026-08-15: over WebSocket, `format=raw` is 16-bit PCM as assumed; over
  `POST /v1/ai/speech/bytes` the same value returns an **MP3 frame stream** (MPEG-2 Layer III,
  16 kHz, 96 kbps, mono) under a `Content-Type: application/vnd.lmnt.audio-fp32` header that
  describes neither. `SynthesizeHttpAsync` streams the body through unchanged, so HTTP callers were
  handed MP3 bytes labelled `Slin16`. `pcm_s16le` returns headerless int16 PCM on **both**
  transports — one value, correct everywhere, and no decoder added to the SDK.

  Callers who set `Format` explicitly are unaffected. Callers relying on the default get working
  PCM on HTTP and byte-equivalent audio on WebSocket. Also worth knowing before you reach for it:
  `format=ulaw` arrives wrapped in a RIFF/WAV container, not as bare G.711.

### Known — LMNT WebSocket discards the error frame that explains a failure

- **A failed LMNT WebSocket synthesis still yields an empty stream and no exception.**
  `ReceiveWsFramesAsync` terminates on `notification.Error == "error"`, comparing an error *message*
  against the literal string `"error"` — which no real message equals. Both live failures observed
  (`{"error":"model: Input should be …"}` and `{"error":"Invalid API key"}`) fall through, the
  socket closes, and the transport exception is swallowed. Not fixed here: making it throw is a
  behavioural change that belongs with the `Sdk/ADR-0049` D1 remedy rather than a route fix. The two
  fixes above remove the failures that were reaching it; they do not make the next one visible.
  **Now fixed in this same unreleased version** — see the typed-provider-failure entry at the top,
  which is that remedy. This entry stays because it records how the defect was found and why the fix
  waited for a decision.

### Known — the half-close is a class: three of three TTS sites measured, all total failures, all now fixed

- **The LMNT half-close above is a pattern, not a one-off.** `CloseOutputAsync` immediately after
  the request appears in `ElevenLabs` TTS, `Cartesia` TTS, and the Deepgram, Speechmatics, AssemblyAI
  and Cartesia speech recognizers. **Every TTS site measured so far returns zero bytes with it and
  audio without it** — LMNT (0 B → 30 688 B), Cartesia TTS (0 frames → 7 chunks, 32 694 B), and
  ElevenLabs (0 B, close `1006` → 86 193 B, close `1000`, measured 2026-08-16). Three of three, and
  all three are fixed — LMNT above, the other two in the entry at the top of this release.

  **This supersedes the previous entry's ElevenLabs note, which said it was "probed on 2026-08-15 and
  found working".** That probe never reproduced the client's close sequence, so it certified the
  request and not the client — the same gap that nearly let the LMNT defect ship. Re-probed with the
  close as the only variable, ElevenLabs fails exactly like the other two. The lesson is the entry
  itself: *"the one to watch"* was the right instinct and an insufficient one, because the reason it
  was worth watching was a known weakness in the evidence, and a known-weak measurement is not a
  measurement.

- **The four speech recognizers are still *not characterised*, and are a different experiment.** In
  all four, the bare `CloseOutputAsync` is the **only** end-of-input signal the client sends — there
  is no `eof` or terminator message beside it — so removing it does not reproduce the TTS A/B, it
  produces a hang. Deciding these needs a three-arm design, not the two-arm one that settled TTS.
  Nothing here should be read as a claim that they are broken.

### Fixed — the LMNT test fakes certified every one of these defects as correct behaviour

- **`LmntHttpFakeServer` now matches on method and path**, serving only `POST /v1/ai/speech/bytes`
  and answering the live `404 {"detail":"Not Found"}` otherwise, with an unmatched-request counter
  so a route assertion cannot pass on a stale body. It previously never inspected the path. A
  mutation test measured the cost: restoring the old route fails **five** HTTP tests, so the entire
  suite had been green against an endpoint that returns 404 — one test even named
  `ShouldPostToGenerateEndpoint` while asserting nothing but a header.

- **`LmntWsFakeServer`'s blind spot is now covered by tests rather than the fake.** It records the
  init message and then replies with audio regardless of what that message says, so the suite
  asserted the init was *sent*, never that it was *acceptable*. Two regression tests now pin the
  `model` field's absence when unset and its presence when set.

  It also answered the client's Close frame with a full audio stream, where the live endpoint
  answers with nothing. Reproducing that reaction faithfully would mean racing the fake's own send,
  so the fake records `ClientSentCloseFrame` and the test asserts on what the client *sent* instead
  — a check whose ordering is fixed by causality rather than timing. A mutation check confirms it:
  restoring `CloseOutputAsync` fails the new guard.

- **`scripts/capture-provider-recording.py` no longer reproduces the LMNT defect.** `lmnt_http_plan`
  hardcoded the same `404` route and the `raw` format, so a capture run would have recorded a 404
  envelope as though it were the surface — the defect one level up from the client.

  **And its own test suite had pinned both broken plans.** `scripts/tests/` was green against the
  `/generate` route, the `voice` body field and `format=raw`; LMNT's route was not asserted by any
  test at all, which is how it survived every run. The measured values are pinned now and the two
  missing route assertions exist.

### Fixed — Speechmatics TTS has never worked

- **`SpeechmaticsSpeechSynthesizer` now selects the voice by path segment, so the request succeeds.**
  The shipped client POSTed to `/generate` with the voice as a JSON body field. The API has no
  `/generate` route: it answers `404 Not Found`, identically to a route that does not exist —
  because that is what it is. Every synthesis this provider ever attempted failed, for every caller,
  since the surface shipped. Probed live 2026-08-16: `POST /generate/{voice}` returns
  `200 audio/wav` (33 836 B, valid `RIFF`/`WAVE`), with a wrong-path control still `404` and an
  invalid-credential control `401` on the same host (`Sdk/ADR-0048`, `Sdk/ADR-0049` D4).

  The `voice` field is **removed from the request body** rather than left alongside the path
  segment. Sending both returned identical output when the two agree, but which one wins when they
  disagree was not measured, and an unmeasured precedence is not a thing to depend on.

### Changed — BREAKING: `SpeechmaticsOptions.BaseUri` is now an origin

- **`BaseUri` no longer carries a path.** Its default moves from
  `https://preview.tts.speechmatics.com/generate` to `https://preview.tts.speechmatics.com`, and the
  synthesizer appends `/generate/{Voice}` itself. Callers who never set the property are unaffected
  and go from a guaranteed `404` to working audio.

  **Callers who do set it must drop the `/generate` suffix**; a value that still carries it now
  produces `/generate/generate/{voice}`. The property's signature is unchanged, so this is a
  behavioural break the compiler cannot catch — hence this entry. Alternatives rejected: appending
  the segment to whatever the caller supplies (leaves `BaseUri` meaning "the URL minus its last
  segment", a rule nothing in the type communicates), and introducing a replacement option with
  `[Obsolete]` on `BaseUri` (downstream repos run `TreatWarningsAsErrors`, so the warning breaks
  their builds).

### Fixed — the test fake certified the broken route

- **`SpeechmaticsFakeServer` now matches on method and path**, returning `404` for anything but
  `POST /generate/{voice}`. It previously never inspected `Request.Url` and answered any route, so
  three fully green tests certified a client whose every production request `404`ed. A fake more
  permissive than the vendor cannot fail on a wrong route — it can only bless one. Three regression
  tests now pin the path segment, the absence of the body field, and URI escaping of the voice.

- **`scripts/capture-provider-recording.py` no longer reproduces the defect.** The Speechmatics
  capture plan built the same `/generate` request with the voice in the body, so the instrument
  meant to establish what the vendor does could only ever have recorded the `404` — the defect one
  level up from the client.

### Added — the conformance method is committed code now, not a procedure

- **`scripts/probe-provider-conformance.py`** — the instrument that produced every finding above.
  Every one of them came from the same method: send what the shipped client sends, to the real
  endpoint, beside a control that is *known wrong*, and compare. Every one was also hidden the same
  way — by a green suite whose fake was written by the same author as the client, so one misreading
  of the vendor's contract passed on both sides.

  It enforces three rules structurally, and each is there because it was broken by hand first.
  **(1) Redaction is by field name, whatever the value's type.** The ad-hoc redactor used during the
  live runs tested the value's type first, so an array-valued identifier field walked straight past
  it and a raw identifier reached the operator's screen — the rule said "never echoed" and the code
  said otherwise. **(2) A probe cannot be constructed without both controls.** A wrong-path control
  proves it distinguishes routes; only an invalid-credential control proves it distinguishes
  credentials. A run carrying one is not a weaker measurement — it is silent about the question it
  did not ask. **(3) A handshake is not a measurement.** `101 Switching Protocols` proves the
  credential for a vendor that authenticates in the upgrade headers and proves nothing for one that
  authenticates in-band; Speechmatics STT answers `101` to a rejected key and closes `4001`
  afterwards. Had this programme stopped at the handshake, that provider would have been recorded as
  verified-good while being entirely unusable.

  The parts that can be wrong **without a network** are the parts that actually failed, so they are
  ordinary unit-tested code gated on every PR (`scripts/tests/`), with a `--self-check` liveness
  fence for the rest. All three rules were mutation-checked: breaking each one fails tests, rather
  than quietly producing a plausible report.

- **`docs/guides/provider-wire-conformance.md`** — the per-surface record: fourteen surfaces, each
  with route status, frame status, where the vendor validates the credential, the evidence class
  behind the claim, and **its own date**. A single header date would have asserted a live measurement
  for surfaces that never got one. It includes a named *Still not characterised* section, because a
  gap between rows reads as coverage, and it keeps `live + route control` and `live + both controls`
  as different rows rather than one row with a footnote.

### Security

- **`SSH.NET` pinned to `2026.0.0` to clear [GHSA-q939-rpr3-3284](https://github.com/advisories/GHSA-q939-rpr3-3284)**
  — HIGH, CVSS 7.1, arbitrary file write via server-controlled filenames in `ScpClient`'s recursive
  download (#167). **Advisory drift, not a change of ours**: it was published 2026-08-12, after this
  repo's last green run, and under `TreatWarningsAsErrors` NuGet audit's `NU1903` is a build error —
  so every restore failed across 11 projects here, with `Verbara.Sdk.Pro` and `Verbara.Platform`
  going red on the same advisory the same night. **Real exposure is nil**: `SSH.NET` arrives
  transitively via `Testcontainers` into 8 container-backed test projects and is loaded only for
  host-port forwarding — `ExposeHostPorts` / `SshdContainer` / `PortForward` appear nowhere in this
  repo, so the vulnerable path is never reached. **Upgrading `Testcontainers` does not fix it**:
  `4.13.0`, the latest, still depends on `SSH.NET 2025.1.0`, so the transitive pin is the only
  available remedy and `2026.0.0` is the first patched release.

### Changed — Dependencies

- **`CentralPackageTransitivePinningEnabled` enabled** to carry the pin above without adding a fake
  direct dependency to every affected project (#167). Two measured consequences:
  - **`Microsoft.Extensions.Hosting` aligned to `10.0.10`.** Enabling the flag raised `NU1109` across
    35 projects: `Microsoft.Extensions.Hosting 10.0.10` demands `>= 10.0.10`, and this pin was the
    **sole straggler** among 12 `Microsoft.Extensions.*` siblings already there. Aligning it is the
    fix — this is not a cascade in the ADR-0040 sense.
  - **28 lower duplicate resolutions collapse upward** into versions this file already declares
    (`OpenTelemetry` ×5 `1.15.3` → `1.17.0`; `Microsoft.CodeAnalysis.*`
    `3.3.4`/`3.11.0`/`4.8.0`/`4.14.0`/`5.3.0` → `5.6.0`; `Microsoft.Extensions.*`
    `6.0.0`/`8.0.x`/`10.0.0` → `10.0.10`; `BouncyCastle.Cryptography` `2.6.2` → `2.7.0`, which comes
    with `SSH.NET`). Every project's `project.assets.json` was diffed before and after: **309 → 281
    resolved pairs, and no package disappears from the graph** — every removal is a lower duplicate
    of a package still present at a higher version. The practical effect is that test and example
    projects stop silently running against older assemblies than the ones declared centrally.
  - Verified: `dotnet restore` exit 0 with **0** `NU1903` / `NU1109` / `NU1605`, `dotnet build -c
    Release` **0 warnings 0 errors**, `dotnet test` under the CI filter **3027 passed, 0 failed**.

### Changed — Tests & tooling

- **Speech-provider HTTP suites now run against a real loopback server, driven by recorded vendor
  responses** (ADR-0041, Accepted
  2026-08-09; Phase A in [#149](https://github.com/verbara/Verbara.Sdk/pull/149)). **No public API
  changes and no behaviour change on any production path** — this is test infrastructure. **All six
  HTTP surfaces have now migrated**: Azure TTS, OpenAI Whisper, Azure OpenAI Whisper, Google
  Speech-to-Text, and — once the route defects below were fixed under
  ADR-0048 —
  Speechmatics TTS and the LMNT HTTP fallback. The last two are worth reading about: they were blocked on defects in shipped
  code rather than on effort, which is why they landed last rather than being faked green.
  - **`WireMock.NET` replaces `MockHttpMessageHandler` on the HTTP side.** The old handler returned
    one canned response to *every* call, so a request sent to the wrong route or without the
    provider's credential passed silently. Matching is now strict (method + exact path + exhaustive
    query + auth header, `AllowPartialMapping = false`), so those requests 404 instead — a shape the
    suites can now assert, and do. The substrate lives in its own
    `Tests/Verbara.Sdk.TestInfrastructure.Http` project: referencing WireMock adds a
    `FrameworkReference` to `Microsoft.AspNetCore.App`, which stops ~30 `Microsoft.Extensions.*`
    assemblies reaching the output directory and makes coverlet **silently skip instrumentation**
    (measured 80.42% → 61.96% line coverage with every test still green, caught by the ratchet).
  - **Fixtures are recorded, not invented** (D4). Each migrated suite replays a real captured
    response committed with a provenance sidecar (provider, endpoint, capture date, source-audio
    origin, redaction applied, terms verdict), governed by a new
    [provider recording protocol](docs/guides/provider-recording-protocol.md) with a per-provider
    terms-of-service review, a redaction rule enforced by `scripts/check-recording-redaction.py`, a
    source-audio rule (synthetic or public-domain only, never an identifiable person's voice) and a
    256 KiB binary cap. The captures immediately earned their keep: OpenAI's transcription response
    carries a `usage` object the SDK does not model, while Azure OpenAI — running the same Whisper
    model — returns a bare `{"text": …}`. Both hand-authored fixtures had claimed the same shape.
  - **The Azure TTS suite exercises real codec bytes** for the first time, replacing a `new byte[320]`
    of zeros and putting a genuinely non-chunk-aligned payload through the frame-chunking path.
  - **WebSocket providers are deliberately not migrated** (D2). WireMock.NET matches HTTP/1.1
    requests and cannot hold a duplex session, so the eight WebSocket surfaces keep
    `WebSocketTestServer` and their protocol fakes; each suite now carries a one-line comment naming
    its transport so the omission reads as a decision. Which substrate a suite uses is documented in
    the new [provider test substrate guide](docs/guides/provider-test-substrate.md).
  - **One `internal`, test-only change under `src/`:** `AzureTtsSpeechSynthesizer` composed its URL
    from `Region` and therefore ignored `HttpClient.BaseAddress`, so it takes an `internal` optional
    origin parameter following the existing `SpeechmaticsSpeechSynthesizer` / `LmntSpeechSynthesizer`
    precedent (D12). It substitutes scheme/host/port only — the route stays in production code so the
    strict matcher asserts the path the provider really builds. Nothing becomes public API; the
    production constructor and its behaviour are unchanged.
  - **`scripts/capture-provider-recording.py`** (stdlib-only, **150 unit tests**) automates capture
    steps 4–8 of the protocol for **five of the six HTTP surfaces**, issuing the same request each
    SDK client issues so the fixture matches production traffic. Credentials are read from the
    environment and never written or echoed. It now covers both directions and three commit shapes:
    the vendor's JSON (Whisper ×2, Google), the vendor's audio bytes under a hard 256 KiB cap
    (Speechmatics TTS), and — where the terms do not clear committing the payload — a **response
    envelope** recording status, headers, media type, content length and observed chunk boundaries
    (LMNT). The envelope route keeps its promise structurally rather than by discipline: the reader
    is told not to retain the body, so the audio is counted and dropped one read at a time and no
    whole payload ever exists in memory for a later line to write out.
  - **The Google Speech-to-Text suite replays a real captured response**, and the capture paid for
    itself the same way the Whisper pair did: Google's body carries four fields the SDK's DTOs do
    not model (`results[].resultEndTime`, `results[].languageCode`, `totalBilledTime`, `requestId`),
    now asserted as present so shrinking the fixture back to the hand-authored shape fails the
    suite. `GoogleSpeechRecognizer` needed the same `internal` origin-only seam Azure TTS took (D12)
    — it built one absolute URL and so ignored `HttpClient.BaseAddress`. Nothing becomes public API.
  - **Two more shipped-code defects surfaced, both found by trying to capture and both confirmed
    against the live vendor. Neither is fixed here** — this change's contract is a test substrate,
    and a route fix is production behaviour.
    - **`LmntSpeechSynthesizer`'s HTTP path cannot reach LMNT.** It POSTs form-encoded to
      `/v1/ai/speech/generate`, which returns **404**. A controlled comparison with the same
      credential seconds apart got **200 `audio/mpeg`** from the documented `/v1/ai/speech/bytes`
      with a JSON body. Three deltas — path, body encoding, and response media type, since the
      client assumes raw PCM it can chunk while LMNT returns MP3. Contained in practice:
      `LmntTtsOptions.Transport` defaults to `WebSocket`, so only callers who opt into HTTP are
      affected, and the WebSocket path is untouched by this finding.
    - **`SpeechmaticsSpeechSynthesizer` cannot reach Speechmatics.** It POSTs to `/generate` with
      the voice as a JSON body field; the API selects the voice by **path segment**, so
      `/generate/{voice}` returns 200 `audio/wav` and `/generate` returns 404. Everything else the
      client sends — bearer auth, content type, sample rate — is already right. A plausible second
      hypothesis was checked and disproved rather than assumed: the shipped default voice
      `eleanor` is absent from the vendor's published four-voice list, but it returns 200, so the
      list is incomplete and the option default is fine.
  - **Both of those routes are now fixed (ADR-0048) and both suites have migrated — and two of the
    deltas reported above turned out not to exist.** Each correction came from a measurement, not a
    re-reading.
    - **LMNT's body encoding was never a delta.** A form-encoded body posted to the corrected
      `/v1/ai/speech/bytes` returns 200 with a payload byte-identical to the JSON one, so the form
      encoding is deliberately kept rather than swapped: changing it would have been an unmeasured
      change riding along with a measured fix. **And the response is not MP3** at the format this SDK
      ships. `audio/mpeg` is what the route returns at the *vendor's* default; `LmntTtsOptions.Format`
      defaults to `pcm_s16le`, which is headerless int16 on both transports and arrives declared as
      `application/vnd.lmnt.audio-int16`. The one real delta was the route.
    - **Speechmatics `/generate/{voice}` accepts the rest of the body as sent.** The capture posts
      `text`, `language` and `sample_rate` together and returns 200 `audio/wav`, which the earlier
      note had correctly declined to assume in either direction.
  - **The LMNT fixture is a pair, and only one half is the vendor's.** LMNT's terms do not clear
    committing generated audio, so the recorded artifact is the response **envelope** — status,
    header names, declared media type, content length and observed read boundaries — and the body
    served under it is a locally computed tone in the same codec. The envelope is load-bearing rather
    than decorative: every success-path stub takes its status and media type from the capture, and a
    fence requires the recorded length to equal the sum of the recorded read boundaries, so a
    hand-edited envelope fails the suite. What the pair cannot prove is anything about the content of
    LMNT's speech, and its provenance sidecar says so.
  - **One fidelity loss, recorded rather than papered over.** The retired `HttpListener` fakes read
    `Uri.AbsolutePath`, which keeps `%2F` escaped, so they could prove an escaped slash stayed inside
    a single path segment. This substrate cannot, and measuring the limit rather than assuming it
    made it larger than one reserved character: the request target is decoded **twice** before the
    matcher sees it, so the escaped `/generate/a%20b%2Fc`, the unescaped `/generate/a%20b/c` and the
    double-escaped `/generate/a%2520b%252Fc` all arrive as `/generate/a b/c` and all three match.
    Escaping is not observable here at any level. The affected test was renamed to what it can still
    prove — the voice's characters reach the route intact, so truncating or substituting them fails —
    and its remarks now carry the measurement; the segment-boundary property belongs with
    wire-conformance work against the live vendor, not with a fake taught to agree.
  - **The two retired `HttpListener` fakes are deleted**, which is what the migrations were for. The
    LMNT WebSocket fake shared a file with the HTTP one and is now in `LmntWsFakeServer.cs`, a name
    that says which transport it serves; its behaviour is unchanged.
  - Every `*_ShouldAbort_WhenCancelled` test carried over **verbatim** as the `test-determinism`
    tripwire for the swap, and re-verified under the 30× repeat-run protocol (0 failures).

- **All eight WebSocket provider fakes now send frames authored to each vendor's published protocol
  documentation, instead of hand-authored minimal JSON** (ADR-0041 D4). **Test-only — no shipped code
  changed.** The eight WebSocket surfaces stay on their in-process fakes, because WireMock.NET cannot
  hold a duplex session (D2); only their payloads change. Five of the eight vendors are `not-cleared`
  for committing captured output and no capture credential exists for any of the eight, so the
  fixtures take a second route the recording protocol now defines: **conform to the vendor's
  documented field set, nesting and frame ordering, with our own fictional values** — `class:
  "synthetic"`, a new `terms.verdict: "not-applicable"` (no vendor output is present, so the
  redistribution question does not arise), and a new required `source_schema` block naming the page,
  its revision marker and the date it was read. The boundary is explicit: conforming to a schema is
  not copying a vendor's example payloads, and none are in the tree. **All eight vendor pages publish
  no revision marker**, recorded as `"undated"` — which the guide now treats as a finding, since a
  silent breaking edit there is indistinguishable from no edit at all.
  - **Three shipped-code defects surfaced, none of them fixable inside a test-substrate change; each
    is recorded with the assertion that pins it.** This is what ADR-0041 D4 was adopted to do —
    `proposal.md` argued that a fixture written by the same person who wrote the parser cannot expose
    a shared misreading of a vendor's schema, and no amount of coverage substitutes, because every
    test passes against a fixture that shares the defect.
    - **`CartesiaSpeechSynthesizer` and `ElevenLabsSpeechSynthesizer` cannot receive audio from
      their vendors.** Both yield only `WebSocketMessageType.Binary` frames; both vendors deliver
      audio as base64 inside JSON text frames (ElevenLabs `AudioOutput.audio`, Cartesia
      `chunk.data`) and **neither documents a raw-binary mode at all** (read first-hand 2026-08-14).
      Cartesia additionally reaches its `done` terminator, so it completes successfully having
      produced zero audio.
    - **`SpeechmaticsSpeechRecognizer` space-joins transcript tokens unconditionally**
      (`SpeechmaticsSpeechRecognizer.cs:170`), ignoring the `word_delimiter` sent on
      `RecognitionStarted`, the per-result `attaches_to` marker, and the already-assembled segment
      the vendor publishes at `metadata.transcript`. A segment ending in punctuation comes out as
      `"… correctamente ."`.
  - **Fixture integrity is fenced, and the fences were mutation-tested rather than asserted.** Each
    suite gains a test asserting its fixture still carries the unmodelled field names and its exact
    byte length; shrinking a fixture back to the shape this work retires makes them fail. Binary TTS
    payloads are locally generated by `SyntheticPcm.Triangle`, integer-only because `Math.Sin` is not
    guaranteed bit-identical across platforms and the files are asserted byte-for-byte, with lengths
    deliberately not chunk-aligned so a partial final frame is always exercised. Every audio fixture
    is under 1.2% of the 256 KiB cap.

- **The STT cancellation frame generator is now one shared helper instead of four copies** (#144).
  **Test-only — no shipped code changed.** `EndlessFrames`, which keeps an STT stream open until a
  pre-cancelled token is observed at the iteration boundary, was duplicated verbatim across the four
  WebSocket recognizer suites (Deepgram, AssemblyAI, Cartesia, Speechmatics); it moves to
  `Tests/Verbara.Sdk.VoiceAi.Stt.Tests/Helpers/SttFrameGenerators.cs`, alongside the existing
  `MockHttpMessageHandler`, so the seven-provider cancellation contract asserted by
  `StreamAsync_ShouldAbort_WhenCancelled` rests on one non-duplicated generator. The `Task.Delay(10,
  ct)` pacer keeps its `fence-allow: LOOP-DRIVER` annotation at the single shared site — one
  annotated pacer instead of three copies plus one unannotated. **Discovered during apply:**
  Deepgram's copy was that unannotated one, grandfathered in `sync-fence-baseline.json` at count 1;
  deleting it takes that file's real unmarked-barrier count to **0**, so the entry is removed and the
  ratchet moves down, which is the only direction its own rule permits. Per-class `SingleFrame` /
  `ThreeFrames` are deliberately left as-is.

### Fixed — Tests

- **Fake-server seams dial the IPv4 loopback literal `127.0.0.1`, never `localhost`**
  (ADR-0044, #146). **Test-only —
  the eight touched `src/` lines are the fake-server URL branch of the recognizers and synthesizers,
  reached only when a test sets the fake port; no production endpoint or public API changes.** Two
  tests flaked under parallel load (`DeepgramSpeechSynthesizerTests.SynthesizeAsync_ShouldSendRequestToCorrectPath`,
  `LmntSpeechSynthesizerWsTests.SynthesizeAsync_ShouldSendTextMessage_WithCorrectText`) and **the
  recorded diagnosis was wrong** — both had been filed as fake-server synchronization races, an
  assertion reaching the capture state before the server wrote it. The real cause is an
  address-family ambiguity, established by direct experiment: `localhost` resolves to `::1` **first**,
  then `127.0.0.1`; `WebSocketTestServer` binds `TcpListener(IPAddress.Loopback, 0)` — IPv4 only, so
  it does **not** own `::1` on its port; an `HttpListener` with prefix `http://localhost:{port}/`
  therefore binds the **same port number** successfully while that listener holds it (different
  address family, no `EADDRINUSE`); and a client dialling `ws://localhost:{port}` resolves `::1`
  first, reaches the `HttpListener`, and gets HTTP **200** where the WebSocket handshake requires
  **101**. Reproduced under CPU saturation (32 spinners on 24 cores). The convention is **enforced,
  not remembered**: a `LoopbackSeamScanner` + `LoopbackSeamGuardTests` pair in
  `Verbara.Sdk.Governance.Tests` Roslyn-parses every `src/` and `Tests/` source file and fails the
  build on any reintroduced `localhost` fake-server seam — zero-tolerance like the reflection ban
  rather than ratcheted, since the repo carries none today. It ships with a liveness self-test (the
  scan must walk >700 files, defeating the found-zero-files false green) and detector unit tests
  pinning both the true positives and the immunity of the real product defaults that legitimately
  name `localhost` on a fixed port (ARI 8088, OTLP 4317, Toxiproxy 8474).
- **Three timing and thread-safety defects in the WebSocket provider fakes.** All test-only; no
  shipped code changed. They surfaced on this change's first CI run and predate it — the fakes were
  byte-identical to `main` — but they matter beyond the one red build, because 30 green local
  repeat-runs had not found them. The repeat-run protocol multiplies *runs*, not *machines*, and
  each of these races was decided by a fixed 30 ms server timer against client-side work: a fast dev
  box wins every round, a loaded CI runner does not.
  - **`LmntWsFakeServer` answered on a timer instead of on the client's request.** It slept 30 ms,
    sent audio, then called `CloseAsync` — which drains and discards peer frames to complete the
    close handshake, so a request frame could vanish between `text` and `eof`. The session now waits
    for the client's terminal `eof` frame (bounded at 2 s, so cancelled or aborted clients are still
    answered), which is also what the real LMNT server does.
  - **`HoldOpenUntilDisposed` did not hold the socket open.** It awaited the receive loop, and that
    loop ends the instant the client half-closes (`CloseOutputAsync` after EOF) — so the session tore
    down and completed the client's stream, the one thing a cancellation test must never observe. It
    now holds until the fake is disposed, and `SynthesizeAsync_ShouldAbort_WhenCancelled`, which had
    never set the flag despite documenting the strategy, sets it: the test had been passing on the
    30 ms delay outlasting its own 5 ms cancel poll.
  - **Five fakes handed tests the live `List<string>` their receive loop was still appending to** —
    a torn read of a collection under concurrent mutation. LMNT, ElevenLabs, Deepgram TTS, Cartesia
    TTS and Cartesia STT now expose an `IReadOnlyList<string>` snapshot taken under the same lock the
    writer holds.
  - **`DeepgramTtsFakeServer` carried the same timer defect and is fixed the same way.** Found by
    sweeping every fake for the pattern once LMNT was understood, rather than waiting for it to go
    red. It now answers on the client's `Flush` frame — the last request frame the synthesizer sends
    unconditionally (`Close` is guarded by `ws.State == Open`), and the one a real Deepgram server
    acts on. Its exposure was **wider** than LMNT's: the synthesizer never sends a WebSocket close
    frame, so the fake's `CloseAsync` stayed pending — and draining — for the rest of the session.
    Forcing the interleaving (delay → 0) failed `SynthesizeAsync_ShouldSendSpeakMessageWithText` and
    `SynthesizeAsync_ShouldComplete_WhenServerAbortsAfterSend`. Its orphaned `HangForever` flag, which
    had the hold-open defect too but no consumers, was corrected rather than left as a trap.

### Changed — CI

- **The patch-coverage mis-wiring trip now arms from the report, not from the line text** (verbatim
  replication of `Verbara.Sdk.Pro` PR #95; the script is byte-identical across the four ADR-0013
  repos). `check-patch-coverage.py`'s second liveness self-test asks *"diff-cover measured 0 lines —
  did this diff add something it was supposed to measure?"* and answered from a prefix heuristic that
  models only comment and TypeScript shapes. It therefore reads a `[LoggerMessage(…)]` attribute line
  and a `Message = "…"` string continuation as executable C#, and **neither is ever a Cobertura
  sequence point** — so a documentation/attribute-only PR failed as `mis-wired` while the report it
  accused was correct (measured on the Pro PR that exposed it: 85 added `src/**/*.cs` lines, 5 of
  them arming the trip, **0** instrumented). The trip now asks the report: for a file the report
  carries, an added line arms it only when that line's **number** is in the file's instrumented set.
  The two coordinate systems are one — the report is built from HEAD, and `@@ -a,b +c,d @@` seeds a
  HEAD-side counter that `+` lines advance and `-` lines do not. A file the report does **not** carry
  and that did not exist at the merge base keeps the text heuristic, so the failure this trip was
  built for — a path-normalization break that puts *every* file outside the report — still fires on
  the first added file. It is sharper in the other direction too: an lcov `DA:` on an `import` line
  now arms where the heuristic waved it through. Suite 7 → 10 cases in
  `scripts/tests/test_check_patch_coverage.py`; no version bump, no package delta — CI machinery
  only. Rationale, alternatives and the rule as a spec: Pro `openspec/specs/patch-coverage-liveness/`.

- **`publish.yml` now creates the GitHub Release object itself.** The workflow packed and pushed
  the packages to nuget.org on every `v*` tag but never created the Release, so tags accumulated
  published-but-release-less — `v2.3.0` shipped that way and was backfilled by hand on 2026-07-12
  after an `/xr:pending` fact-check (10 Release objects over 41 tags today). The new final step runs
  **after** the nuget push, so a Release never advertises packages that failed to publish; it is
  **idempotent** (an existing themed Release created by `/xr:release` §H is left untouched); it is
  gated on `github.ref_type == 'tag'` because this workflow also answers `workflow_dispatch`, where
  there is no version to release; its body is this repo's own `CHANGELOG.md` section for the version
  plus the list of packages actually packed; and it claims the `Latest` badge **only when the tag is
  the highest version**. Workflow `permissions` widened `contents: read` → `write` for this. Matches
  Verbara.Platform.Web `#246`, Verbara.Platform, and Sdk.Pro's in-workflow `gh release create`.

- **Docs/data-only CI fast-path (gate job, verbara-meta/ADR-0016 wave 2).** `ci.yml` and `codeql.yml` each gain a lightweight `gate` job that classifies the PR / `merge_group` diff against the event's own base (`scripts/ci/classify-docs-only.sh`; fail-closed allowlist `docs/**`, `openspec/**`, `CHANGELOG.md`, top-level `*.md`, `**/README.md`, **minus** the six Markdown files `Verbara.Sdk.DocSnippets.Tests` Roslyn-compiles, whose only guard is the `Unit Tests` job). Six plain-named heavy required contexts — `Unit Tests`, `Coverage Ratchet`, `AOT Trim Check`, `Pack Warnings Gate`, `Audit Test Asserts`, `Analyze (C#)` — take `needs: gate` and a fail-closed **job-level** `if:`, reporting a satisfying `skipped` on a docs-only diff. The matrix-suffixed `Functional Tests (Testcontainers) (23)` keeps its job (and matrix) always-run and takes the guard at **step** level, so the suffixed check-run still materializes and reports green (ADR-0039 addendum, PRs #104/#105). `OpenSpec Validate` and `Coverage Script Tests` stay always-run; **`Coverage Script Tests` was promoted to a required context** so a mis-widened allowlist is merge-blocking rather than advisory. `codeql.yml` gets a gate rather than a `paths-ignore` because it is `merge_group`-wired and emits a required context; its classify step does not run on `push`/`schedule`, so the default-branch and weekly security baselines are never path-skipped. `aot-validate.yml` (non-required `aot-check`, no queue trigger) takes the §2 `paths-ignore` instead. The classifier ships with 31 bash unit tests plus a 6-assertion drift guard asserting its DocSnippets carve-out stays a superset of `DocSnippetCompilationTests.cs`. Measured cadence: 16 of the last 70 merged PRs are docs-only; 14 of them take the fast path.

## [2.4.0] - 2026-07-26

### Changed — Dependency bumps

- Bumped **`NATS.Client.Core` from 2.8.2 to 3.0.0** ([#126](https://github.com/verbara/Verbara.Sdk/pull/126)) — a **major** upgrade of a runtime dependency of the published packages. Consumers that resolve `NATS.Client.Core` transitively should review the NATS.Net 3.x breaking changes before upgrading. Verbara's own NATS usage is unaffected by the upgrade.
- Aligned the OpenTelemetry package family to **1.17.0** ([#128](https://github.com/verbara/Verbara.Sdk/pull/128), [#131](https://github.com/verbara/Verbara.Sdk/pull/131)): `OpenTelemetry` (core) and `OpenTelemetry.Exporter.Console` were raised to 1.17.0, and the lagging `OpenTelemetry.Extensions.Hosting` + `OpenTelemetry.Exporter.OpenTelemetryProtocol` (1.16.0) were aligned to match. OTel .NET ships the family in lockstep, so this removes the intra-family version drift. `OpenTelemetry.Exporter.Prometheus.AspNetCore` stays on its own prerelease cadence (`1.15.2-beta.1`).
- Bumped the **`Microsoft.Extensions.*` package group** (11 packages, [#115](https://github.com/verbara/Verbara.Sdk/pull/115)).

## [2.3.2] - 2026-07-20

### Changed — TTS cancellation contract (behavioral clarification)

- TTS speech synthesizers (`Deepgram`, `ElevenLabs`, `Lmnt`) now observe the `CancellationToken` at `SynthesizeAsync` iterator entry (`ct.ThrowIfCancellationRequested()` before any provider request is issued). A pre-cancelled token now deterministically throws `OperationCanceledException` before the first WebSocket/HTTP call, instead of racing scheduling/mock latency. No behavior change for non-cancelled tokens. Mirrors the STT fence shipped in v2.3.0 and de-flakes the queue-blocking cancellation tests (`DeepgramSpeechSynthesizerTests`/`ElevenLabsSpeechSynthesizerTests.SynthesizeAsync_ShouldAbort_WhenCancelled`), which switch from wall-clock timer races to the deterministic pre-cancelled-token pattern; verified with the 30× repeat-run protocol (zero flakes). Lmnt's causal-trigger test was audited and left as-is. (ADR-0038, verbara-meta/ADR-0004 adopt-on-touch)

### Changed — CI

- **Coverage is collected once per validation run.** The `Unit Tests` job now runs with coverage collection and uploads the raw cobertura results as an artifact; the `Coverage Ratchet` job (`needs: unit-tests`) consumes that artifact — `reportgenerator` merge + `check-coverage-floor.py` — instead of re-building and re-running the whole unit suite (~11 min removed). The committed floor and manual-ratchet semantics are unchanged. (ADR-0038 D2, verbara-meta/ADR-0003) ([#101](https://github.com/verbara/Verbara.Sdk/pull/101))
- **Representative functional matrix on PRs, full matrix in the merge queue.** `functional-tests` now runs Asterisk `[23]` only on `pull_request` (fast feedback) and the full `[22, 23]` matrix on `merge_group`, so nothing lands on `main` without full-matrix validation. (ADR-0038 D3, verbara-meta/ADR-0003) ([#101](https://github.com/verbara/Verbara.Sdk/pull/101))
- **Dependabot CI-load reduction (ADR-0039).** The representative functional matrix is skipped on Dependabot PRs and dependabot version bumps are consolidated into groups ([#103](https://github.com/verbara/Verbara.Sdk/pull/103)); a step-level dependabot guard keeps the required (23) status context reporting on bot PRs ([#106](https://github.com/verbara/Verbara.Sdk/pull/106), ADR-0039 addendum).

## [2.3.1] - 2026-07-14

### Docs

- Purged post-rebrand `Asterisk*` residue from 13 living package/example READMEs (`AddAsterisk*` DI-call identifiers → `AddVerbara*`, plus the bare `AsteriskOptions`/`AsteriskServer`/`AsteriskServerPool` types in `Verbara.Sdk.Hosting/README.md`), and rewrote the fictional multi-server snippet in `Verbara.Sdk.Hosting/README.md` against the real `AddVerbaraMultiServer()` + `VerbaraServerPool.AddServerAsync()` API. Runtime data values preserved byte-for-byte: the `asterisk.sdk.calls…` NATS subjects and the `"Asterisk"` config-section key. (verbara-meta/ADR-0007)

### Fixed

- **LMNT TTS: `SynthesizeAsync` no longer throws when the server aborts mid-send.** The LMNT WebSocket path sent its four request frames (init/text/flush/EOF) unguarded, so a transport abort during send surfaced a `WebSocketException` (`Broken pipe`) that propagated out of the async enumerator and threw instead of completing gracefully — violating the documented contract (LMNT's 4-frame handshake had 4× the exposure of single-frame Cartesia/Deepgram). Request sends are now wrapped in the same `OperationCanceledException` + `WebSocketException` catch the receive loop and half-close already use; the receive loop owns teardown, so a mid-send abort ends the stream cleanly. Deterministic regression test added (`SynthesizeAsync_ShouldComplete_WhenServerAbortsMidSend`). ([#84](https://github.com/verbara/Verbara.Sdk/pull/84))

## [2.3.0] - 2026-07-05

### Changed

- **OpenTelemetry default `service.name` rebrand:** `VerbaraOpenTelemetryBuilder.ServiceName` now defaults to `"verbara-sdk"` instead of the pre-rebrand `"asterisk-sdk"`. Consumers who rely on the old default in dashboards, alerts, or exporter resource-matching rules should set `ServiceName = "asterisk-sdk"` explicitly via `AddVerbaraOpenTelemetry(o => o.ServiceName = "asterisk-sdk")` to keep the old value. ([#82](https://github.com/verbara/Verbara.Sdk/pull/82))

### Changed — STT cancellation contract (behavioral clarification)

- STT streaming recognizers (`Deepgram`, `Whisper`, `AzureWhisper`, `Google`, `Speechmatics`, `AssemblyAI`, `Cartesia`) now observe the `CancellationToken` at `StreamAsync` iterator entry (`ct.ThrowIfCancellationRequested()` before any provider request is issued). A pre-cancelled token now deterministically throws `OperationCanceledException` before the first WebSocket/HTTP call, instead of racing scheduling/mock latency. No behavior change for non-cancelled tokens. Fixes a CI flake in `DeepgramSpeechRecognizerTests.StreamAsync_ShouldAbort_WhenCancelled` (verbara-meta/ADR-0004 adopt-on-touch — deterministic-test-fences program). ([#77](https://github.com/verbara/Verbara.Sdk/pull/77))

### Fixed

- Repaired 13 dead relative doc links: a moved architecture-review doc, three ADRs (0013–0015) still pointing at pre-rebrand `src/Asterisk.Sdk.*` paths, and a false-positive markdown-link capture in `Verbara.Sdk.Config`'s README. ([#81](https://github.com/verbara/Verbara.Sdk/pull/81))

### Changed — CI / OpenSpec

- Added an OpenSpec strict-validate CI gate (`openspec validate --all --strict`). ([#76](https://github.com/verbara/Verbara.Sdk/pull/76))
- `openspec/config.yaml` gained public-content and release-bump authoring rules, later extended to cover cross-repo ADR citations in any doc. ([#79](https://github.com/verbara/Verbara.Sdk/pull/79), [#82](https://github.com/verbara/Verbara.Sdk/pull/82))

### Docs

- Fixed a stale package count and hardened OpenSpec authoring rules. ([#74](https://github.com/verbara/Verbara.Sdk/pull/74))
- Opened, then archived on merge, the `stt-cancellation-test-fence` OpenSpec change tracking the fix above. ([#75](https://github.com/verbara/Verbara.Sdk/pull/75), [#78](https://github.com/verbara/Verbara.Sdk/pull/78))
- Fixed stale API names (`AddAsterisk*` → `AddVerbara*`, `AsteriskTelemetry` → `VerbaraTelemetry`, `AsteriskSemanticConventions` → `VerbaraSemanticConventions`), package/meter counts (29 packages, 9 ActivitySources, 15 Meters), and dead links across READMEs and operations docs. ([#80](https://github.com/verbara/Verbara.Sdk/pull/80))

## [2.2.1] - 2026-05-23

**ADR-0022 Phase A.5 — `Verbara.Sdk.Cluster.Postgres`.** New Postgres-backed implementation of the cluster primitives shipped in v2.2.0 (`Verbara.Sdk.Cluster.Primitives`), built on `Verbara.Sdk.Data.Npgsql` (zero Dapper, AOT-clean).

### Added — Cluster package

- **`Verbara.Sdk.Cluster.Postgres`** (new) — Postgres-backed cluster primitives.
  - `PostgresDistributedLock` — advisory-lock-backed distributed lock implementing `IDistributedLock`. Full unit coverage; integration suite uses Testcontainers (`Category=Integration`).
  - `MigrationRunner` + embedded `V001__DistributedLockSchema.sql` for one-shot schema setup.
  - `AddPostgresClusterPrimitives(...)` DI helper.

### Changed — CI hardening

- **Merge queue activated** on `main` (SQUASH, ALLGREEN, batch ≤ 5, min wait 5 min).
- **Dependabot auto-merge** for analyzers + github-actions groups (non-major). Cooldown + grouped security updates configured.
- LFS pulled in CI so the ONNX turn-detection model arrives as the real binary, not a pointer.
- Fixed merge-queue recursion: dependabot auto-merge uses `AUTOMERGE_PAT` (not `GITHUB_TOKEN`) to clear GitHub's anti-recursion block on `merge_group` workflows; dropped `--squash` from the auto-merge step (queue owns the merge method).
- Removed redundant `push:[main]` CI run; `merge_group` triggers active.

### Changed — Dependency bumps

- `Microsoft.ML.OnnxRuntime` 1.22.0 → 1.26.0
- `NATS.Client.Core` 2.7.3 → 2.8.0
- `microsoft-extensions` group — 11 packages
- `Meziantou.Analyzer` 3.0.60 → 3.0.85
- `Microsoft.SourceLink.GitHub` 10.0.203 → 10.0.300
- `coverlet.collector` 10.0.0 → 10.0.1
- `dotnet-stryker` 4.14.1 → 4.14.2
- `dotnet-reportgenerator-globaltool` 5.5.9 → 5.5.10
- `github/codeql-action` 4 → 4.35.5
- `actions/dependency-review-action` 4 → 5
- `dependabot/fetch-metadata` 2 → 3

### Documentation

- ADR-0035 — canonical HEAD reference correction.

## [2.2.0] - 2026-05-20

**ADR-0022 Phase D — Dapper removed from the SDK.** Verbara.Sdk + every consumer ships Native-AOT-clean with zero Dapper code paths.

### Added — Data-access package

- **`Verbara.Sdk.Data.Npgsql`** (new) — reflection-free Postgres data-access facade.
  - `NpgsqlExecutor` (Dapper-parity surface: `ExecuteAsync`, `QueryAsync<T>`, `QuerySingleAsync`, `QueryFirstOrDefaultAsync`, `QuerySingleOrDefaultAsync`, `ExecuteScalarAsync<T>`).
  - Name-based `NpgsqlDataReader` getters, hand-written `static Map(NpgsqlDataReader)` row mapping.
  - No `DynamicMethod`, no `MakeGenericType` — clean Native AOT.

### Changed — Migrations

- `Verbara.Sdk.Sessions.Postgres` refactored to use `Verbara.Sdk.Data.Npgsql` (Dapper-free).
- `Dapper` + `Dapper.AOT` dropped from `Directory.Packages.props` — no remaining SDK consumer.
- Dead `Verbara.Sdk.Dapper.Stubs` canary project removed.

### Added — Build guards

- Permanent `BanDapperPackageReferences` MSBuild guard — any future reference to `Dapper`, `Dapper.AOT`, or `Verbara.Sdk.Dapper.Stubs` fails the build.

### Fixed — CI

- `NU1301` fixed: siblings reference `Verbara.Sdk.Data.Npgsql` via `ProjectReference` (matching every other Verbara.Sdk.* sibling), dropped the maintainer-only local NuGet feed from `nuget.config`. `dotnet pack` still emits the correct `Verbara.Sdk.Data.Npgsql 2.2.0` nuspec dependency.

### Documentation

- New `docs/research/` gitleaks audit baseline.
- README stack table aligned to canonical role wording.

## [2.1.2] - 2026-05-08

**SmartTurn polish + observability hardening.**

### Added

- `[OptionsValidator]` source generator on `SmartTurnDetectorOptions` — AOT-safe validation with `[Range]` on `TurnConfidenceThreshold` [0,1], `SilenceThresholdDb` [-100,0], `IntraOpThreads` [1,64]. `ValidateOnStart()` wired in DI.
- 8 dedicated `MelFilterBank` tests + 7 options-validation tests.

### Fixed

- Hann window aligned to the periodic formula (`2πi/N`) matching HuggingFace WhisperFeatureExtractor and librosa convention used during smart-turn-v3 model training. Improves mel spectrogram accuracy.

### Infrastructure

- ONNX model (8.3 MB) migrated to Git LFS.

## [2.1.1] - 2026-05-07

### Fixed

- Corrected `RepositoryUrl` and `PackageProjectUrl` in package metadata — was pointing to `verbara/verbara-sdk` (wrong) instead of `verbara/Verbara.Sdk`.

## [2.1.0] - 2026-05-07

**Smart Turn Detection — ML-based pluggable turn detector.**

### Added — VoiceAi package

- **`Verbara.Sdk.VoiceAi.TurnDetection`** (new) — ML-based turn detector using the [Pipecat smart-turn-v3.2](https://huggingface.co/pipecat-ai/smart-turn-v3) ONNX model.
  - Detects semantic end-of-turn boundaries, not just silence pauses (94.3% English accuracy, ~12 ms CPU inference).
  - Drop-in replacement for `SilenceTurnDetector` via `services.AddSmartTurnDetection(...)`.
  - Pipeline: PCM16 8 kHz → 16 kHz resampling → Whisper-compatible Mel spectrogram → ONNX inference.
  - Configurable: confidence threshold, silence trigger duration, execution provider (CPU/CUDA), max utterance duration.
  - `IsAotCompatible=false` (ONNX Runtime uses reflection) — the rest of the SDK remains fully AOT-compatible.

### Added — Package validation

- API compatibility validation enabled against v2.0.0 baseline for all 26 existing packages.
- Removed stale Asterisk-era `CompatibilitySuppressions.xml` files.

## [2.0.0] - 2026-05-06

**Full rebrand from `Asterisk.Sdk.*` → `Verbara.Sdk.*` (ADR-0036).** Breaking change: every namespace, assembly, and NuGet package renamed. The legacy `Asterisk.Sdk.*` packages on nuget.org are deprecated and each points to its `Verbara.Sdk.*` replacement.

### Breaking — Rebrand

- All namespaces, assemblies, and NuGet packages renamed from `Asterisk.Sdk.*` to `Verbara.Sdk.*`.
- DI methods renamed: `AddAsterisk*()` → `AddVerbara*()`.
- Types renamed: `AsteriskServer` → `VerbaraServer`, `AsteriskOptions` → `VerbaraOptions`, `AsteriskTelemetry` → `VerbaraTelemetry`, etc.

#### Migration from v1.x

1. Update all NuGet package references from `Asterisk.Sdk.*` to `Verbara.Sdk.*`.
2. Replace `using Asterisk.Sdk.*` with `using Verbara.Sdk.*` in all source files.
3. Rename DI methods: `AddAsterisk*()` → `AddVerbara*()`.
4. Rename types: `AsteriskServer` → `VerbaraServer`, `AsteriskOptions` → `VerbaraOptions`, etc.

### Added — Turn detection

- **`ITurnDetector`** interface — pluggable turn detection for the VoiceAi pipeline. Replace the default silence-based detector with custom implementations (e.g., ML-based turn detection).
- **`SilenceTurnDetector`** — default implementation refactored out of the hardcoded `AudioMonitorLoop` logic. Registered automatically via DI; override by registering your own `ITurnDetector` before calling `AddVoiceAiPipeline<T>()`.
- **`FakeTurnDetector`** — test fake in `Verbara.Sdk.VoiceAi.Testing` for deterministic pipeline testing.

### Documentation

- `Examples/README.md` — full 26-example catalog.
- ADR catalog — entries 0025–0036 added.
- `docs/guides/README.md` — 8-guide index created.
- Open-core stack table + trademark note added to root `README.md` License section.

### Stats

- 26 NuGet packages published.
- 2,868 unit tests passing.
- 0 build warnings, 0 trim warnings.

## [1.15.3] - 2026-05-03

**R1.5 "VoiceAi Refresh" — three new TTS providers + TTFA metric + housekeeping.** Strictly additive minor patch — zero breaking changes, all existing test suites pass without modification. Ships ElevenLabs Flash 2.5 polish, Deepgram Aura 2 TTS WebSocket as a new provider, LMNT TTS as a new provider, and the `tts.synthesis.ttfa_ms` histogram so the latency claims of the new providers are verifiable in production. Also rolls in tooling housekeeping (coverlet 10, CI dependency-review, xunit migration tracking).

### Added — VoiceAi providers

- **`Verbara.Sdk.VoiceAi.Tts.Deepgram`** — new TTS provider using Deepgram's WebSocket streaming endpoint (`wss://api.deepgram.com/v1/speak`). NOT the older REST `/v1/speak` (which had ~70% higher LLM→TTS latency per Deepgram's published benchmarks). Mirrors the Cartesia WebSocket pattern (`Channel<ReadOnlyMemory<byte>>` + dedicated receive loop, half-close socket post-request). 12-voice catalog: 8 Aura 2 EN voices (Thalia default, Andromeda, Zeus, Orpheus, Helios, Apollo, Luna, Arcas) + 1 Aura 2 ES (Sirio) + 3 legacy Aura 1 voices (Asteria, Orion, Stella) for migration paths. New types under `Verbara.Sdk.VoiceAi.Tts.Deepgram` namespace: `DeepgramTtsOptions`, `DeepgramSpeechSynthesizer`, `DeepgramVoices`. Register via `services.AddDeepgramSpeechSynthesizer(opts => { opts.ApiKey = "…"; opts.Model = DeepgramVoices.Thalia; })`. Auto-registers `TtsHealthCheck`. Multilingual Aura 2 voices (NL/FR/DE/IT/JA) intentionally not in the catalog yet — voice ids unconfirmed in public Deepgram docs at impl time; tracked as a TODO in `DeepgramVoices.cs`.

- **`Verbara.Sdk.VoiceAi.Tts.Lmnt`** — new TTS provider for LMNT (sub-200 ms TTFA per third-party 2026 benchmarks). Supports both transports via `LmntTtsOptions.Transport` enum: `WebSocket` (default, low-latency, `wss://api.lmnt.com/v1/ai/speech/stream`) and `Http` (fallback for environments blocking outbound WS, `POST https://api.lmnt.com/v1/ai/speech/generate`). Auth via `X-API-Key` (header for HTTP; first-message JSON field for WS) + `lmnt-version: 1.0`. 4-voice catalog (`Leah` default, `Amy`, `Ansel`, `Elowen`). New types under `Verbara.Sdk.VoiceAi.Tts.Lmnt` namespace: `LmntTtsOptions`, `LmntSpeechSynthesizer`, `LmntVoices`. Register via `services.AddLmntSpeechSynthesizer(opts => { opts.ApiKey = "…"; opts.Voice = LmntVoices.Leah; })`. Auto-registers `TtsHealthCheck`. A few contract details in the LMNT public docs were ambiguous; `TODO(R1.5)` comments in the source flag specific lines to verify against the live API at integration-test time.

### Added — ElevenLabs Flash 2.5

- **`ElevenLabsModels`** — public static class with const strings: `Flash25 = "eleven_flash_v2_5"`, `Turbo2 = "eleven_turbo_v2"`, `Multilingual2 = "eleven_multilingual_v2"`. Use these instead of magic strings in `ElevenLabsOptions.ModelId`.
- **`ElevenLabsLatencyOptimization`** — public enum (`Off`/`Low`/`Mid`/`High`/`Max`, mapped to ElevenLabs' `optimize_streaming_latency` URL param 0-4 scale).
- **`ElevenLabsOutputFormat`** — public enum (`Pcm16k` / `Pcm22050` / `Pcm24k`, mapped to provider's `output_format` URL param).
- **`ElevenLabsOptions.LatencyOptimization` and `.OutputFormat`** — additive properties. The synthesizer surfaces these as query parameters on the WebSocket endpoint URL.

### Added — Observability

- **`SpeechSynthesisMetrics.SynthesisTtfaMs`** — new public `Histogram<double>` exposed on the existing `Verbara.Sdk.VoiceAi.Tts` `Meter`. Records **Time-To-First-Audio**: elapsed milliseconds from synthesis start until the first audio chunk is yielded to the caller. Tagged with `voiceai.provider`. Recommended histogram buckets: 5/10/25/50/100/250/500/1000/2500/5000 ms. The existing `tts.synthesis.latency_ms` (total synthesis duration) is preserved unchanged.
- **`VoiceAiPipeline`** records TTFA inline at the existing metric site — gated by a single boolean so only the first chunk emits the measurement; subsequent chunks pass through without extra cost. Behavior validated by 5 new pipeline tests covering: recording on first yield, no recording on empty enumerable, TTFA ≤ total latency, exactly-once on many chunks, no recording when synthesizer throws.

### Added — CI / tooling

- **`.github/workflows/dependency-review.yml`** — preventive scanning on every PR. Blocks merges that introduce a package with High/Critical CVE or a copyleft license incompatible with MIT (AGPL, GPL-2.0, GPL-3.0, SSPL). Complements the existing reactive Dependabot configuration.

### Changed

- **ElevenLabs default model** flips from `eleven_turbo_v2` → `eleven_flash_v2_5`. **Non-breaking default change**: callers who explicitly set `ElevenLabsOptions.ModelId` see no change; callers using the default see the new model. Flash 2.5 targets <150 ms TTFA per ElevenLabs' published latency guidance and is the correct choice for real-time telephony. Eleven v3 (GA 2026-03-14) is intentionally NOT a candidate for this SDK — v3 is the expressive flagship for non-realtime use; Flash 2.5 remains the streaming/telephony target.
- **`coverlet.collector` 6.0.4 → 10.0.0** — drop-in replacement for code coverage collection. Skips 8.x (no value sitting there). Real fixes that benefit this SDK: IAsyncEnumerable branch math (#1836) used in ARI/Live/Sessions stream code, `LibraryImport`/`DllImport` instrumentation crashes (#1762), `Mediator.SourceGenerator` empty reports (#1718). `nuspec` deps empty + `coverlet.collector.targets` and `VSTestIntegration.md` shipped surface idéntico across versions verified at audit time. Validated locally on `Tests/Verbara.Sdk.Ami.Tests` with a `VersionOverride` spike — zero delta in coverage metrics (line/branch counts byte-identical between 6.0.4 and 10.0.0 baseline). VSTest collector hook works on .NET 10 SDK + xunit 2.9 without `TestingPlatformDotnetTestSupport=false` guard.
- **`.github/dependabot.yml`** — removed the obsolete `coverlet.collector` major-version ignore rule that mischaracterized 10.x as breaking. Only the MTP/VSTest split matters for the upgrade and the repo stays VSTest.

### Documentation

- **R1.5 spec + plan rewritten in place (v2)** — scope correction based on a deep state-of-the-art audit (May 2026): (a) **dropped** Whisper V3 local STT (quality unfit for telephony 8 kHz audio per third-party benchmarks — ~30-40% WER regression vs cloud STT options already in the SDK; Whisper.net AOT support unconfirmed in any release notes; deferred to a future on-prem privacy track); (b) **upgraded** Deepgram Aura 2 integration from REST to WebSocket; (c) **added** LMNT TTS as a new provider. Same total ~1 week of work, no Phase 0 AOT spike, lower risk, more product value. Original v1 spec retained in git history at commit `565a1bb`.
- **`docs/research/2026-05-03-xunit-v3-v4-migration-readiness.md`** — watch list documenting the four readiness gates that must flip before re-evaluating the migration from xunit 2.9.x: FluentAssertions #2935 detection bug fix shipped in FA 7.x, xunit #3167 NSubstitute false-positive resolved, xunit.v3 v4.0 stable released with full Native AOT, and a canary migration in dotnet/runtime or dotnet/aspnetcore. The `dependabot.yml` ignore rules for `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk`, and `FluentAssertions` remain tied to these gates.
- **`src/Verbara.Sdk.VoiceAi.Tts/README.md`** — provider table updated to 6 providers (added Deepgram, LMNT). New "Metric catalog" section documents `tts.synthesis.ttfa_ms` and `tts.synthesis.latency_ms` with recommended histogram buckets.

### Notes

- 0 build warnings, 0 trim warnings, 0 IL3050/IL3053 across all 26 NuGet packages. Native AOT clean.
- Test totals: ~2,837 unit tests pass / 0 fail / 0 skip (was ~2,799 in v1.15.2). New tests: +9 ElevenLabs (Track 1.A), +12 Deepgram (Track 1.B), +12 LMNT (Track 1.C), +5 TTFA pipeline (Phase 2). 154/154 functional + 65/65 integration unchanged.
- **Deferred**: per-provider streaming-not-buffering quality gate (one test per TTS provider asserting the synthesizer yields its first frame before the upstream finishes sending) was scoped into Phase 3 but deferred to a follow-up patch — the TTFA metric works correctly today; this gate would catch *future* provider regressions where a provider buffers the full clip before yielding. Tracked as a follow-up issue.
- 26 packages pack clean with `TreatWarningsAsErrors=true`.
- Whisper V3 local STT is **deferred**, not cancelled. The original v1 R1.5 plan included it; the v2 scope-correction moved it to a future "on-prem privacy mode" track where it will deliver actual value (air-gapped privacy-sensitive deploys), not as a marginal STT option for telephony where Deepgram cloud already wins on quality and latency.

## [1.15.2] - 2026-04-27

**Documentation refresh + CI portability fix.** Zero public API surface delta (`PublicAPI.Shipped.txt` unchanged). Zero functional changes. Ships a doc-audit sprint that addresses the highest-impact P0+P1 findings on nuget.org / repo-landing pages, plus drops a machine-specific path from `nuget.config` so GitHub Actions runners can restore the project portably.

### Changed (documentation — root README + ops docs)

- **Root [`README.md`](README.md)** — "Status" paragraph rewritten end-to-end. The previous version still described **v1.12.0 / 24 packages** despite v1.13/v1.14/v1.15 having shipped since. Now describes v1.15.1 cumulative state (26 pkgs, 4-release rollup highlighting `Verbara.Sdk.Resilience`, `Verbara.Sdk.Cluster.Primitives`, per-URL circuit breaker on `Push.Webhooks`, `AsteriskSemanticConventions` catalog, multi-RID AOT matrix, dual Asterisk 22 LTS / 23 Standard support, 35 ADRs).
- **Root README Observability section** — Meter count corrected `14` → `15` (the `Verbara.Sdk.Resilience` meter shipped in v1.14.0 but the doc still claimed the v1.13 count). Added explicit reference to the `AsteriskSemanticConventions` const-string catalog so consumers know it exists.
- **[`docs/operations/README.md`](docs/operations/README.md)** — Same meter-count correction (`12` → `15`) in two places. Added pointer to `AsteriskTelemetry.MeterNames` as the canonical source-of-truth list.

### Changed (per-package READMEs visible on nuget.org)

Five package READMEs were either 2-line stubs or inadequate-but-better. Each now follows the same template used by the well-documented packages (`Verbara.Sdk.Resilience` v1.14, `Verbara.Sdk.Cluster.Primitives` v1.15) — title + 1-line tagline, "What it does" with public surface, install instructions, working quickstart code, ADR cross-references where relevant, and a license note.

- **[`src/Verbara.Sdk/README.md`](src/Verbara.Sdk/README.md)** — was 10 lines. Now ~60 lines covering the actual public surface consumers reach for: `AsteriskSemanticConventions` catalog (60 const strings / 14 nested classes), `AsteriskTelemetry` runtime-discoverable lists (9 ActivitySources / 15 Meters), source-generator attribute markers, OTel one-liner registration snippet.
- **[`src/Verbara.Sdk.Hosting/README.md`](src/Verbara.Sdk.Hosting/README.md)** — was 20 lines. Now ~90 lines positioning the package as the recommended SDK entry point with `AddAsterisk` variants (`IConfiguration` and inline `Action<AsteriskOptions>`), `appsettings.json` binding example, multi-server pool pointer, health-endpoint wiring, hosted-lifecycle and AOT notes.
- **[`src/Verbara.Sdk.VoiceAi.Stt/README.md`](src/Verbara.Sdk.VoiceAi.Stt/README.md)** — was 2 lines and listed only 4 of 7 providers. Now ~65 lines with full provider table (Deepgram, Whisper local, Azure Whisper, Google Speech, Cartesia Ink-Whisper, AssemblyAI Universal-2, Speechmatics) including mode + latency notes, per-provider DI registration snippets, example pointers, and an ADR-0014 cross-reference for the no-vendor-SDK design rationale.
- **[`src/Verbara.Sdk.VoiceAi.Tts/README.md`](src/Verbara.Sdk.VoiceAi.Tts/README.md)** — was 2 lines and listed only 2 of 4 providers (missing Cartesia and Speechmatics). Now ~70 lines with full provider table (ElevenLabs, Cartesia Sonic-3, Speechmatics, Azure) including TTFA targets and a "choosing a provider" decision guide.
- **[`src/Verbara.Sdk.VoiceAi.Testing/README.md`](src/Verbara.Sdk.VoiceAi.Testing/README.md)** — was 2 lines. Now ~65 lines with the three fakes table (`FakeSpeechRecognizer`, `FakeSpeechSynthesizer`, `FakeConversationHandler`), quickstart code for stubbing recognizers + synthesizers in unit tests, and a "why use it" section (no API keys in CI, deterministic timing, failure injection).

### Fixed (build portability)

- **[`nuget.config`](nuget.config)** — drop the machine-specific local feed entry. The previous commit (`4393dfc`) added `<add key="local" value="/media/Data/Source/Verbara/local-nuget-feed/" />` to mirror the Pro/Platform pattern, but the MIT SDK is the **producer** of that cross-repo local feed (Pro and Platform are the consumers). The hard-coded absolute path broke `aot-check` on GitHub runners with `NU1301: The local source ... doesn't exist`. Comment expanded to document why no local source belongs in this repo's `nuget.config`.

### Documentation

- **R1.5 "VoiceAi Refresh" plan + spec** — re-targeted from v1.15.2 → **v1.15.3** to make room for this docs-only patch. R1.5 itself is unchanged; it remains the next non-trivial release with Phase 0 AOT spike for Whisper.net pending.

### Notes

- 0 build warnings, 0 trim warnings across all 26 NuGet packages. Native AOT clean.
- 35 ADRs in repo (0001–0035, no holes). Resolved 0031 collision in v1.15.1 stays resolved.
- Test totals unchanged: ~2,799 unit tests / 154 functional / 65 integration. Same numbers as v1.15.1.
- 4 commits on `main` since `v1.15.1` tag (`41ca790`): `4393dfc` nuget.config, `205125b` docs D1+D2, `42e4081` nuget.config fix, plus the `1.15.2` bump itself.
- README content is embedded into each `.nupkg` at pack time, so the new READMEs become visible on nuget.org as soon as `publish.yml` succeeds.

## [1.15.1] - 2026-04-26

**Housekeeping patch.** Zero public API surface delta (`PublicAPI.Shipped.txt` unchanged across all 26 packages). Zero functional changes in shipped binaries — the only production-code touch is an `internal` accessor used exclusively by the test assembly via `InternalsVisibleTo`. Ships accumulated dependency maintenance, a CI test-stability fix, and post-v1.15.0 ADR/spec documentation.

### Fixed

- **`Verbara.Sdk.Cluster.Primitives.Tests.InMemoryClusterTransportTests`** — eliminated CI flakiness on 5 tests that used `Task.Delay(50)` to "wait for the subscriber's `await foreach` to register the channel". Replaced with deterministic polling on a new `internal int SubscriberCount` accessor (visible only via existing `InternalsVisibleTo` to the test assembly). 20/20 stability runs verified locally; CI verde on `f5a1bd9` and `e2f5e82`.

### Changed

- **`Microsoft.Extensions.*` 10.0.6 → 10.0.7** — patch bump on 11 packages (`Logging`, `Logging.Abstractions`, `Logging.Console`, `DependencyInjection`, `DependencyInjection.Abstractions`, `Hosting`, `Hosting.Abstractions`, `Configuration`, `Configuration.Abstractions`, `Diagnostics.HealthChecks`, `Http`, `Options`). Transitively visible to consumers of `Verbara.Sdk.Hosting`, `Sessions`, `OpenTelemetry`, etc.
- **`OpenTelemetry` 1.15.2 → 1.15.3** — patch bump on 4 packages (`OpenTelemetry`, `Extensions.Hosting`, `Exporter.Console`, `Exporter.OpenTelemetryProtocol`). Visible to consumers of `Verbara.Sdk.OpenTelemetry`.
- **`NATS.Client.Core` / `NATS.Client.Hosting` 2.5.10 → 2.7.3** — minor bump on the upstream client used by `Verbara.Sdk.Push.Nats`. **Forward-compat verified** end-to-end: 6/6 NATS integration tests (Testcontainers + real `nats:latest`) pass; none of the 2.6.x/2.7.x breaking changes affect our usage (no JetStream APIs, ASCII-only subjects, internal timeouts wrapped in our own `CancellationTokenSource.CreateLinkedTokenSource` so the `OperationCanceledException` → `NatsTimeoutException` rename is irrelevant; OTel tag rename `network.protocol.version` → `network.transport` not referenced in our docs/dashboards).
- **`Microsoft.SourceLink.GitHub` 10.0.202 → 10.0.203** — patch bump (build-time, not user-facing).
- **`Meziantou.Analyzer` 3.0.50 → 3.0.52** — patch bump (build-time analyzer).
- **`dotnet-reportgenerator-globaltool` 5.5.5 → 5.5.6** — patch bump (CI tool, not shipped).

### Documentation

- **ADR-0035 "COS (Calling Permissions System) deferred — customer-driven trigger only"** (Accepted 2026-04-25) — locks the deferral of the `feat/calling-permissions` branch until a customer-driven trigger is met. Originally numbered ADR-0031; **renumbered to 0035 on 2026-04-26** to fix an accidental collision with the prior Proposed ADR-0031 "Domain vs Integration events" (part of the v1.15.0 Event Model v2 batch). Decision content unchanged.
- **R1.5 "VoiceAi Refresh" design spec + execution plan** — `docs/specs/2026-04-25-r1.5-voiceai-refresh-design.md` + `docs/plans/active/2026-04-25-r1.5-voiceai-refresh.md`. Pending Phase 0 AOT spike (Whisper.net AOT compatibility probe) before implementation. Targets v1.15.2 (re-targeted from v1.15.1 after this housekeeping cut).

### Notes

- 0 build warnings, 0 trim warnings across all 26 NuGet packages. Native AOT clean.
- 35 ADRs in repo (0001–0035 — no missing numbers; 0031 collision resolved by renumbering COS to 0035, original 0031 "Domain vs Integration events" remains Proposed).
- Test totals unchanged: ~2,799 unit tests / 154 functional / 65 integration. `Verbara.Sdk.Cluster.Primitives.Tests` stays at 20 tests (the new helper is not a test).
- 13 commits on `main` since `v1.15.0` tag, all CI-verified before tag cut.

## [1.15.0] - 2026-04-20

**Pre-v2 Foundation.** No breaking changes. New MIT package `Verbara.Sdk.Cluster.Primitives` (26th on nuget.org) ships domain-agnostic cluster abstractions that Pro.Cluster and future consumers can build on. `AsteriskSemanticConventions` catalog grows with `Tenant`/`Event`/`Node` nested classes (6 new const strings). `Verbara.Sdk.Push.Webhooks` gains per-URL circuit breaker. ADR-0028 "Cadence commitment (v1 preview → v2 stable)" moves to `Accepted`. Operations starter kit (3 Grafana dashboards + Jaeger query catalog) lands in `docs/operations/`. Dual Asterisk support matrix (22 LTS + 23 Standard) added. AOT validation workflow expands to multi-RID matrix.

### Added

- **`Verbara.Sdk.Cluster.Primitives`** — new MIT package with domain-agnostic cluster abstractions: `ClusterEvent` (abstract record canónico), `NodeInfo`, `NodeState`, `IClusterTransport` (pub/sub), `IDistributedLock`, `IMembershipProvider`. Ships 3 in-memory reference implementations for tests. 20 unit tests. Addresses PSD v2 §9 Mes 3 foundation item. Pro.Cluster consumes this in Pro v1.10.0-pro (R1-B bundled, not included in this release).
- **`AsteriskSemanticConventions.Tenant`** — new nested class with `Id` constant (`"tenant.id"`). Aligns tenant-context tag name across SDK + Pro telemetry.
- **`AsteriskSemanticConventions.Event`** — new nested class with `Type`, `Id`, `Count` constants. Standardizes event-attribution tag names for Push/EventStore/Analytics consumers.
- **`AsteriskSemanticConventions.Node`** — new nested class with `OriginId`, `ReceiverId` constants. Standardizes cluster node-identification tag names.
- **`Verbara.Sdk.Push.Webhooks` per-URL circuit breaker** — `WebhookDeliveryService` now keys a `CircuitBreakerState` dictionary by `TargetUrl.AbsoluteUri`. Defaults: 5 failures → 30s open. New counters `CircuitOpened{url}` / `CircuitSkipped{url}` on meter `Verbara.Sdk.Push.Webhooks`. `TimeProvider` injection for deterministic tests. 5 new unit tests.
- **`docs/operations/` starter kit** — 3 Grafana dashboards (JSON-validated): `grafana-overall.json`, `grafana-webhooks.json`, `grafana-resilience.json`. `jaeger-queries.md` with 9 query patterns for distributed tracing. `README.md` with import instructions.
- **`docs/guides/asterisk-version-matrix.md`** — dual Asterisk support guide (22 LTS + 23 Standard lifecycle, break-change risk areas, migration notes).
- **`docker/docker-compose.test-23.yml`** + parameterized `docker/Dockerfile.asterisk` (`ASTERISK_VERSION`, `CODEC_OPUS_VERSION` build args) — run Functional + Integration test matrix against Asterisk 22 and 23 in parallel.
- **`.github/workflows/aot-validate.yml`** (renamed from `aot-trim-check.yml`) — multi-RID AOT validation matrix (`linux-x64`, `win-x64`, `osx-arm64`). `verify-aot.sh` accepts RID arg + host-match smoke run. `AotCanary` app extended to cover `Webhooks` / `Resilience` / `Cluster.Primitives`.

### Changed

- **ADR-0028 "Cadence commitment (v1 preview → v2 stable)"** — status `Proposed` → `Accepted`. v2.0.0 target Q4 2026 formalizado. Cadencia minor releases cada 2-4 semanas durante v1.x; v2 preview → stable window documented.
- **`MeterNames_ShouldContainAllPackages` pin test** — expected count 14 → 15 (corrects v1.14 drift where Resilience meter shipped without test update).

### Documentation

- **Post-ADR-0029 roadmap** — `docs/plans/active/2026-04-20-post-adr-0029-roadmap.md` (sanitized SDK scope, full cross-repo mirror lives in private Pro repo). Covers R1/R1.5/R2/R3/R4 ~8-10 semanas plan.
- **ADR-0026..0034 batch** — PSD v2 foundation (Event Model v2 prerequisites, CloudEvents preview, IEventLog split, ISessionInterceptor, ClusterEvent contract, cadence commitment, AOT multi-RID policy). 10 ADRs total this release.
- **`docs/plans/archived/2026-04-21-v1.14-candidates-absorbed.md`** — historical record of v1.14 candidates absorbed into post-ADR-0029 plan.

### Notes

- 0 build warnings, 0 trim warnings across all 26 NuGet packages. Native AOT clean (multi-RID matrix).
- 25 ADRs (post-v1.14.0) → 34 ADRs (post-v1.15.0). ADR-0026..0034 batch covers PSD v2 foundation; ADR-0028 advances to `Accepted`; ADR-0029 remains `Accepted` (v1.14 shipped).
- 13 commits on `main` since `v1.14.0` tag, all CI-verified.
- Pro v1.10.0-pro coordinates adoption (consume `Cluster.Primitives` + adopt `SemanticConventions.Tenant/Event/Node` in 23 call-sites across 7 Pro packages).

## [1.14.0] - 2026-04-20

**Resilience primitives added to SDK (MIT).** No breaking changes. New `Verbara.Sdk.Resilience` package (25th on nuget.org) ships composable `CircuitBreakerState`, `ResiliencePolicy`, `ResiliencePolicyBuilder`, `CircuitBreakerOpenException`, `ResilienceMetrics`, `BackoffSchedule`, and `AddAsteriskResilience` DI extension. Migrated from `Verbara.Sdk.Pro.Resilience` v1.8.1-pro per ADR-0029 (stewardship pledge — generic primitives belong in MIT). Internal hot paths (AMI/ARI reconnect, Webhook delivery) now share a single backoff primitive instead of three duplicated open-coded loops.

### Added

- **`Verbara.Sdk.Resilience`** — new MIT package with composable resilience primitives. AOT-safe, zero reflection, `TimeProvider`-based for testability. 38 migrated unit tests + 12 new `BackoffSchedule` tests (50 total). Meter `Verbara.Sdk.Resilience` enrolled automatically by `AddAsteriskOpenTelemetry().WithAllSources()` via `AsteriskTelemetry.MeterNames` catalog.
- **`BackoffSchedule.Compute(attempt, baseDelay, multiplier, maxDelay)`** — stateless helper for reconnect loops and iterative retry schedules that don't fit the bounded `ResiliencePolicy.ExecuteAsync` model. Preserves configurable multiplier + max delay cap (critical for reconnect loops with specific timing requirements).
- **`BackoffSchedule.ComputeWithJitter`** — same with deterministic ±jitter via caller-provided `Random` source.

### Changed

- **`AmiConnection.ReconnectLoopAsync`** — internal refactor. Delegates backoff calculation to `BackoffSchedule.Compute` (preserves `ReconnectInitialDelay` + `ReconnectMultiplier` + `ReconnectMaxDelay` semantics exactly). Zero observable behavior change; 633/633 AMI tests green.
- **`AriClient.ReconnectLoopAsync`** — same refactor. 423/423 ARI tests green.
- **`WebhookDeliveryService.DeliverAsync`** — same refactor. 13/13 Webhook tests green.

### Migration

Consumers of `Verbara.Sdk.Pro.Resilience` v1.8.x-pro migrate by renaming `using` + swapping `<PackageReference>`. See ADR-0029 Migration guide. Meter name changes from `Verbara.Sdk.Pro.Resilience` to `Verbara.Sdk.Resilience` (dashboards need one-time update; no dual-emit window).

## [1.13.0] - 2026-04-20

**Telemetry + multi-node Push.** No breaking changes. Public API grows with `AsteriskSemanticConventions` catalog (OpenTelemetry attribute names for SIP/Asterisk), `AsteriskSemanticConventions.Events` (span-event names), `RemotePushEvent` envelope, and new `Verbara.Sdk.Push.Nats` subscribe-side options. Package count stable at 24 on nuget.org.

### Added

- **`Verbara.Sdk.AsteriskSemanticConventions`** — new public static catalog (54 const strings across 11 nested classes) standardizing OpenTelemetry attribute names for SIP/Asterisk telephony. Consumers reference by name (`AsteriskSemanticConventions.Channel.Id`, `AsteriskSemanticConventions.VoiceAi.Provider`, etc.) so dashboard/query code remains stable across SDK versions. Pinned by 14 unit tests. Backed by the draft in `docs/research/2026-04-19-otel-sip-semantic-conventions.md`. ([c62f8ce](https://github.com/verbara/Verbara.Sdk/commit/c62f8ce), [066cb3c](https://github.com/verbara/Verbara.Sdk/commit/066cb3c))
- **`AsteriskSemanticConventions.Events`** nested class — span event names for transient, event-shaped telemetry (use with `Activity.AddEvent`, not `SetTag`). Five entries: `asterisk.channel.hangup`, `asterisk.dtmf.received`, `asterisk.media.started`, `asterisk.media.buffering`, `asterisk.media.mark_processed`. `WebSocketAudioSession` now emits these events on `Activity.Current` when the matching chan_websocket control message arrives. No-op when no span is active. XON/XOFF flow-control signals intentionally NOT instrumented (too noisy for span events). ([df0fe93](https://github.com/verbara/Verbara.Sdk/commit/df0fe93), [2a7af1a](https://github.com/verbara/Verbara.Sdk/commit/2a7af1a))
- **`Verbara.Sdk.Push.Nats` subscribe side (bidirectional bridge)** — closes T2 of the v1.13 roadmap. New `NatsBridgeOptions.NodeId` (optional, enables loop prevention) and nested `Subscribe` options (`SubjectFilters`, `QueueGroup`, `SkipSelfOriginated`) turn the bridge bidirectional. Incoming NATS messages materialize as `Verbara.Sdk.Push.Events.RemotePushEvent` (new public envelope) and are republished to the local `RxPushEventBus` so SSE / Webhook / dashboard subscribers on receiving nodes see the events without change to their filtering code. Loop prevention via optional `"source":"nodeId"` field in the JSON envelope + a .NET-type guard that never republishes a `RemotePushEvent`. New metrics: `EventsReceived`, `EventsSkipped`, `EventsDecodeFailed`. Extension point `INatsPayloadDeserializer` lets consumers round-trip to their concrete `PushEvent` subclasses if desired; default ships envelope-only. Queue-group semantics are opt-in; default pub/sub matches the local bus fan-out contract. JetStream / durable replay remain out of MIT (ADR-0011 boundary). Backed by ADR-0025. ([059e46d](https://github.com/verbara/Verbara.Sdk/commit/059e46d) through [c98229f](https://github.com/verbara/Verbara.Sdk/commit/c98229f))
- **Six new example apps** under `Examples/` (16 → 22): `VoiceAiCartesiaExample`, `VoiceAiAssemblyAiExample`, `VoiceAiSpeechmaticsExample`, `WebSocketMediaExample` (chan_websocket control protocol), `AriOutboundExample`, `NatsBridgeExample`. All v1.12 features now have runnable showcases. ([991078e](https://github.com/verbara/Verbara.Sdk/commit/991078e), [60fcdbb](https://github.com/verbara/Verbara.Sdk/commit/60fcdbb))
- **4 `Verbara.Sdk.Push.Nats` Testcontainers integration tests** against real `nats:2.10-alpine` covering subject prefix, payload bytes, multi-event delivery, and custom prefix behavior. `[Trait("Category", "Integration")]`. ([7a6f6fa](https://github.com/verbara/Verbara.Sdk/commit/7a6f6fa))
- **Shared `WebSocketTestServer`** in `Tests/Verbara.Sdk.TestInfrastructure/WebSocket/` — TcpListener + manual HTTP/1.1 upgrade + `WebSocket.CreateFromStream(IsServer=true)`. Unblocks `ws.Abort()` test paths that previously hung on Linux under `HttpListener`. 2 new abort tests added (AssemblyAi STT, Speechmatics STT) closing the silent coverage gap. ([b02bf18](https://github.com/verbara/Verbara.Sdk/commit/b02bf18))

### Changed

- **Activity.SetTag call-sites aligned to `AsteriskSemanticConventions`.** Five `Diagnostics/*ActivitySource.cs` files (VoiceAi, VoiceAi.AudioSocket, VoiceAi.OpenAiRealtime, Live, Sessions) now emit the conventions-matching attribute names: `voiceai.channel_id` → `asterisk.channel.id`, `originate.context/extension` → `dialplan.context/extension`, `session.direction/state/duration_ms` → `call.direction/state/duration_ms`. A T1.2 cross-package sweep added `agi.channel` → `asterisk.channel.name` to the list. Zero behavior change; consumer dashboards asserting on the old names will need to update. ([066cb3c](https://github.com/verbara/Verbara.Sdk/commit/066cb3c), [4125c9e](https://github.com/verbara/Verbara.Sdk/commit/4125c9e))
- **Cartesia STT/TTS hardening**: linked `CancellationTokenSource` between send/receive loops + 2-second `CloseOutputAsync` timeout. Production path is robust against half-dead WebSocket sockets. ([c0890ac](https://github.com/verbara/Verbara.Sdk/commit/c0890ac))

### Tests

- **Zero deferred tests anywhere in repo.** The 2 `[Fact(Skip=…)]` Cartesia abort tests are un-skipped and passing against the new `WebSocketTestServer`. 2 new abort tests added for AssemblyAi STT + Speechmatics STT. ([b02bf18](https://github.com/verbara/Verbara.Sdk/commit/b02bf18))
- **3 regression fixes** in `LiveActivitySourceTests` and `SessionActivitySourceTests` — assertions updated to match the new conventions-aligned tag names. ([ed7c2cd](https://github.com/verbara/Verbara.Sdk/commit/ed7c2cd))
- **AudioSocketSession flake hardening** — replaced fixed `Task.Delay(100-200)` waits with `TaskCompletionSource` signals on `AudioStreamState` transitions. Avg test duration 210 ms → 28 ms. ([b384bde](https://github.com/verbara/Verbara.Sdk/commit/b384bde))
- Unit tests **2,703 → 2,729** (+26: deferred cleanup +4, T1.1 pilot +4, T1.1 expansion +3, Tier 2 +2, pin-test extensions). Integration tests 59 → 65 (+6: 4 Push.Nats baseline + 2 bidirectional). Total across all categories: **2,948 pass / 0 fail / 0 Skip**.

### CI

- **New `pack-check` job** running `dotnet pack -p:TreatWarningsAsErrors=true` on every push/PR. Surfaces PackageValidation baseline drift, PublicAPI drift, missing release notes/icons, license-expression issues at PR time. 24/24 packages pack clean at HEAD. ([7174559](https://github.com/verbara/Verbara.Sdk/commit/7174559))

### Documentation

- **ADR-0025** — `push.nats` subscribe + loop prevention rationale. Captures the `source`-header design, `RemotePushEvent`-as-envelope decision, queue-group default (pub/sub), and rejection of JetStream durable consumers (ADR-0011 boundary). ([64f0719](https://github.com/verbara/Verbara.Sdk/commit/64f0719))
- **Benchmark re-baseline** — `docs/research/benchmark-analysis.md` §1a confirms hot-path parser/dispatcher numbers are stable vs v1.11.1 after the v1.13 changes. AMI `ParseSingleEvent` 619 ns vs 618 ns baseline; ARI `ParseStasisStart` within noise floor. Const folding validated by exclusion. ([fb078d5](https://github.com/verbara/Verbara.Sdk/commit/fb078d5))
- **CONTRIBUTING** — new Release Process section + safe `NUGET_API_KEY` rotation flow (`pbpaste | gh secret set …` pattern) to prevent chat-exposure during future key rotations. Lesson learned from the v1.12.0 403 publish incident. ([25dc7e7](https://github.com/verbara/Verbara.Sdk/commit/25dc7e7))
- `docs/plans/active/2026-04-20-v1.13.0-roadmap.md`, `2026-04-20-deferred-tests-cleanup.md`, and `2026-04-20-v1.13-tier2-push-nats-subscribe.md` — v1.13 planning + completed cleanup + Tier 2 execution retrospectives.
- `docs/research/2026-04-19-otel-sip-semantic-conventions.md` — §6 items 1-2 marked shipped. ([2ebacfe](https://github.com/verbara/Verbara.Sdk/commit/2ebacfe))

### Notes

- 0 build warnings, 0 trim warnings across all 24 NuGet packages. Native AOT clean.
- 15 ADRs (post-v1.12.0) → 25 ADRs (post-v1.13.0). Only ADR-0025 added in v1.13.
- 30 commits on `main` since `v1.12.0` tag, all CI-verified on ubuntu-latest runners.

## [1.12.0] - 2026-04-19

**Asterisk 23 modernization + voice-agent readiness.** No breaking changes. Package count grows 23 → 24 (one new — `Verbara.Sdk.Push.Nats`). Three new VoiceAI providers ship as subfolders inside the existing `VoiceAi.Stt` / `VoiceAi.Tts` packages (Deepgram/Azure convention, not new top-level packages).

### Added

- **`Verbara.Sdk.Push.Nats`** (new MIT package): NATS bridge for `RxPushEventBus`. Subscribes to the local Push bus and republishes every event to a NATS subject derived from the topic hierarchy. Unlocks multi-node deployments (one NATS cluster, N SDK instances, fan-out via subject-tree filtering). `NATS.Client.Core 2.5.10` — AOT-clean, zero reflection. `NatsSubjectTranslator` handles `/` and `.` separators, sanitizes wildcards and control chars. Meter `Verbara.Sdk.Push.Nats` (`events.published`, `events.failed`). Publish-only in v1.12; subscribe-side planned for v1.12.x.
- **ARI outbound WebSocket listener**: new `IAriOutboundListener` + `AriOutboundListener` under `src/Verbara.Sdk.Ari/Outbound/`. The SDK acts as the WS server that Asterisk 22.5+ `application=outbound` dials into. Validates upgrade path, Basic-Auth credentials, and app allowlist. Exposes each accepted connection as an `AriOutboundConnection` with an `IObservable<AriEvent>`. Mirrors the RFC-6455 handshake pattern from `WebSocketAudioServer`. `AriOutboundListenerHostedService` in `Verbara.Sdk.Hosting` for lifecycle management. DI: `services.AddAriOutboundListener(opts => ...)`.
- **`chan_websocket` JSON control protocol on `WebSocketAudioSession`**: Asterisk 22.8 / 23.2+ sends JSON control messages over TEXT frames (MEDIA_START, MEDIA_BUFFERING, MARK_MEDIA, SET_MEDIA_DIRECTION, XON/XOFF, DTMF, HANGUP). Session now exposes `IObservable<ChanWebSocketControlMessage>` via a new `IChanWebSocketSession : IAudioStream` sub-interface, plus send-side methods `SendMarkAsync`, `SendXonAsync`, `SendXoffAsync`, `SendSetMediaDirectionAsync`. Polymorphic JSON via source-gen `ChanWebSocketJsonContext`. Binary audio path unchanged. Writes serialized through a `SemaphoreSlim` so audio and control frames coexist safely on one WebSocket.
- **VoiceAI — Cartesia** (STT + TTS): `src/Verbara.Sdk.VoiceAi.Stt/Cartesia/` (Ink-Whisper over WebSocket, streaming transcripts) and `src/Verbara.Sdk.VoiceAi.Tts/Cartesia/` (Sonic-3 at 40-90ms TTFA — the lowest in market as of 2026). Raw WS per ADR-0014. `AddCartesiaStt` + `AddCartesiaTts` DI extensions.
- **VoiceAI — AssemblyAI** (STT): `src/Verbara.Sdk.VoiceAi.Stt/AssemblyAi/`. Universal Streaming v3 protocol — fills the vacuum left by the discontinued official .NET SDK (April 2025). Parses `Turn` messages, ignores `Begin` / `Termination` lifecycle events. `AddAssemblyAi` DI extension.
- **VoiceAI — Speechmatics** (STT + TTS): `src/Verbara.Sdk.VoiceAi.Stt/Speechmatics/` (Realtime v2 WebSocket — sub-150ms, 55+ languages) and `src/Verbara.Sdk.VoiceAi.Tts/Speechmatics/` (REST synthesis — ~27× cheaper than ElevenLabs). Opens the enterprise price-sensitive segment. `AddSpeechmaticsStt` + `AddSpeechmaticsTts` DI extensions.
- **`.github/workflows/publish.yml`**: automated nuget.org release on `v*` tag push. Builds Release, packs all shipping projects, runs `dotnet nuget push ... --skip-duplicate` with `NUGET_API_KEY` secret. Concurrency-guarded per tag. Closes the manual-publish exposure risk documented in v1.11.1. `CLAUDE.md`'s claim about CI-driven releases is now accurate.
- **`Verbara.Sdk.Push.Nats`** meter enrolled in `AsteriskTelemetry.MeterNames` (14 meters total; `MeterNames_ShouldContainAllPackages` assertion updated accordingly).

### Documentation

- **9 retrospective ADRs — 0016 through 0024** — backfills the load-bearing decisions identified in the v1.11.1 product alignment audit §4. ADR-0016 VoiceAi `ProviderName` virtual override (92× speedup); ADR-0017 AudioSocket codec negotiation; ADR-0018 Sessions soft-TTL reconciliation (not native Redis/Postgres TTL); ADR-0019 Push bus `TraceContext` ambient capture at publish time; ADR-0020 Webhook delivery retry-only without durable DLQ; ADR-0021 AMI heartbeat strategy (30 s / 10 s, on by default); ADR-0022 Activity `CancelAsync()` as first-class alongside `CancellationToken`; ADR-0023 PublicAPI tracker adoption across all 24 packages; ADR-0024 `BannedSymbols.txt` as build-time AOT policy. Catalog grows 15 → 24.
- **`docs/research/2026-04-19-v1.12.0-product-opportunities.md`** — three-angle investigation (internal codebase + deferred work + external market) that reframed v1.12 from housekeeping to strategic release. Convergence on `chan_websocket` across all three angles was the strongest signal.
- **`docs/plans/active/2026-04-19-v1.12.0-scope.md`** — four-tier execution plan with acceptance criteria.
- **`docs/research/2026-04-19-otel-sip-semantic-conventions.md`** — draft OpenTelemetry semantic conventions for SIP / Asterisk telephony. Proposes attribute names (`sip.call_id`, `sip.response_code`, `asterisk.channel.id`, `call.direction`, `call.state`, `voiceai.provider`, etc.) grounded in the 9 ActivitySources + 14 Meters the SDK already ships. Addresses the unresolved `open-telemetry/opentelemetry-specification#2517`. Code-side alignment (emit the proposed attribute names) is deferred to v1.13 after field validation.

### Scope clarifications (from v1.11.1 planning)

Two items originally scoped for v1.12.0 were found to be **already shipped pre-v1.12** during Week 1 kickoff and removed from scope:

- ARI exception context mapping (`AriNotFoundException` / `AriConflictException` with resource name + id) — shipped in v1.6.0 Sprint 1 (task B1). `AriHttpExtensions.EnsureAriSuccessAsync(resource, id)` + `AriResourceErrorContextTests` already present.
- New AMI events for Asterisk 22/23 (`ChannelTalkingStartEvent`, `ChannelTalkingStopEvent`, `BridgeVideoSourceUpdateEvent`, `ApplicationRegisteredEvent`, `ApplicationUnregisteredEvent`, `QueueMemberEvent.Logintime`) — all shipped in earlier cycles (`PublicAPI.Shipped.txt` lines 1843-2006).

### Notes

- 0 build warnings, 0 trim warnings across all 24 NuGet packages. Native AOT clean.
- Unit tests 2,637 → 2,703 (+66: +20 chan_websocket, +19 ARI outbound, +6 Cartesia, +4 AssemblyAi, +7 Speechmatics, +10 NATS). Two Cartesia-provider abort-path tests `[Fact(Skip=)]` due to HttpListener fake-server hang — tracked for v1.12.1; production path against real Cartesia endpoint not observed to hang.
- 15 ADRs → 24 ADRs.
- First release that will flow through `.github/workflows/publish.yml` rather than manual `dotnet nuget push`.

## [1.11.1] - 2026-04-19

### Performance

- **AMI event parser** — Fast-path length check on `Output` header accumulation in `AmiProtocolReader`. Restores ~35 ns of the v1.0 → v1.11 regression in `ParseSingleEvent`; `key.Length == 6` short-circuit lets 99%+ of non-`Output` keys skip the `Equals("Output", OrdinalIgnoreCase)` compare. Throughput 1.53M → 1.62M events/sec single-thread (AMD Ryzen 9 9900X, .NET 10.0.6). 633 AMI unit tests unchanged. ([41fff67](https://github.com/verbara/Verbara.Sdk/commit/41fff67))

### Documentation

- **ADR-0013** — `ISessionHandler` as the VoiceAi dispatch seam. Captures why turn-based (`VoiceAiPipeline`) and streaming (`OpenAiRealtimeBridge`) both implement a single-method interface and why consumers swap by DI registration alone.
- **ADR-0014** — Raw HTTP / `ClientWebSocket` for VoiceAi providers. Captures why every STT + TTS provider is hand-rolled against the vendor's public API instead of depending on official vendor SDKs (AOT incompatibility).
- **ADR-0015** — AMI string interning pool (FNV-1a, 2048 buckets). Captures why the 344-LOC pool in `AmiStringPool` is load-bearing at 100K+ events/s workloads and why alternatives (`ConcurrentDictionary`, `FrozenDictionary`, `string.Intern`) are inadequate for UTF-8-span lookup.
- **Product alignment audit** — `docs/research/2026-04-19-product-alignment-audit.md` reconciles the 12 accepted ADRs, 4 archived plans, and 6 archived specs against the v1.11.0 product state. Confirms `api-completeness-plan.md` is legitimately closed: 148/152 AMI (97%) + 94/98 ARI (96%) reflect an intentional scope decision, not abandoned work. Documents 12 further load-bearing decisions as ADR candidates for future releases.

### Notes

- No API changes. No breaking changes. 0-warning build preserved across all 23 NuGet packages.
- 12 ADRs → 15 ADRs in `docs/decisions/`.

## [1.11.0] - 2026-04-18

### Added

- **`Verbara.Sdk.OpenTelemetry`** (new MIT package): batteries-included OpenTelemetry wiring. `services.AddAsteriskOpenTelemetry(b => b.WithAllSources().WithPrometheusExporter().WithOtlpExporter(...))` enrolls every `AsteriskTelemetry.ActivitySourceNames` + `MeterNames` and attaches Console / OTLP / Prometheus exporters. `ConfigureTracing` / `ConfigureMetrics` escape hatches give direct access to the underlying `TracerProviderBuilder` / `MeterProviderBuilder` for samplers, views, and custom processors. Uses OpenTelemetry 1.15.2 (avoids 1.10.x vulnerability).
- **`Verbara.Sdk.Push.Webhooks`** (new MIT package): outbound HTTP webhook delivery consuming the Push bus. `services.AddAsteriskPush().AddAsteriskPushWebhooks(opts => ...)` registers `IWebhookSubscriptionStore` (in-memory default), `IWebhookSigner` (HMAC-SHA256 default), `IWebhookPayloadSerializer` (UTF-8 JSON envelope, AOT-safe), and a `WebhookDeliveryService` `BackgroundService`. Per-delivery HMAC-SHA256 signature in `X-Signature` header, exponential retry capped at `MaxDelay`, trace-context propagation via `traceparent`, per-subscription `MaxRetries`/`Headers` overrides, dead-letter metrics. Meter `Verbara.Sdk.Push.Webhooks` (enrolled in `AsteriskTelemetry.MeterNames`): counters `deliveries.succeeded`, `deliveries.failed`, `deliveries.retried`, `deliveries.dead_letter`.
- **Contact-center activities** (in `Verbara.Sdk.Activities`): four new supervisor/transfer primitives.
  - `AttendedTransferActivity` — wraps AMI `Atxfer` via a new `AmiActivityBase` (takes `IAmiConnection` instead of `IAgiChannel`); required when the supervisor operates outside a live AGI context.
  - `ChanSpyActivity` — AGI `ChanSpy` application with `ChanSpyMode` enum (`Both`, `SpyOnly`, `WhisperOnly`, `Coach`) plus free-form `Options` string for the full flag set.
  - `BargeActivity` — AGI `ChanSpy` with the `B` (barge) flag; supervisor joins as audible third party.
  - `SnoopActivity` — ARI snoop channel creation via `IAriClient.Channels.SnoopAsync`; exposes the resulting snoop channel via `SnoopChannel` property.
- **`Verbara.Sdk.Sessions.Redis`** (new MIT package): `RedisSessionStore : SessionStoreBase` promoted from the prior spike. Fluent `UseRedis(...)` extension with three overloads — `Action<RedisSessionStoreOptions>`, pre-built `IConnectionMultiplexer`, and raw connection string. Data layout: one JSON snapshot per session, secondary linked-id index, active set (cursor-scanned), completed sorted-set with TTL-driven eviction. Pipelined I/O via `CreateBatch()` + `Task.WhenAll(...).WaitAsync(ct)`. Cancellation honored at entry and around all batch awaits. AOT-safe (source-gen `SessionJsonContext`). Integration tests use Testcontainers (`redis:7-alpine`, no env-var dependency).
- **`Verbara.Sdk.Sessions.Postgres`** (new MIT package): `PostgresSessionStore : SessionStoreBase` using Npgsql 10 + Dapper + JSONB. Fluent `UsePostgres(...)` extension with the same three overloads as Redis. UPSERT via `INSERT ... ON CONFLICT (session_id) DO UPDATE`. `SaveBatchAsync` in a transaction with rollback. Partial index `ix_asterisk_sessions_active` backs `GetActiveAsync`. Identifier validation (`TableName`, `SchemaName`) at resolve time against `^[A-Za-z_][A-Za-z0-9_]*$` via `AddOptions<T>().Validate`. Migration SQL (`001_create_sessions_table.sql`) ships in the `.nupkg` at `contentFiles/any/any/Migrations/`.
- **`Verbara.Sdk.Sessions.ISessionStore`** interface: additive companion to `SessionStoreBase` — enables NSubstitute mocking in tests and supports factory-based DI registration. `SessionStoreBase` now declares `: ISessionStore`; zero breaking changes for existing consumers.
- **`Verbara.Sdk.Sessions.Extensions.ISessionsBuilder`** fluent-builder interface: entry point for backend-specific registration (`UseInMemory`, `UseRedis`, `UsePostgres`). Exposed by two new overloads in `Verbara.Sdk.Hosting`: `AddAsteriskSessionsBuilder(...)` and `AddAsteriskSessionsMultiServerBuilder(...)`. The existing `AddAsteriskSessions` / `AddAsteriskSessionsMultiServer` methods still return `IServiceCollection` — consumers opt into the builder at their own pace.
- **`docs/guides/session-store-backends.md`**: decision guide, registration patterns, data layout, identifier-safety notes, benchmark reference.
- **README:** CI + AOT Trim workflow badges, NuGet download badge, Native AOT badge; `## Documentation` table of contents linking guides/benchmarks/technical+commercial READMEs/CHANGELOG/CONTRIBUTING/SECURITY; **Session Store Backends** subsection in the Packages table.
- **README Quick Start:** 10-line "First contact" preamble showing a minimal `AddAsterisk` snippet and a pointer to `Examples/BasicAmiExample/`.
- **`.github/dependabot.yml`:** daily NuGet updates (grouped: Microsoft.Extensions, test stack, analyzers) + weekly github-actions updates.
- **`.github/workflows/codeql.yml`:** CodeQL C# analysis on push + PR + weekly Sunday cron with `security-extended,security-and-quality` query suites.
- **`tools/install-hooks.sh`:** one-time installer for a local `pre-commit` hook that runs `claudelint` when `CLAUDE.md` or `.claude/` files are staged.

### Changed

- **`Verbara.Sdk.Sessions`:** `CallSessionSnapshot` + `SessionJsonContext` hoisted from the Redis spike into `src/Verbara.Sdk.Sessions/Serialization/` as `internal` — shared round-trip between Redis and Postgres backends. `InternalsVisibleTo` grants added for `Verbara.Sdk.Sessions.Redis`, `Verbara.Sdk.Sessions.Postgres`, and the matching test projects.

### Removed

- **`Tests/Verbara.Sdk.Redis.Spike`**: retired after migration to production package `Verbara.Sdk.Sessions.Redis`. Spike tests moved to `Tests/Verbara.Sdk.Sessions.Redis.Tests/` (integration-tagged) and `Tests/Verbara.Sdk.Sessions.Tests/SnapshotSerializationTests.cs` (unit). Latency smoke-test preserved with `[Trait("Category", "Benchmark")]` so CI integration filters can exclude it.
- **`Tests/Verbara.Sdk.Redis.Spike.Aot`**: orphaned AOT smoke-check for the retired spike. Production `Verbara.Sdk.Sessions.Redis` + `Verbara.Sdk.Sessions.Postgres` are covered by the repo-wide AOT Trim workflow (`<IsAotCompatible>true</IsAotCompatible>` inherited from `Directory.Build.props`).

### Notes

- No breaking changes. All shipped API surfaces from v1.10.2 remain intact; new features are additive. `AddAsteriskSessions` continues to return `IServiceCollection`; consumers wanting fluent-builder access call `AddAsteriskSessionsBuilder` instead.
- Dapper's runtime IL emit is AOT-safe in .NET 10 under current toolchain; verified by the AOT Trim workflow.

---

## [1.10.2] - 2026-04-18

### Fixed

- **Push:** `RxPushEventBus.PublishAsync` now captures the ambient W3C traceparent from `Activity.Current` into `PushEventMetadata.TraceContext` when the publisher has not already set it. Previously the `ExecutionContext` flow was broken at the bus's internal `Channel` boundary (the dispatch loop runs under a `Task.Run` started at construction time), causing downstream transports — SSE endpoints and `Verbara.Sdk.Pro.Push` backplanes — to see a null trace context and start receiver spans as new trace roots. The capture is guarded (`TraceContext: null` only) so publishers remain free to override the trace context explicitly.

### Notes

- Source- and binary-compatible with v1.10.1. Transparent behaviour change that only activates when an `Activity` is live at publish time.

---

## [1.10.1] - 2026-04-18

### Added

- **Push:** `PushEventMetadata.TraceContext` — optional `string?` parameter carrying a W3C traceparent (`00-{trace-id}-{span-id}-{flags}`) for cross-boundary distributed tracing. When present, transports crossing process/network boundaries (SSE endpoints in `Verbara.Sdk.Push.AspNetCore`, backplane relays in `Verbara.Sdk.Pro.Push`) inject it into the wire envelope so downstream subscribers can continue the publisher's trace. Null default; older consumers safely ignore the unknown field. Establishes the pattern for future cross-boundary propagation (AMI/ARI, tracked in a separate spec).

### Notes

- Fully source- and binary-compatible with v1.10.0. Additive optional parameter on a positional record — existing call sites with 5 args continue to compile and bind unchanged.
- 19 packages on nuget.org. 0 build warnings, 0 trim warnings.

---

## [1.10.0] - 2026-04-17

### Added

- **VoiceAi:** `SpeechRecognizer.ProviderName` and `SpeechSynthesizer.ProviderName` virtual properties — stable, allocation-free identifiers for the underlying STT/TTS provider. Default implementation returns `GetType().Name` (backwards-compatible for out-of-tree subclasses). Overridden with literals in built-in providers: `"Deepgram"`, `"Google"`, `"Whisper"`, `"AzureWhisper"`, `"Azure"`, `"ElevenLabs"`, `"Fake"` (STT + TTS).

### Changed

- **VoiceAi:** `VoiceAiPipeline` hot path now reads `_stt.ProviderName` / `_tts.ProviderName` instead of calling `GetType().Name` on every utterance — removes per-utterance reflection from STT recognition and TTS synthesis activity tags.
- **PublicAPI:** Promoted `PublicAPI.Unshipped.txt` → `PublicAPI.Shipped.txt` for the six VoiceAi packages (`VoiceAi`, `VoiceAi.Stt`, `VoiceAi.Tts`, `VoiceAi.Testing`, `VoiceAi.OpenAiRealtime`, `VoiceAi.AudioSocket`). Consolidates the v1.9.0 telemetry stack (Metrics + HealthCheck + ActivitySource) along with the new `ProviderName` virtual property.

### Fixed

- **Tests:** `AsteriskTelemetryTests.ActivitySourceNames_ShouldContainAllPackages` / `MeterNames_ShouldContainAllPackages` — updated stale counts (6→9 and 7→12) to reflect the VoiceAi telemetry registrations added in v1.9.0.

### Notes

- Fully source- and binary-compatible with v1.9.0. Additive public API only.
- 19 packages on nuget.org. 0 build warnings, 0 trim warnings.

---

## [1.9.0] - 2026-04-17

### Added

- **VoiceAi telemetry — full stack in 5 packages:**
  - `VoiceAiMetrics`, `SpeechRecognitionMetrics`, `SpeechSynthesisMetrics`, `AudioSocketMetrics`, `OpenAiRealtimeMetrics` — counters, histograms, gauges per package (sessions started/completed/failed, transcription/synthesis latency, synthesis characters, session duration, bytes/frames).
  - `VoiceAiActivitySource`, `AudioSocketActivitySource`, `OpenAiRealtimeActivitySource` — distributed tracing for pipeline/session/recognition/synthesis spans.
  - Health checks: `VoiceAiHealthCheck`, `SttHealthCheck`, `TtsHealthCheck`, `AudioSocketHealthCheck`, `OpenAiRealtimeHealthCheck`.
- **Hosting:** `AsteriskTelemetry.ActivitySourceNames` count 6→9 and `MeterNames` count 7→12 to include VoiceAi/AudioSocket/OpenAiRealtime.

### Fixed

- **VoiceAi OpenAiRealtime:** Guard `SessionsCompleted` counter on failure path so the metric is not double-counted when a session throws.
- **VoiceAi AudioSocket:** Wire frame/byte counters inside `AudioSocketSession` for per-session I/O telemetry.
- **Ari:** `AriChannel.Creationtime` changed to `string?` (tolerant reader — some Asterisk versions omit the field).
- **Live:** `LiveMetrics` now uses a per-instance `Meter` with an explicit `<long>` gauge type so multiple hosts in the same process don't collide.
- **Packaging:** `CompatibilitySuppressions.xml` added in `Sdk` and `Ari` to accept accepted ABI shifts against the 1.5.3 baseline.

### Notes

- 19 packages on nuget.org. 0 build warnings, 0 trim warnings.
- Three Asterisk PBX integration tests explicitly skipped pending docker infra: Session `Local/s`, Session `Local/101`, LiveMetrics per-instance meter.

---

## [1.8.0] - 2026-04-13

### Added

- **NEW PACKAGE — `Verbara.Sdk.Push.AspNetCore` (MIT):** SSE endpoint extraction from downstream consumers. `AddAsteriskPushAspNetCore()` DI registration and `IEndpointRouteBuilder.MapPushEndpoints(prefix = "/api/v1/push")` extension wire up Server-Sent Events delivery on top of `IPushEventBus`. Closes the v1.7+ deferred extraction.
- **Push:** Hierarchical topic routing primitives in the `Verbara.Sdk.Push.Topics` namespace.
  - `TopicName` value object (segmented topic identifiers).
  - `TopicPattern` with single-segment (`*`) and multi-segment (`**`) wildcards plus `{self}` placeholder resolution against the current subscriber.
  - `ITopicRegistry` / `TopicRegistry` for mapping event types to topic templates.
- **Push:** Subscription authorization in the new `Verbara.Sdk.Push.Authz` namespace — `ISubscriptionAuthorizer`, `AuthorizationResult` (`Allow()` / `Deny(reason)`), `ITopicPermissionMap`, and `AllowAllSubscriptionAuthorizer` default.
- **Push:** New `PushEventMetadata.TopicPath` and `SubscriberContext.RequestedTopicPattern` fields enable topic-aware routing without breaking the existing constructor signature (additional parameters default to `null`).
- **Hosting:** `AddAsteriskPush()` now also registers `ITopicRegistry` (singleton) and `ISubscriptionAuthorizer` (singleton, defaults to `AllowAllSubscriptionAuthorizer`).

### Changed

- **Push:** `DefaultDeliveryFilter.IsDeliverableToSubscriber` now applies optional topic pattern matching when the subscriber declares `RequestedTopicPattern` and the event carries `TopicPath`. Backwards-compatible: subscribers/events without these fields behave as before.

### Notes

- 19 packages on nuget.org (was 18 in v1.7.0; the new package is `Verbara.Sdk.Push.AspNetCore`).
- 0 build warnings, 0 trim warnings, all unit tests pass.
- `PublicAPI.Shipped.txt` finalized for `Verbara.Sdk.Push`, `Verbara.Sdk.Push.AspNetCore`, `Verbara.Sdk.Hosting`, `Verbara.Sdk.Sessions`, and `Verbara.Sdk.Live` (the latter three promote leftover entries from v1.5.x and v1.7.0 that were never moved out of Unshipped at release time).

---

## [1.7.0] - 2026-04-13

### Added

- **Sessions:** `AgentSession` + `AgentSessionTracker` — per-agent state with rolling statistics (calls handled, talk/hold/wrap-up time, idle), driven by `ICallSessionManager.Events`. New `AgentSessionStateChanged` domain event.
- **Sessions:** `QueueSession` + `QueueSessionTracker` — aggregate queue SLA using the previously-defined-but-unused `SessionOptions.SlaThreshold` (20s) and `.QueueMetricsWindow` (30m).
- **Sessions:** `SessionReconciliationService` (`IHostedService` with `PeriodicTimer`) — drives the previously-orphaned `SessionReconciler.TryMarkOrphaned` / `.TryMarkTimedOut` on a `SessionOptions.ReconciliationInterval` (30s) cadence.
- **Sessions:** `SessionOptions.WrapUpDuration` (default 30s).
- **Observability:** `ActivitySource`s for `Verbara.Sdk.Live`, `Verbara.Sdk.Sessions`, and `Verbara.Sdk.Push` (now 6/6 core packages).
- **Observability:** `IHealthCheck` for Live, Sessions, and Push (now 6/6 core packages, auto-registered in `AddAsterisk()` / `AddSessionsCore()` / `AddAsteriskPush()`).
- **Hosting:** `AsteriskTelemetry` static helper exposes `ActivitySourceNames[]` (6) and `MeterNames[]` (7) — discoverability without coupling to OpenTelemetry.

### Fixed

- **Sessions:** `CallSessionManager.PersistAsync` now uses the stored shutdown token instead of `CancellationToken.None`, enabling graceful shutdown.

---

## [1.6.0] - 2026-04-13

### Added

- **NEW PACKAGE — `Verbara.Sdk.Push` (MIT):** Domain-layer push event bus with `IPushEventBus` (Rx-based default), `PushEvent` base record + `PushEventMetadata`, `IEventDeliveryFilter` / `DefaultDeliveryFilter`, `ISubscriptionRegistry` / `InMemorySubscriptionRegistry`, `PushMetrics`, and `BackpressureStrategy` (`DropOldest`/`DropNewest`/`Block`).

### Fixed

- **ARI:** Tightened exception scopes during event enrichment so a single bad event no longer kills the stream.
- **Config:** `#include` directives now resolve relative to the current file's directory.
- **AMI:** Restored `EventsDropped` counter regression coverage.

---

## [1.5.3] - 2026-03-30

### Fixed

- **Hosting:** Added `AriAudioHostedService` to start/stop ARI audio servers (`AudioSocketServer`, `WebSocketAudioServer`) automatically with the application host — without this, `ExternalMedia` channels could not connect because TCP listeners were never opened

---

## [1.5.2] - 2026-03-30

### Fixed

- **Hosting:** Registered `AgiHostedService` in DI so the FastAGI server starts automatically with the application host
- **Hosting:** Added `AriConnectionHostedService` to connect/disconnect the ARI WebSocket client automatically with the application host

---

## [1.5.1] - 2026-03-26

### Fixed

- **VoiceAi:** Fixed `CancellationTokenSource` leak in `VoiceAiPipeline.DisposeAsync` — `_ttsCts` was not disposed
- **VoiceAi:** Fixed `ContinueWith` in `VoiceAiSessionBroker` to use `TaskScheduler.Default`, preventing synchronization context capture

### Improved

- **Build:** Added SourceLink, deterministic builds, and PackageValidation baseline (v1.5.0)
- **Build:** Added code quality analyzers — Meziantou, IDisposableAnalyzers, Threading Analyzers (Layers 1-3)
- **Build:** Populated `PublicAPI.Shipped.txt` for all 17 packages (API surface tracking)
- **Tests:** 1,430 unit tests (+364 since v1.5.0) — all assemblies at 82%+ coverage
  - Ari: 306 → 357 (AudioSocketServer, WebSocketAudioSession, event parse, metrics)
  - Ami: 82%, Agi: 86%, Live: 81.6%, Ari: ~83%

### Changed

- **Repo:** PbxAdmin moved to standalone repository (`Verbara.Sdk.PbxAdmin`)

---

## [1.5.0] - 2026-03-24

### Added

- **AMI:** `Context` and `Priority` fields on `ListDialplanEvent`; `Context` filter on `ShowDialplanAction`
- **AMI:** Accumulate multi-line `Output:` headers for Command responses
- **CI:** GitHub Actions pipeline with unit tests, AOT verification, and functional tests (Testcontainers)

### Fixed

- **AMI:** Fix `QueueManager.RemoveQueue` to properly clean up secondary indices

### Changed

- **Repo:** PbxAdmin moved to standalone repository ([Verbara.Sdk.PbxAdmin](https://github.com/verbara/Verbara.Sdk.PbxAdmin))

---

## [1.4.0] - 2026-03-22

### Added

- **AMI:** 11 new actions — `VoicemailRefresh`, `VoicemailUserStatus`, `PresenceState`, `PresenceStateList`, `QueueReload`, `QueueRule`, `DBGetTree`, `CoreShowChannelMap`, `Flash`, `DialplanExtensionAdd`, `DialplanExtensionRemove`
- **AMI:** 3 new response events — `QueueRuleEvent`, `QueueRuleListCompleteEvent`, `DbGetTreeResponseEvent`
- **AudioSocket:** 8 new high sample rate frame types for Asterisk 23 — `AudioSlin12` (12 kHz) through `AudioSlin192` (192 kHz)
- **AudioSocket:** `GetSampleRate()` and `IsAudio()` extension methods on `AudioSocketFrameType`
- **AudioSocket:** `WriteAudioAsync` overload accepting explicit `AudioSocketFrameType` for high-rate audio

### Compatibility

- AMI Action coverage: 150/152 (99%) of Asterisk 22-23 actions (remaining 2: DAHDI-specific)
- ARI endpoint coverage: 92/98 (94%)
- AudioSocket: full Asterisk 18-23 protocol support including high sample rate types

---

## [1.3.1] - 2026-03-22

### Added

- **ARI:** `SetEventFilterAsync` on Applications resource — filter WebSocket events per app (reduces traffic at scale)
- **ARI:** `GetStoredFileAsync` on Recordings resource — binary download of stored recordings (enables CallAnalytics transcription)
- **ARI:** `GenerateUserEventAsync` on AriClient — emit custom user events between Stasis apps

---

## [1.3.0] - 2026-03-22

### Added

- **ARI:** New `AriAsteriskResource` — 16 endpoints for system info, modules, logging, config, and global variables
- **ARI:** New `AriMailboxesResource` — 4 endpoints for mailbox state management (list, get, update, delete)
- **ARI:** 8 new `AriChannelsResource` endpoints — `Move`, `Dial`, `GetRtpStatistics`, `Silence/StopSilence`, `StartMoh/StopMoh`, `StopRing`
- **ARI:** 5 new `AriBridgesResource` endpoints — `CreateWithId`, `SetVideoSource`, `ClearVideoSource`, `StartMoh`, `StopMoh`
- **ARI:** 8 new `AriRecordingsResource` endpoints — `ListStored`, `GetStored`, `CopyStored`, `Cancel`, `Pause/Unpause`, `Mute/Unmute`
- **ARI:** 2 new `AriApplicationsResource` endpoints — `Subscribe`, `Unsubscribe` event sources
- **ARI:** 3 new `AriEndpointsResource` endpoints — `ListByTech`, `SendMessage`, `SendMessageToEndpoint`
- **ARI:** 11 new models — `AriAsteriskInfo`, `AriBuildInfo`, `AriSystemInfo`, `AriConfigInfo`, `AriStatusInfo`, `AriAsteriskPing`, `AriLogChannel`, `AriModule`, `AriMailbox`, `AriConfigTuple`, `AriRtpStats`
- **ARI:** `IAriClient` extended with `Asterisk` and `Mailboxes` resource properties

### Compatibility

- ARI endpoint coverage: ~94/98 (96%) of Asterisk 22-23 endpoints
- AMI Action coverage: 139/152 (91%)

---

## [1.2.0] - 2026-03-22

### Added

- **AMI:** 11 PJSIP management actions — `PJSIPShowAors`, `PJSIPShowAuths`, `PJSIPShowRegistrationsInbound`, `PJSIPShowRegistrationsOutbound`, `PJSIPShowResourceLists`, `PJSIPShowSubscriptionsInbound`, `PJSIPShowSubscriptionsOutbound`, `PJSIPRegister`, `PJSIPUnregister`, `PJSIPQualify`, `PJSIPHangup`
- **AMI:** 7 bridge management actions — `BridgeDestroy`, `BridgeInfo`, `BridgeKick`, `BridgeList`, `BridgeTechnologyList`, `BridgeTechnologySuspend`, `BridgeTechnologyUnsuspend`
- **AMI:** 2 transfer actions — `BlindTransfer`, `CancelAtxfer`
- **AMI:** 6 new response events for event-generating actions (`BridgeListItem`, `BridgeListComplete`, `BridgeTechnologyListItem`, `BridgeTechnologyListComplete`, `ResourceListDetailComplete`, `SubscriptionsComplete`)

### Compatibility

- AMI Actions coverage: 139/152 (91%) of Asterisk 22-23 actions

---

## [1.1.0] - 2026-03-22

### Added

- **AMI:** 3 new actions for Asterisk 20+ compatibility (`PJSIPShowContacts`, `PJSIPShowEndpoint`, `PJSIPShowRegistrationInboundContactStatuses`)
- **ARI:** `AriBridgesResource` — bridge management operations (create, addChannel, removeChannel, startMoh, stopMoh, record)
- **ARI:** Extended `IAriClient` with `Bridges` property for ARI bridge operations

### Fixed

- **AMI:** Complete queue event fields (`QueueEntryEvent`, `QueueMemberStatusEvent`, `QueueMemberPauseEvent`, `PeerEntryEvent`) for Asterisk 18-23 compatibility
- **Live:** Use `Location` field for queue member interface on Asterisk 22+ (falls back to `StateInterface`)

### Compatibility

- Tested with Asterisk 18, 20, 22, and 23

---

## [1.0.0] - 2026-03-21

First stable release of Verbara.Sdk — a .NET 10 Native AOT SDK for Asterisk PBX.

**API Stability:** API is frozen as of v1.0.0. Semantic versioning applies — no breaking changes in 1.x releases.

### Core SDK (9 packages)

- **Verbara.Sdk** — Core interfaces, base types, enums, and attributes shared across all layers
- **Verbara.Sdk.Ami** — AMI client with 115 actions, 249 events, and 17 typed responses. Zero-copy TCP parsing via `System.IO.Pipelines`. MD5 challenge-response authentication. Auto-reconnection with exponential backoff. Configurable heartbeat monitoring. Source-generated action serialization and event deserialization (zero reflection).
- **Verbara.Sdk.Agi** — FastAGI server with 54 commands and pluggable script mapping strategies (`SimpleMappingStrategy`). Per-connection timeout, status 511 hangup detection, and `AgiMetrics` instrumentation.
- **Verbara.Sdk.Ari** — ARI REST + WebSocket client with 8 resource APIs (channels, bridges, playbacks, recordings, endpoints, applications, sounds, device states). Domain exceptions for HTTP error mapping. WebSocket reconnect with exponential backoff. Source-generated JSON serialization via `AriJsonContext`.
- **Verbara.Sdk.Live** — Real-time in-memory tracking of channels, queues, agents, and conference rooms from AMI events. Secondary indices for O(1) lookups by name. Observable gauges and event counters via `System.Diagnostics.Metrics`.
- **Verbara.Sdk.Activities** — High-level telephony operations (Dial, Hold, Transfer, Park, Bridge, Conference) modeled as async state machines with `IObservable<ActivityStatus>` tracking. Real cancellation support, re-entrance guards, and channel variable capture.
- **Verbara.Sdk.Sessions** — Session Engine: AMI event correlation into unified call sessions using LinkedId grouping. State-machine lifecycle (Ringing, Answered, OnHold, Transferred, Completed), domain events (`SessionStarted`, `SessionEnded`, `SessionStateChanged`), automatic orphan detection via `SessionReconciler`, and pluggable extension points (`ISessionEnricher`, `ISessionPolicy`, `ISessionEventHandler`).
- **Verbara.Sdk.Config** — Asterisk `.conf` file parser including `extensions.conf` dialplan support. Quote-aware comment stripping.
- **Verbara.Sdk.Hosting** — DI registration via `AddAsterisk()` with AOT-safe options validation. `IHostedService` lifecycle for AMI and Live API. `IHealthCheck` for AMI connection state. Meta-package referencing all core sub-packages.

### Voice AI (7 packages)

- **Verbara.Sdk.Audio** — Pure C# polyphase FIR resampler with 12 pre-computed rate pairs (8 kHz ↔ 16 kHz ↔ 24 kHz ↔ 48 kHz). Zero-alloc output buffers, PCM16 processing, RMS energy measurement, and voice activity detection. Zero external dependencies.
- **Verbara.Sdk.VoiceAi** — Voice AI orchestration pipeline (`VoiceAiPipeline`). Dual-loop design: audio monitor + pipeline. VAD → STT → `IConversationHandler` → TTS with barge-in detection. `ISessionHandler` interchange point makes `VoiceAiPipeline` and `OpenAiRealtimeBridge` drop-in replacements for each other.
- **Verbara.Sdk.VoiceAi.AudioSocket** — AudioSocket server and client using `System.IO.Pipelines` for zero-copy bidirectional PCM streaming. `AudioSocketSession` handles bidirectional audio with backpressure. `AudioSocketClient` enables local testing without a live Asterisk instance.
- **Verbara.Sdk.VoiceAi.Stt** — Speech-to-text providers: Deepgram (WebSocket streaming, real-time), OpenAI Whisper (batch REST), Azure Whisper, and Google Speech (REST). DI registration via `AddDeepgramSpeechRecognizer()`, `AddWhisperSpeechRecognizer()`, `AddAzureWhisperSpeechRecognizer()`, `AddGoogleSpeechRecognizer()`.
- **Verbara.Sdk.VoiceAi.Tts** — Text-to-speech providers: ElevenLabs (WebSocket streaming, ultra-low-latency) and Azure TTS (REST). DI registration via `AddElevenLabsSpeechSynthesizer()`, `AddAzureTtsSpeechSynthesizer()`.
- **Verbara.Sdk.VoiceAi.OpenAiRealtime** — Bridges Asterisk AudioSocket directly to the OpenAI Realtime API, bypassing the STT+LLM+TTS chain entirely. Single persistent WebSocket with bidirectional PCM (resampled 8 kHz ↔ 24 kHz). Server-side VAD, function calling (`IRealtimeFunctionHandler`), and typed observable events (`RealtimeSpeechStartedEvent`, `RealtimeTranscriptEvent`, `RealtimeFunctionCalledEvent`).
- **Verbara.Sdk.VoiceAi.Testing** — Fake implementations (`FakeSpeechRecognizer`, `FakeSpeechSynthesizer`, `FakeConversationHandler`) for unit testing Voice AI pipelines without real API calls.

### Key Properties

- **.NET 10 Native AOT** — Zero runtime reflection, 0 trim warnings
- **Source generators** — 4 compile-time generators for AOT-safe AMI serialization (`ActionSerializerGenerator`, `EventDeserializerGenerator`, `EventRegistryGenerator`, `ResponseDeserializerGenerator`)
- **System.IO.Pipelines** — Zero-copy TCP parsing with backpressure for AMI, AGI, and AudioSocket transports
- **System.Threading.Channels** — Async event pump with configurable capacity and drop metrics
- **System.Reactive** — Observable state machines in Live, Activities, and Session layers
- **Multi-server support** — `IAmiConnectionFactory` + `AsteriskServerPool` for federated N-server deployments with agent routing
- **Observability** — `System.Diagnostics.Metrics` counters, histograms, and observable gauges in `AmiMetrics` and `LiveMetrics`; `IHealthCheck` integration
- **Reconnection** — Exponential backoff with configurable max attempts for AMI and ARI WebSocket connections
- **Thread safety** — `ConcurrentDictionary` for all entity collections, per-entity `Lock` for atomic property updates, copy-on-write volatile arrays for zero-alloc observer dispatch
- **878 unit tests, 25 integration tests, 15 benchmarks**
- **14 standalone examples** covering every SDK layer, including a full Blazor Server PBX administration panel

### Requirements

- .NET 10.0.100 or later
- Asterisk 13+ (tested through Asterisk 21.x LTS)

## v1.5.0 (2026-03-24)

### AMI
- Add `Context` and `Priority` properties to `ListDialplanEvent`
- Add optional `Context` filter to `ShowDialplanAction`
- Fix: accumulate `Output:` headers for AMI Command responses
- Add `AddDelete(section, key, value)` overload to `UpdateConfigAction`

### Live
- Add `QueueManager.RemoveQueue()` for runtime queue removal
- Fix: show logged-off agents in queue member listing
- Fix: allow file-mode config writes for queue sync

### Notes
- PbxAdmin example has been moved to its own repository: [Verbara.Sdk.PbxAdmin](https://github.com/verbara/Verbara.Sdk.PbxAdmin)
