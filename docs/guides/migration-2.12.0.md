# Upgrading from 2.11.x to 2.12.0

This is the one migration guide for 2.12.0. It has one section per change a reader may have to act on, and says who
each one reaches and what to do. The [CHANGELOG](../../CHANGELOG.md) has the full entry for each.

| Package | Change | Kind |
|---|---|---|
| `Verbara.Sdk.Live` | [The MeetMe names of the conference table are removed](#the-meetme-names-of-the-conference-table-are-removed) | removed types and member, BREAKING |
| `Verbara.Sdk.Live` | [`ConferenceManager` is sealed](#conferencemanager-is-sealed) (and `ConferenceRoom`, `ConferenceUser`) | sealed classes, BREAKING |
| `Verbara.Sdk.Sessions` | [`CallFailedEvent` is removed](#callfailedevent-is-removed) | removed type, BREAKING |
| `Verbara.Sdk.Activities` | [`MeetmeActivity` is deprecated for `ConfBridgeActivity`](#vsdk0010) | deprecated type (`VSDK0010` warning) |
| `Verbara.Sdk.Live` | [A participant relieved by an `INVITE` with `Replaces` leaves its room at its `Hangup`](#a-participant-relieved-by-an-invite-with-replaces-leaves-its-room-at-its-hangup) | new event, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Live` | [A Live load's notifications can arrive off the caller's context](#a-live-loads-notifications-can-arrive-off-the-callers-context) (and a blocked caller no longer hangs) | fix, behaviour (no compiler error) |
| `Verbara.Sdk.Ami` | [An AMI header line too long for Asterisk, or holding a NUL, is refused before it is sent](#an-ami-header-line-too-long-for-asterisk-or-holding-a-nul-is-refused-before-it-is-sent) | new exception, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Ami` | [An AMI action with more than 128 header lines is refused before it is sent](#an-ami-action-with-more-than-128-header-lines-is-refused-before-it-is-sent) | new exception, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Ami` | [A connect to a peer that is not AMI fails at its first line](#a-connect-to-a-peer-that-is-not-ami-fails-at-its-first-line) (and a blocked caller no longer hangs) | exception type, timing, fix, BREAKING (no compiler error) |
| `Verbara.Sdk`, `Verbara.Sdk.Ami` | [An AMI connection tells you which session it is on](#an-ami-connection-tells-you-which-session-it-is-on) | new member, additive (no action unless you wrap `IAmiConnection`) |
| `Verbara.Sdk.Ari` | [An ARI connect after a loss does not wait for the lost connection's events](#an-ari-connect-after-a-loss-does-not-wait-for-the-lost-connections-events) | behaviour, timing, BREAKING (no compiler error) |
| `Verbara.Sdk.Ari` | [An ARI client has one connection at a time](#an-ari-client-has-one-connection-at-a-time) | new exception, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Ari` | [A connect you end early throws, and so does one on a disposed ARI client](#a-connect-you-end-early-throws-and-so-does-one-on-a-disposed-ari-client) | exception type, behaviour (no compiler error) |
| `Verbara.Sdk.Ari` | [Every ending of an ARI client waits for the event being handled](#every-ending-of-an-ari-client-waits-for-the-event-being-handled) | behaviour, timing (no compiler error) |
| `Verbara.Sdk.Ari` | [Do not count on the thread that completes an ARI sequence on a disposal](#do-not-count-on-the-thread-that-completes-an-ari-sequence-on-a-disposal) | behaviour (no compiler error) |
| `Verbara.Sdk`, `Verbara.Sdk.Agi`, `Verbara.Sdk.Activities` | [`ExecAsync` returns the application's value, and a missing application throws](#execasync-returns-the-applications-value-and-a-missing-application-throws) | return type, new exception, behaviour, BREAKING |
| `Verbara.Sdk`, `Verbara.Sdk.Agi` | [Value reads return a value holding line feeds whole; raw `SendCommandAsync` still stops on one](#value-reads-return-a-value-holding-line-feeds-whole-raw-sendcommandasync-still-stops-on-one) | wire, new exception, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk`, `Verbara.Sdk.Agi` | [Asterisk's `HANGUP` notice is no longer read as a reply](#asterisks-hangup-notice-is-no-longer-read-as-a-reply) | new member, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk`, `Verbara.Sdk.Agi` | [`StreamFileAsync` returns `'\0'` when no key stopped the file](#streamfileasync-returns-0-when-no-key-stopped-the-file) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk`, `Verbara.Sdk.Agi` | [`GetDataAsync` returns the digits and whether the read timed out](#getdataasync-returns-the-digits-and-whether-the-read-timed-out) | return type, new exception, behaviour, BREAKING |
| `Verbara.Sdk`, `Verbara.Sdk.Agi` | [Digits, text and speech reads are fenced, and text and speech have methods of their own](#digits-text-and-speech-reads-are-fenced-and-text-and-speech-have-methods-of-their-own) | wire, new members, new exception, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk`, `Verbara.Sdk.Agi`, `Verbara.Sdk.Activities` | [`GetVariableAsync` returns `null` for a variable with no value](#getvariableasync-returns-null-for-a-variable-with-no-value) | nullable return, behaviour, BREAKING (nullable warnings only) |
| `Verbara.Sdk`, `Verbara.Sdk.Agi` | [`SetVariableAsync` quotes and escapes the name and value for you](#setvariableasync-quotes-and-escapes-the-name-and-value-for-you) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk`, `Verbara.Sdk.Agi` | [Every AGI command sends your text quoted and escaped](#every-agi-command-sends-your-text-quoted-and-escaped) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk`, `Verbara.Sdk.Agi`, `Verbara.Sdk.Activities` | [AGI `EXEC` sends the application and its argument string quoted and escaped](#agi-exec-sends-the-application-and-its-argument-string-quoted-and-escaped) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Agi` | [An AGI environment block Asterisk would not write is refused](#an-agi-environment-block-asterisk-would-not-write-is-refused) | behaviour, new exception, BREAKING (no compiler error) |
| `Verbara.Sdk.Agi`, `Verbara.Sdk.Activities` | [AGI scripts and an activity's late endings leave the caller's context](#agi-scripts-and-an-activitys-late-endings-leave-the-callers-context) (and a blocked caller no longer hangs) | fix, behaviour (no compiler error) |
| `Verbara.Sdk.Agi` | [Starting a FastAGI server that already runs changes nothing](#starting-a-fastagi-server-that-already-runs-changes-nothing) | fix, behaviour (no compiler error) |
| `Verbara.Sdk.Agi` | [A script's cancellation callback that throws no longer breaks the server's stop](#a-scripts-cancellation-callback-that-throws-no-longer-breaks-the-servers-stop) | fix, behaviour (no compiler error) |
| `Verbara.Sdk.Agi` | [A script's cancellation callback that throws no longer ends the process at the connection's time limit](#a-scripts-cancellation-callback-that-throws-no-longer-ends-the-process-at-the-connections-time-limit) | fix, behaviour (no compiler error) |
| `Verbara.Sdk.Activities` | [Nothing follows the `Cancelled` of an activity that was asked to stop](#nothing-follows-the-cancelled-of-an-activity-that-was-asked-to-stop) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Activities` | [An activity can be disposed while it runs, and more than once](#an-activity-can-be-disposed-while-it-runs-and-more-than-once) | fix, behaviour (no compiler error) |
| `Verbara.Sdk.VoiceAi.Stt` | [An unreadable Whisper, Azure Whisper or Google reply throws `SpeechProviderFailureException`](#an-unreadable-whisper-azure-whisper-or-google-reply-throws-speechproviderfailureexception) | exception type, BREAKING (no compiler error) |
| `Verbara.Sdk.VoiceAi.Stt`, `Verbara.Sdk.VoiceAi.Tts`, `Verbara.Sdk.VoiceAi` | [A rejected or unanswered request to an HTTP speech provider throws `SpeechProviderFailureException`](#a-rejected-or-unanswered-request-to-an-http-speech-provider-throws-speechproviderfailureexception) | exception type, new enum value, BREAKING (no compiler error) |
| `Verbara.Sdk.VoiceAi.Stt`, `Verbara.Sdk.VoiceAi.OpenAiRealtime` | [A reply missing a field its contract requires is rejected](#a-reply-missing-a-field-its-contract-requires-is-rejected) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Resilience`, `Verbara.Sdk.Push.Webhooks` | [A probe whose circuit a failure re-opened is rejected](#a-probe-whose-circuit-a-failure-re-opened-is-rejected) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Resilience`, `Verbara.Sdk.Push.Webhooks` | [A failure that overlaps the taking of the probe re-opens the circuit](#a-failure-that-overlaps-the-taking-of-the-probe-re-opens-the-circuit) | behaviour, metric count, BREAKING (no compiler error) |
| `Verbara.Sdk.VoiceAi.AudioSocket`, `Verbara.Sdk.Ari` | [An AudioSocket session nobody serves is hung up](#an-audiosocket-session-nobody-serves-is-hung-up) | new options, behaviour (no compiler error) |
| `Verbara.Sdk.VoiceAi.AudioSocket` | [The Voice AI AudioSocket server's stop returns after every session's hangup](#the-voice-ai-audiosocket-servers-stop-returns-after-every-sessions-hangup) | behaviour, timing (no compiler error) |
| `Verbara.Sdk.VoiceAi.AudioSocket` | [A Voice AI AudioSocket session whose serving fails before it starts reading is released](#a-voice-ai-audiosocket-session-whose-serving-fails-before-it-starts-reading-is-released) | fix, behaviour (no compiler error) |
| `Verbara.Sdk.Agi`, `Verbara.Sdk.Ari`, `Verbara.Sdk.VoiceAi.AudioSocket` | [A host logger or metric listener that throws no longer stops an AGI, ARI or AudioSocket server](#a-host-logger-or-metric-listener-that-throws-no-longer-stops-an-agi-ari-or-audiosocket-server) | fix, behaviour (no compiler error) |
| `Verbara.Sdk.Live` | [The `live.server` span tag is removed](#the-liveserver-span-tag-is-removed) | span tag removed, BREAKING (no compiler error) |
| `Verbara.Sdk.Live` | [The conference subscriber-fault counter is renamed](#the-conference-subscriber-fault-counter-is-renamed) | meter instrument renamed, BREAKING (no compiler error) |
| `Verbara.Sdk.Sessions`, `Verbara.Sdk.Live` | [A successful attended transfer into a bridge returns the call to connected](#a-successful-attended-transfer-into-a-bridge-returns-the-call-to-connected) | new member, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Sessions` | [A connected inbound call ends on its caller's own hang-up cause](#a-connected-inbound-call-ends-on-its-callers-own-hang-up-cause) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Sessions` | [A call with two overlapping holds stays on hold until its last held channel is resumed](#a-call-with-two-overlapping-holds-stays-on-hold-until-its-last-held-channel-is-resumed) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Sessions` | [A held channel's hold ends at its hang-up while the call goes on](#a-held-channels-hold-ends-at-its-hang-up-while-the-call-goes-on) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Sessions` | [A caller who leaves a queue by its exit key ends the visit unanswered](#a-caller-who-leaves-a-queue-by-its-exit-key-ends-the-visit-unanswered) | new member, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Sessions` | [A call only the PBX answered is not connected](#a-call-only-the-pbx-answered-is-not-connected) | new member, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Sessions` | [An answered call whose hang-up reports no cause ends completed](#an-answered-call-whose-hang-up-reports-no-cause-ends-completed) | behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Sessions` | [A call whose other party leaves is left alone](#a-call-whose-other-party-leaves-is-left-alone) | new state, new event, new members, behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Sessions.Redis`, `Verbara.Sdk.Sessions.Postgres` | [A stored session that cannot be read is skipped by a list read and by the maintenance](#a-stored-session-that-cannot-be-read-is-skipped-by-a-list-read-and-by-the-maintenance) | behaviour (no compiler error) |
| `Verbara.Sdk.Sessions` | [A batch's later saves can start off the caller's context](#a-batchs-later-saves-can-start-off-the-callers-context) | behaviour (no compiler error) |
| `Verbara.Sdk.Sessions.Redis` | [In Redis, an older session's ending no longer hides the live session with the same `linkedid`](#in-redis-an-older-sessions-ending-no-longer-hides-the-live-session-with-the-same-linkedid) | fix, behaviour (no compiler error; every process needs 2.12.0) |
| `Verbara.Sdk.Sessions.Postgres` | [In Postgres, a batch save that fails throws the database's error](#in-postgres-a-batch-save-that-fails-throws-the-databases-error) | fix, exception type (no compiler error) |
| `Verbara.Sdk.Cluster.Primitives`, `Verbara.Sdk.Cluster.Postgres` | [`IDistributedLock` has a `TryReleaseAsync` that says whether it removed the lock](#idistributedlock-has-a-tryreleaseasync-that-says-whether-it-removed-the-lock) | new interface member, fix, BREAKING (only for your own `IDistributedLock`) |
| `Verbara.Sdk.Push.Nats` | [A stopping NATS bridge sends or reports the events it holds](#a-stopping-nats-bridge-sends-or-reports-the-events-it-holds) | fix, behaviour, timing (no compiler error) |
| `Verbara.Sdk.Data.Npgsql`, `Verbara.Sdk.Cluster.Postgres`, `Verbara.Sdk.Sessions.Postgres` | [Npgsql 10.0.4 or later](#npgsql-1004-or-later) | dependency floor (restore error on an older pin) |
| `Verbara.Sdk.Sessions.Redis` | [StackExchange.Redis 3.6.0 or later](#stackexchangeredis-360-or-later) (and `Microsoft.Extensions.*` 10.0.16) | security fix, dependency floor (restore error on an older pin), upstream behaviour |
| `Verbara.Sdk.Push.Nats` | [NATS.Client.Core 3.4.1 or later](#natsclientcore-341-or-later) | dependency floor (restore error on an older pin) |
| `Verbara.Sdk.OpenTelemetry` | [OpenTelemetry 1.22](#opentelemetry-122) | dependency floor (restore error on an older pin), upstream behaviour, BREAKING (no compiler error) |
| `Verbara.Sdk.Sessions.Postgres` | [Postgres migration 002](#postgres-migration-002) | new opt-in options, schema migration |

## Before you start: move every package at once

Move every `Verbara.Sdk.*` package to 2.12.0 together, then recompile. The packages are built and tested as one
release; a 2.11.x package loaded next to a 2.12.0 one is not a combination anything verifies.

## Deprecated surface removed

2.11.0 printed "Removed in Verbara.Sdk 2.12.0." in the warning of each symbol below, and linked the warning to its
id's heading in the 2.11.0 guide ([`VSDK0008`](migration-2.11.0.md#vsdk0008),
[`VSDK0009`](migration-2.11.0.md#vsdk0009)). Those symbols are gone. `VSDK0008` and `VSDK0009` are retired: nothing in
the SDK carries them any more, so a `NoWarn` or `#pragma warning disable` you kept for either suppresses nothing and
can be deleted.

A binary built against 2.11.x or earlier that names a removed symbol fails when it reaches it, with
`MissingMethodException` for the removed property and `TypeLoadException` for a removed type, until it is recompiled
against 2.12.0 and the use is moved as below.

### The MeetMe names of the conference table are removed

**What changed.** The five former names of the Live conference table are removed (marked with `VSDK0008` since
2.11.0). The table tracks ConfBridge, and since 2.11.0 it has had names that say so; the former names reached the same
objects. What each removed name is now:

| Removed name | Use instead |
|---|---|
| `VerbaraServer.MeetMe` | `VerbaraServer.Conferences`, the same instance it returned |
| `Verbara.Sdk.Live.MeetMe.MeetMeManager` | `Verbara.Sdk.Live.Conferences.ConferenceManager` |
| `Verbara.Sdk.Live.MeetMe.MeetMeRoom` | `Verbara.Sdk.Live.Conferences.ConferenceRoom` |
| `Verbara.Sdk.Live.MeetMe.MeetMeUser` | `Verbara.Sdk.Live.Conferences.ConferenceUser` |
| `Verbara.Sdk.Live.MeetMeUserState` | `Verbara.Sdk.Live.ConferenceUserState` (`Joined`, `Left`, same values) |

The namespace `Verbara.Sdk.Live.MeetMe` is gone with them. Nothing changes at run time for code that already uses the
conference names: the events, their order and the `[CONFERENCE]` log lines are what 2.11.0 produced. The conference
subscriber-fault counter is the one run-time name that changes, and has
[its own section](#the-conference-subscriber-fault-counter-is-renamed).

The differences 2.11.0 listed between the two sets of names still hold, and are now the only behaviour there is:
`ConferenceUserState` has no `Talking` (read `ConferenceUser.Talking`), `ConferenceRoom.Users` is a read-only view,
the `ConferenceUser` properties have no public setter, and neither type has a public constructor.

**Who is affected.** Code that names one of the five symbols. A read of `server.MeetMe` reports `CS1061`
(`'VerbaraServer' does not contain a definition for 'MeetMe'`); a fully qualified former type reports `CS0234`, and a
`using Verbara.Sdk.Live.MeetMe;` with an unqualified type reports `CS0234` on the directive and `CS0246` on the type.
Code that already moved to the conference names in 2.11.0 needs no change.

**What to do.** Move to the conference names. Before (2.11.x: warned `VSDK0008`; does not compile against 2.12.0):

<!-- skip-doc-snippet -->
```csharp
using Verbara.Sdk.Live.MeetMe;

server.MeetMe.UserJoined += (MeetMeRoom room, MeetMeUser user) => Console.WriteLine($"{user.Channel} joined {room.RoomNumber}");
var joined = server.MeetMe.GetRoom("100")?.Users.Values.Count(u => u.State == MeetMeUserState.Joined) ?? 0;
```

After:

```csharp
using Verbara.Sdk.Live;
using Verbara.Sdk.Live.Conferences;
using Verbara.Sdk.Live.Server;

static int Watch(VerbaraServer server)
{
    server.Conferences.UserJoined += (ConferenceRoom room, ConferenceUser user) =>
        Console.WriteLine($"{user.Channel} joined {room.RoomNumber}");
    return server.Conferences.GetRoom("100")?.Users.Values.Count(u => u.State == ConferenceUserState.Joined) ?? 0;
}
```

Code that wrote `MeetMeRoom.Users` or a `MeetMeUser` setter has no replacement: it changed the table without Live
knowing. To feed a table yourself, construct a `ConferenceManager` and call its `OnUserJoined`, `OnUserLeft` and
`OnConferenceEnded`.

### `ConferenceManager` is sealed

**What changed.** `ConferenceManager` is declared `sealed`. It has no virtual or protected member a derived class could
use, so a subclass could only add members of its own; its rooms and participants are created by the manager alone.

**Who is affected.** Code that declares a class deriving from `ConferenceManager`. It reports `CS0509`
(`'CustomConferences': cannot derive from sealed type 'ConferenceManager'`). A binary built against 2.11.x that holds
such a class fails with `TypeLoadException` when the class is loaded. Code that only constructs, subscribes to or calls
a `ConferenceManager` is not affected.

**What to do.** Compose instead of deriving: hold the manager, and put the members your subclass added on the type
that holds it, or on extension methods. Before (2.11.x; does not compile against 2.12.0):

<!-- skip-doc-snippet -->
```csharp
public sealed class CountingConferences(ILogger logger) : ConferenceManager(logger)
{
    public int JoinedIn(string room) => GetRoom(room)?.UserCount ?? 0;
}
```

After:

```csharp
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Live.Conferences;

static int Joined(ConferenceManager conferences, string room) => conferences.JoinedIn(room);

public static class ConferenceManagerExtensions
{
    public static int JoinedIn(this ConferenceManager conferences, string room) =>
        conferences.GetRoom(room)?.UserCount ?? 0;
}

public sealed class CountingConferences(ILogger logger)
{
    public ConferenceManager Conferences { get; } = new(logger);

    public int JoinedIn(string room) => Conferences.GetRoom(room)?.UserCount ?? 0;
}
```

For the server's own table, use the extension on `server.Conferences`: the server creates that manager, and a
subclass of it was never what the server held.

`ConferenceRoom` and `ConferenceUser` are sealed too. Neither has a public or protected constructor, so no code
outside the SDK could derive from them before: such a class reported `CS1729`, and now reports `CS0509`. Code that
reads, holds or compares rooms and participants is not affected.

### `CallFailedEvent` is removed

**What changed.** `Verbara.Sdk.Sessions.CallFailedEvent` is removed (marked with `VSDK0009` since 2.11.0). The session
manager never raised it: every ending of a call, a failed one included, is raised as `CallEndedEvent`, whose `Cause` is
the hangup cause and whose `FinalState` is `Failed` for a failed call. Nothing changes at run time: the events a
session publishes, and their order, are what 2.11.0 published.

**Who is affected.** Code that names `CallFailedEvent`: a `case` or `is` test on the session events, or a record built
by hand in a test or a replay. A reference to it reports `CS0246` (`The type or namespace name 'CallFailedEvent' could
not be found`), and the fully qualified `Verbara.Sdk.Sessions.CallFailedEvent` reports `CS0234`. A binary built
against 2.11.x or earlier that names it fails with `TypeLoadException` when it reaches that code. A handler for it
never ran, so removing the handler loses nothing. Code that already moved to `CallEndedEvent` in 2.11.0 needs no
change.

**What to do.** Handle the ending in the `CallEndedEvent` handler and drop the `CallFailedEvent` one; read `Cause` for
why the call ended. Before (2.11.x: warned `VSDK0009`; does not compile against 2.12.0):

<!-- skip-doc-snippet -->
```csharp
sessions.Events.Subscribe(evt =>
{
    switch (evt)
    {
        case CallEndedEvent ended: Console.WriteLine($"{ended.SessionId} ended"); break;
        case CallFailedEvent failed: Console.WriteLine($"{failed.SessionId} failed: {failed.Reason}"); break;
    }
});
```

After:

```csharp
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

static IDisposable Watch(ICallSessionManager sessions) =>
    sessions.Events.Subscribe(evt =>
    {
        if (evt is CallEndedEvent { FinalState: CallSessionState.Failed } failed)
            Console.WriteLine($"{failed.SessionId} failed, cause {failed.Cause?.ToString() ?? "none"}");
        else if (evt is CallEndedEvent ended)
            Console.WriteLine($"{ended.SessionId} ended");
    });
```

A stored or replayed stream holds no `CallFailedEvent` written by the SDK, because the SDK never raised one.

## Deprecated in 2.12.0

Each symbol below still works in 2.12.0 and reports a warning with its id. The warning ends "Removed in Verbara.Sdk
2.13.0." and links here.

### VSDK0010

**What changed.** `MeetmeActivity` is marked `[Obsolete]` with `VSDK0010` for `ConfBridgeActivity`, a new activity in
the same namespace (`Verbara.Sdk.Activities.Activities`). `MeetmeActivity` always ran ConfBridge, not app_meetme; the
new activity is named for the application it runs, as `QueueActivity` and `ChanSpyActivity` are. `MeetmeActivity`
behaves exactly as in 2.11.x until 2.13.0 removes it.

`ConfBridgeActivity` takes ConfBridge's own arguments, `ConfBridge(conference[,bridge_profile[,user_profile[,menu]]])`:

| Property | ConfBridge argument | When unset (`null` or empty) |
|---|---|---|
| `RoomNumber` (required) | the conference | — |
| `BridgeProfile` | the bridge profile | a dynamic profile built with `CONFBRIDGE()` on the channel, or else `default_bridge` |
| `UserProfile` | the user profile | `default_user` |
| `Menu` | the menu | `default_menu` |

Trailing unset slots are not sent and an inner unset slot is sent empty: a user profile alone sends `100,,muted_user`.
A name that does not exist in `confbridge.conf` is not replaced by the default: the join fails.

**What `MeetmeActivity.Options` really did.** `Options` was sent as ConfBridge's second argument
(`ConfBridge(100,<Options>)`), and ConfBridge reads that argument as a bridge profile name. It has no option-letters
argument. So an `Options` that named an existing bridge profile selected that profile, and MeetMe-style letters (`q`,
`M`, `dM`, …) failed the join: Asterisk logged `Conference bridge profile q does not exist`, set
`CONFBRIDGE_RESULT=FAILED`, and the channel never entered the room. That warning in the Asterisk log was the only
trace. 2.12.0 leaves `MeetmeActivity` as it was, so this still happens until you migrate.

**Who is affected.** Code that names `MeetmeActivity`. It compiles with warning `VSDK0010`, which fails a build that
treats warnings as errors until the code moves to `ConfBridgeActivity` or suppresses the id. A dashboard grouped by
the `activity.type` tag of `activities.status.subscriber_faults` reads `ConfBridgeActivity` instead of
`MeetmeActivity` for code that migrates, because the tag is the activity's type name.

**What to do.** Replace `MeetmeActivity` with `ConfBridgeActivity`. An `Options` value that named a bridge profile
becomes `BridgeProfile`. For MeetMe letters, put the behaviour they asked for in a user or bridge profile of
`confbridge.conf` (or set it with the `CONFBRIDGE()` dialplan function) and name the profile; for example
`startmuted=yes` in a user profile replaces `m`, and `quiet=yes` replaces `q`. Before (2.12.0: warns `VSDK0010`;
does not compile against 2.13.0):

<!-- skip-doc-snippet -->
```csharp
using Verbara.Sdk.Activities.Activities;

var conference = new MeetmeActivity(channel) { RoomNumber = "100", Options = "m" };
await conference.StartAsync();
```

After, with a user profile `muted_user` holding `startmuted=yes` in `confbridge.conf`:

```csharp
using Verbara.Sdk;
using Verbara.Sdk.Activities.Activities;

static async Task JoinMutedAsync(IAgiChannel channel)
{
    var conference = new ConfBridgeActivity(channel) { RoomNumber = "100", UserProfile = "muted_user" };
    await conference.StartAsync();
}
```

## Conference participants

### A participant relieved by an `INVITE` with `Replaces` leaves its room at its `Hangup`

**What changed.** When a SIP phone takes over a ConfBridge participant's call with an `INVITE` with `Replaces` (an
attended transfer completed by the phone), Asterisk sends no `ConfbridgeLeave` for the participant it relieves, only
its `Hangup`, and the channel that takes its place sends no `ConfbridgeJoin`. Up to 2.11.x the table kept the relieved
participant, counted and keeping its room alive, until the room's `ConfbridgeEnd` or a reload, and showed the channel
that took its place only at a reload.

That `Hangup` carries `Cause: 0`, and no other way of leaving a room that was measured gives a participant's `Hangup`
that cause. In 2.12.0 the server reads the cause of every `Hangup` before any conference work:

- A `Hangup` with `Cause: 0` for a held participant (matched by channel, and also by unique id when the participant was
  held with one) removes it at once. It reads `Left` and `LeaveNotObserved` `true`. The server then asks Asterisk for
  that room's listing alone (`ConfbridgeList`) and resolves the relief from it, one listing round trip later. A
  listing that shows no new channel is asked once more before the relief resolves as a leave, in case it was read
  before Asterisk listed the successor.
- Any other cause, or none, removes no participant, as in 2.11.x: a `ConfbridgeLeave` that arrives after a normal
  `Hangup` is still applied as an observed leave.

The listing only adds participants. A channel counts as new only when the room does not hold it as the listing is
applied: a channel the room already holds, whether a join or a reload's listing admitted it, is never new. A listing
during which another relief of the same room began (its `Cause: 0` `Hangup` arrived) adds nothing and resolves
nothing; the room is listed again, and only a listing asked after every such `Hangup` resolves them, all at once. Each pending relief of the room is
resolved once:

| The listing shows | 2.12.0 raises |
|---|---|
| One relief pending and exactly one channel new to the room | `ConferenceManager.UserReplaced(room, relieved, successor)`, and neither `UserLeft` nor `UserJoined` |
| No new channel, in that listing and in the one asked after it, or a listing that did not complete (refused, failed or cancelled, the AMI session ended, the connection could not send it, or the room ended first) | `UserLeft` for the relieved participant, with `LeaveNotObserved` `true` |
| Two or more reliefs pending at once (including two whose `Hangup` events arrived during one listing) and at least one new channel, or one relief and two or more new channels | `UserReplaced(room, relieved, null)` for each relieved participant; the new channels are added with no event, because no field of the listing pairs a new channel with the participant it replaced |

A `ConfbridgeLeave` that arrives later for the relieved participant raises nothing. A `ConfbridgeJoin` that repeats a
successor `UserReplaced` announced (same channel and unique id) raises nothing. A join of the new channel that arrives
before the listing is an observed join (`UserJoined`), and the relief then resolves as a leave (`UserLeft`). So does a
successor that a reload (after a reconnect) admitted before the relief listing was applied: the room already holds it,
so it is not new, and the relief resolves as `UserLeft` with `LeaveNotObserved` `true` while the successor stays in
the table, admitted silently by the reload. A room whose last participant was relieved stays in the table, as the same
instance, until its relief resolves: with no successor, after the second empty listing.

A named pair is an inference: no field Asterisk sends links the successor to the relieved participant. With one relief
pending, the one new channel is taken to be its successor. It can be the wrong channel only when the listing misses the
successor (0 of 180 listings measured did; bound under 1.7 %) and, within that listing's round trip (about 0.1 to
0.4 ms measured), either another channel enters the room before Live handles its `ConfbridgeJoin`, or a second relief's
successor is listed before Live handles that relief's `Hangup`.

`ConferenceUser.UniqueId` gains a second use: a `Cause: 0` `Hangup` removes the participant held under its channel only
when the unique ids are equal, or when the participant was held without one.

**Who is affected.** Code that keeps its own roster of ConfBridge participants from `UserJoined` and `UserLeft`. A count
taken from those two events alone stays right through a relief `UserReplaced` names a successor for, because that
relief raises neither. It does not stay right through the others: a relief announced with no successor leaves it off by
the new channels admitted less the participants relieved (one too low for one relief and two new channels, one too high
for two reliefs and one new channel), and a relief resolved as a leave leaves it one too low until the successor's own
events or a reload, which admits it silently. Read `room.UserCount` for a count. The identities do not stay right
either: without a `UserReplaced` handler, the roster keeps the relieved channel and never learns the successor until a
reload. Code that reads `room.Users` or `room.UserCount` directly sees the relieved participant
gone at its `Hangup`, and the room one participant short until the listing adds its successor. Nothing reports a
compiler error.

The listing needs `reporting` in the AMI user's `write` line, as the reload's listings do. Without it Asterisk refuses
it, the relief resolves as `UserLeft` with `LeaveNotObserved` `true`, and the successor appears at the next reload.

**What to do.** Handle `UserReplaced` next to `UserLeft` and `UserJoined`: replace the relieved entry with the
successor, or drop it when the successor is `null` (the new channels then appear at the next reload or with their own
events).

```csharp
using Verbara.Sdk.Live.Conferences;

static void TrackRoster(ConferenceManager conferences, Dictionary<string, string> roster)
{
    conferences.UserJoined += (room, user) => roster[user.Channel] = room.RoomNumber;
    conferences.UserLeft += (room, user) => roster.Remove(user.Channel);
    conferences.UserReplaced += (room, relieved, successor) =>
    {
        roster.Remove(relieved.Channel);
        if (successor is not null)
            roster[successor.Channel] = room.RoomNumber;
    };
}
```

What was measured, on Asterisk 22.12.0, 23.6.0 and 24.0.0 pinned by digest: the relieved participant's `Hangup` carried
`Cause: 0` with no leave in 120 of 120 reliefs (60 relieved by an inbound and 60 by an outbound `INVITE` with
`Replaces`); no other exit of a participant did, in 0 of 1,080 exits of 18 other kinds (a `BYE` from either side, an
AMI `Hangup` action with or without a cause, a kick, a redirect, absolute and RTP timeouts, a menu leave, an end-marked
leave, `Local` and originated participants; an AMI `Hangup` action that asks for `Cause: 0` comes out as `16`, and an
attended transfer by `REFER` comes with a leave and `Cause: 16`); and the channel that took the relieved participant's
place was in the room's listing, as exactly one new row, in 120 of 120. 972 of the 3,864 `Hangup` frames
of those runs carried `Cause: 0`, 852 of them for channels no room held (`Local` legs, the far side of a dialog): those
cost one lookup and change nothing.

A listing sent the moment the `Hangup` is read, as the server sends it, listed the successor in 180 of 180 reliefs on
the same images, 60 of them under a load that saturated Asterisk's CPU; a `Cause: 16` hangup brought no new row (42 of
42). Should a listing ever miss the successor, the relief resolves as `UserLeft` with `LeaveNotObserved` `true` and the
successor appears at the next reload; no relief is announced that did not happen, though a successor can then be
misnamed in the narrow case described above. The [conference participants guide](conference-participants-migration.md#a-relieved-participant-leaves-at-its-hangup-2120)
lists the exits that were measured and what Live still does not see.

## Live servers and pools

### A Live load's notifications can arrive off the caller's context

**What changed.** The awaits inside `Verbara.Sdk.Live` no longer resume on the caller's `SynchronizationContext`, so a
thread that blocks on `VerbaraServer.StartAsync`, `RequestInitialStateAsync`, `ReconcileChannelsAsync`,
`ReconcileQueuesAsync`, `OriginateAsync`, or `VerbaraServerPool.AddServerAsync`, `RemoveServerAsync` or `DisposeAsync`
no longer hangs. As a result, what these entry points raise after their first asynchronous step (the pool's
`ServerAdded` and `ServerRemoved`, the live tables' notifications applied by a load) runs on a pool thread when an
async caller awaits them from a single-threaded context. Every notification Live raises from AMI events already did.

**Who is affected.** A handler of those notifications that touches UI state, or other state tied to the caller's
context, and relied on running there because the call was awaited from that context.

**What to do.** Post that work to your UI thread from the handler (`SynchronizationContext.Post`,
`Dispatcher.BeginInvoke`). Do not use `Send` or `Dispatcher.Invoke`: if the UI thread is blocked on the same call, the
handler waits for itself.

## AMI

### An AMI header line too long for Asterisk, or holding a NUL, is refused before it is sent

**What changed.** Asterisk reads each AMI header line, `Key: value`, into a buffer that holds at most 1022 bytes before
the CRLF. Up to 2.11.x the AMI writer sent a line of any length, and any text except CR and LF. Measured on Asterisk
22.12.0, 23.6.0 and 24.0.0, with ASCII and multi-byte values:

| The action held | Asterisk did | 2.12.0 |
|---|---|---|
| A line of 1022 bytes or fewer | read it whole | sends it, as before |
| A line of 1023 bytes or more | answered `Response: Error` ("line too long") and ran nothing; at exactly 1023 and 2046 bytes it also read the headers after that line as a separate message and answered an extra error with no ActionID, which the SDK drops. A 1023-byte `ActionID` line got no reply carrying its ActionID, so the call waited until its timeout | throws `ArgumentException`, nothing sent |
| A NUL (U+0000) in the action name, the ActionID, a key or a value | cut the value at the NUL without warning and still ran the action (an `AGI` action's `Command` ran with its tail missing) | throws `ArgumentException`, nothing sent |

`IAmiConnection.SendActionAsync`, `SendEventGeneratingActionAsync` and `ConnectAsync` run the checks before writing any
byte of the action. A line is the key, `": "` and the value, counted in UTF-8 bytes (the limit counts bytes, not
characters), and the `Action` and `ActionID` lines count too. The message names the field and never carries its value,
which may be a secret, and the connection stays usable. `RawAction`'s constructor and `Add` run the same checks when the
action is built, so a raw action fails where it is built.

**Who is affected.** Code that sends a value that can be long or come from outside: an `Originate` variable, a
`Command` line, a `UserEvent` body, a database value, a long ActionID of your own. Where it got `Response: Error`, or an
action cut at the NUL, it now gets `ArgumentException` from the send. No signature changes, so nothing reports at
compile time.

**What to do.** Keep each line within 1022 UTF-8 bytes and free of NUL: split the data over several actions, or keep
it where the dialplan can read it by a short key. Where a value comes from outside, catch `ArgumentException` around
building and sending the action:

```csharp
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;

static async Task<ManagerResponse?> SendNoteAsync(IAmiConnection connection, string note, CancellationToken ct)
{
    try
    {
        var action = new RawAction("UserEvent").Add("UserEvent", "Note").Add("Body", note);
        return await connection.SendActionAsync(action, ct);
    }
    catch (ArgumentException)
    {
        // The note does not fit one AMI header line, or holds a NUL: nothing was sent, and the connection is usable.
        return null;
    }
}
```

### An AMI action with more than 128 header lines is refused before it is sent

**What changed.** Asterisk reads at most 128 header lines in one AMI message, counting the `Action` and `ActionID`
lines but not the blank line that ends it. Asterisk 22.12.0, 23.6.0 and 24.0.0 answer a longer message with
`Response: Error` ("Too many lines in message or allocation failure") and run nothing of it; up to 2.11.x the SDK wrote
such an action and returned that response. In 2.12.0 every send method throws `ArgumentException` for it before writing
any byte: no response is awaited, and the connection stays usable. The message names no field and never includes a
value.

`RawAction.Add` refuses the field that would take the action past 128 lines, its 127th field, so a raw action fails
where it is built. `OriginateAction` and `UpdateConfigAction` do not count when they are built, because the count
depends on what is set when the action is sent: an `Originate` writes one line per variable next to its other
properties, and each `UpdateConfig` operation writes up to four lines. They are refused when sent.

**Who is affected.** Code that sends a `RawAction` with many fields, an `OriginateAction` with many variables, or an
`UpdateConfigAction` with many operations, and handled the error response. A `RawAction` now gets `ArgumentException`
from the `Add` of its 127th field, where it is built; an `OriginateAction` or `UpdateConfigAction` gets it from the
send. No signature changes, so nothing reports at compile time.

**What to do.** Send fewer header lines per action: split the operations of an `UpdateConfig` over several actions,
and set fewer variables per `Originate` (set the rest from the dialplan).

### A connect to a peer that is not AMI fails at its first line

**What changed.** `ConnectAsync` now identifies the peer by the first non-blank line it sends. Asterisk sends
`Asterisk Call Manager/<version>` alone on its first line (every recorded session of Asterisk 20.20.1 to 24.0.0
begins with it); the rule for what counts as the identifier is unchanged (a line holding `Asterisk Call Manager` or
`OpenPBX Call Manager`). Up to 2.11.x a peer that kept the connection open and sent lines that are not AMI headers (an
SSH server's banner on the port, for example) made the connect wait the whole `ConnectionTimeout` and then throw
`OperationCanceledException`, which read as a timeout. A peer whose first message was AMI-shaped (`Key: value` lines
and a blank line), or that closed the connection, already threw `AmiProtocolException` at once. In 2.12.0:

| The peer | 2.11.x | 2.12.0 |
|---|---|---|
| Sends a first line that is not the identifier | `AmiProtocolException` once its lines made a complete `Key: value` message or it closed the connection; otherwise (lines that are not AMI headers, connection kept open) `OperationCanceledException` after `ConnectionTimeout` | `AmiProtocolException` as soon as the first line arrives; no login is written |
| Sends more than 1022 bytes with no line ending, and keeps the connection open | `OperationCanceledException` after `ConnectionTimeout` | `AmiProtocolException` as soon as those bytes arrive |
| Closes the connection before any line ends, having sent nothing or part of a line | `AmiProtocolException` when it closes | the same; the message says the peer closed the connection |
| Accepts the connection and sends nothing | `OperationCanceledException` after `ConnectionTimeout` | the same: nothing on the wire tells it apart from a slow Asterisk |

The exception message gives the number of bytes read, never their text: the peer is not trusted, and the message
reaches logs. With `AutoReconnect`, a reconnect attempt that meets such a peer fails the same way at once, and the next
attempt follows after its backoff instead of after its backoff and `ConnectionTimeout`.

That is the plain-TCP behaviour. With `UseSsl` the TLS handshake runs first, so a peer that is not a TLS server usually
fails the handshake itself, with `AuthenticationException` or `IOException`. Only a peer that completes the handshake
and then sends a line that is not the identifier fails with `AmiProtocolException`.

**A caller that blocks no longer hangs.** Up to 2.11.x the AMI connection's own awaits resumed on the caller's
`SynchronizationContext`, so a thread with a single-threaded context (a UI thread, classic ASP.NET, some test harnesses)
that blocked on `ConnectAsync` hung for good. In 2.12.0 none of the connection's own awaits resumes on the caller's
context: a thread that blocks on `ConnectAsync`, `SendActionAsync`, `DisconnectAsync` or `DisposeAsync` is not needed
for the call to finish. Your own `await` still resumes on your context.

**Who is affected.** Code that calls `ConnectAsync`, directly or through `AmiConnectionFactory.CreateAndConnectAsync`,
and catches `OperationCanceledException` to handle an endpoint that is not Asterisk: against a peer that sends something
other than the identifier that `catch` no longer runs, and `AmiProtocolException` escapes it. A connect to a wrong
endpoint now fails in the time its first line takes to arrive, not after `ConnectionTimeout`. Nothing reports a
compiler error. The blocked-caller fix changes nothing for code that awaits.

**What to do.** Catch `AmiProtocolException` next to the timeout where a connect can reach the wrong endpoint. When the
peer sent something that is not the identifier, treat it as a configuration fault (check the host and port), not as an
Asterisk that is slow to answer. A peer that accepts the connection and closes it before ending any line (a proxy with
no backend, a server that is restarting) throws `AmiProtocolException` too, as it did in 2.11.x, and that can pass:
keep retrying with a backoff rather than giving up at the first one:

```csharp
using Verbara.Sdk;
using Verbara.Sdk.Ami;

static async Task<string?> ConnectAsync(IAmiConnection connection, CancellationToken ct)
{
    try
    {
        await connection.ConnectAsync(ct);
        return null;
    }
    catch (AmiProtocolException)
    {
        // The endpoint answered, but not as AMI (check the host and port), or it closed the connection before its
        // first line ended, which can pass: report it, and let the caller retry with a backoff.
        return "not an AMI endpoint, or closed at once";
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
        // Nothing answered within ConnectionTimeout: Asterisk may be down or slow.
        return "no answer";
    }
}
```

### An AMI connection tells you which session it is on

**Who this reaches:** code that reads `IAmiConnection.State` to decide whether what it loaded is still current, and
anyone who wraps or implements `IAmiConnection`.

**What changed.** `IAmiConnection.StateAndSession` is new. It returns an `AmiConnectionSnapshot`: the connection's
`State` and the `SessionNumber` of its most recent AMI session to reach `Connected`, read together at one instant. Two
reads of one live session compare with `IsSameLiveSessionAs`; a loss and a reconnect between them make it `false` even
while the `StateChanged` and `Reconnected` notices are still queued behind a slow handler. Nothing existing changes:
`State`, `StateChanged` and `Reconnected` behave as before.

**What to do.**

- To detect a reconnect at the moment you read, keep the snapshot you read when you loaded and compare a later one with
  `IsSameLiveSessionAs` ([troubleshooting](troubleshooting.md#detecting-an-ami-loss)). Read the member once into a
  local; reading it once per property is two reads.
- A class that implements `IAmiConnection` keeps compiling: the member has a default that answers its `State` with a
  `SessionNumber` of `null` ("this connection does not number its sessions").
- A wrapper or decorator whose inner connection never changes should forward it,
  `public AmiConnectionSnapshot StateAndSession => _inner.StateAndSession;`, or its callers never see the same session
  twice. A wrapper that looks its inner connection up on each call, so the connection behind it can be replaced, keeps
  the default instead: numbers are per connection object, every new connection's first session is 1, and a forwarded
  snapshot would read the same session across the replacement.

## ARI

### An ARI connect after a loss does not wait for the lost connection's events

**Who is affected.** Code with `AutoReconnect` off that calls `ConnectAsync` again after a lost connection.

- **Returning no longer means the old events are done.** Up to 2.11.x, `ConnectAsync` returned once your observers had handled
  everything the lost connection had buffered. Now it returns when the new connection is up, and those events may still be
  arriving. They come before any event of the new connection, in order and one at a time. If you reset or rebuild state after
  the connect, do it from your observer, or wait for the last event you need.
- **Events can be discarded where they used to wait.** While the old events are delivered, the new connection's wait in a buffer
  of 20,000. If an observer is slow enough to fill it, the oldest are discarded and counted on `ari.events.dropped` with
  `reason=buffer_full`. Watch that counter, and move slow work out of `OnNext`.
- **An observer that never returns costs memory.** Each connection lost meanwhile keeps its own buffer until its turn comes.

To drop the old events instead, await `DisconnectAsync` before you connect again. It waits for the event being handled and
delivers none of the rest.

### An ARI client has one connection at a time

**Who is affected.** Code that calls `ConnectAsync` from more than one place, or on a client its host already connects.

- **While an earlier `ConnectAsync` has not returned**, another one throws `InvalidOperationException` and the first goes on. Up
  to 2.11.x both returned, and one connection stayed open with nobody to close it. Share one connect task between callers, or
  end the first with `DisconnectAsync`. If a host connects the client, wait for the host to start and drop your own call.
- **On a client that reads `Connected` or `Reconnecting`**, `ConnectAsync` closes that connection, or stops its redial, and then
  makes the new one. The close waits at most 5 seconds for Asterisk, so the call can take that much longer. If the new dial
  fails, the client is left without a connection. Call it only when you want a new connection.
- **A connection lost without a close frame reads `Disconnected`** with `AutoReconnect` off, where it went on reading
  `Connected`. If you worked around that, for example with a timer, reading `State` is enough.

### A connect you end early throws, and so does one on a disposed ARI client

- If you disconnect or dispose an `AriClient` while its `ConnectAsync` is still running, expect `OperationCanceledException`
  from the connect at any point before the client reads `Connected`.
- Calling `ConnectAsync` on a client you have already disposed throws `ObjectDisposedException` and opens no connection. Create a
  new client instead. A client you only disconnected can connect again, and one with `EventsEnabled = false` is unaffected.

### Every ending of an ARI client waits for the event being handled

**Who is affected.** Code that disconnects or disposes the same client from more than one place.

Up to 2.11.x only the first `DisconnectAsync` or `DisposeAsync` waited for the event an observer was handling, and for Asterisk's
answer to the close; a second one returned at once. Now each of them waits. A `DisconnectAsync` whose token is cancelled still
does not wait for Asterisk's answer, only for the event. Two things to check:

- An ending called from inside `OnNext`, or from work `OnNext` started, does not wait for that `OnNext`. One made elsewhere
  does. An observer that blocks until another thread's ending has returned therefore waits for itself, as it already did when
  that ending was the first.
- `OnCompleted` now always comes after the last `OnNext` has returned. A disposal called from inside `OnNext` returns before it.

### Do not count on the thread that completes an ARI sequence on a disposal

The completion of an ARI client subscription, of `OnStreamConnected` or of an audio stream's `StateChanges` can arrive on
the context of the thread that disposes, or off it. With a live connection it now arrives off it; after a
`DisconnectAsync` or a `StopAsync` it can still arrive on it. If your `OnCompleted` handler touches UI state, post to your
UI thread from it (`SynchronizationContext.Post`, `Dispatcher.BeginInvoke`). Do not use `Send` or `Dispatcher.Invoke`: if
the UI thread is blocked on that same disposal, the handler waits for itself.

## AGI

### `ExecAsync` returns the application's value, and a missing application throws

**What changed.** `IAgiChannel.ExecAsync` and `AgiChannel.ExecAsync` return `ValueTask<int>` instead of `ValueTask`:
the integer of Asterisk's `200 result=` reply to `EXEC`, which is the dialplan application's own return value. Up to
2.11.x the reply was read and dropped, so an `EXEC` of an application Asterisk does not have looked like a success,
and so did every activity that runs one (`DialActivity`, `QueueActivity`, `ConfBridgeActivity`, `ParkActivity`, …).
What the values mean, as Asterisk 22.12.0, 23.6.0 and 24.0.0 send them:

| Asterisk replies | `ExecAsync` | What it means |
|---|---|---|
| `200 result=-2` | throws `AgiApplicationNotFoundException` (an `AgiException`; `Application` names it) | Asterisk has no application by that name and ran nothing. The channel is still up. |
| `200 result=0` | returns `0` | The application ran and asked the dialplan to go on. **It does not mean the application did what was asked:** a `Dial` that reaches no one returns `0`, and its outcome is in `DIALSTATUS` (`CHANUNAVAIL`, `BUSY`, …); `Queue` sets `QUEUESTATUS`. |
| `200 result=-1` | returns `-1` | The application asked the dialplan to stop. **It does not by itself mean the channel hung up:** `Dial` (without its `g` option) and `Queue` return `-1` when the party who answered hangs up first, with the caller still up (`DIALSTATUS` is then `ANSWER`). When the channel itself hung up while the application ran (the application, as `Hangup` does, the far end, or an AMI `Hangup`), Asterisk also sends its `HANGUP` notice after the reply ([below](#asterisks-hangup-notice-is-no-longer-read-as-a-reply)). It is never reported as a missing application. |
| any other `200 result=` integer | returns it | The application's own value. |
| not `200` (for example `520`), or no integer after `result=` | throws `AgiException` | The command was refused or the reply is unreadable. A `511` still throws `AgiHangupException`, as for every command; Asterisk sends it to commands that need a live channel once the channel has hung up, while an `EXEC` of an application after a hangup was measured returning `0`. |

The activities read it too. An activity whose application does not exist fails: `StartAsync` throws
`AgiApplicationNotFoundException` and the status is `Failed`, whatever `IAgiChannel` it was given (a channel that
returns `-2` instead of throwing is treated the same). Any other value completes the activity, `-1` included.
`DialActivity` and `QueueActivity` then read `DIALSTATUS` or `QUEUESTATUS` whatever the value was, as 2.11.x did,
also after the channel hung up inside the application: Asterisk answers a `GET VARIABLE` sent at once after the `-1`
reply with the variable's value, not `511`, in all 150 sessions measured, so the status is still read and the activity
completes. They skip the read only when the channel had already read a `HANGUP` notice before the application
returned (`IAgiChannel.HangupNoticeReceived` was already `true`), and the status is then `null`. A status Asterisk
left unset is `null` too ([below](#getvariableasync-returns-null-for-a-variable-with-no-value)), and
`HangupNoticeReceived` does not tell the two apart: the notice can also arrive while the read's reply is awaited, so a
read that was done can end with it `true`. On a call the party who answered hung up first, `DialStatus` is `ANSWER`; Asterisk leaves
`QUEUESTATUS` unset on a queue call a member answered, so `QueueStatus` is `null`.

**Who is affected.**

- Code that implements `IAgiChannel` (a fake in tests, a wrapper, a channel of your own) reports `CS0738` until its
  `ExecAsync` returns `ValueTask<int>`. A mock set up to return a `ValueTask` no longer compiles; return a
  `ValueTask<int>`, or an `int` (with NSubstitute, `Returns(0)`). A method group conversion to a delegate returning
  `ValueTask` reports `CS0407`.
- Code that only awaits `ExecAsync` compiles unchanged and now sees the exceptions above where it used to go on:
  a misspelled application name, or a module that is not loaded, now stops the script instead of passing silently.
- A binary built against 2.11.x or earlier that calls `ExecAsync` fails with `MissingMethodException` when it reaches
  the call, until it is recompiled against 2.12.0.
- Code that read `DialStatus` or `QueueStatus` after a call whose channel hung up during `Dial` or `Queue` gets the
  variable's value, where 2.11.x gave an empty string (it read the `HANGUP` notice as the variable's reply), or `null`
  when Asterisk left it unset, as `QUEUESTATUS` on an answered queue call
  ([below](#getvariableasync-returns-null-for-a-variable-with-no-value)).

**What to do.** Recompile. Where you ran an application and went on regardless, decide what each value means for your
script. Before (2.11.x):

<!-- skip-doc-snippet -->
```csharp
await channel.ExecAsync("Dial", "PJSIP/2000,30", cancellationToken);
var status = await channel.GetVariableAsync("DIALSTATUS", cancellationToken); // also ran after a hangup or a missing Dial
```

After:

```csharp
using Verbara.Sdk;
using Verbara.Sdk.Agi.Server;

static async Task<string?> DialAsync(IAgiChannel channel, CancellationToken cancellationToken)
{
    try
    {
        // 0 or -1 says only how Dial left the dialplan (-1 also when the party who answered hung up first);
        // DIALSTATUS says how the call went.
        await channel.ExecAsync("Dial", "PJSIP/2000,30", cancellationToken);
        // Read after a hangup inside Dial too: Asterisk answers it with the status even after the caller hung up. If
        // the caller did, HangupNoticeReceived is true once this read returns: the notice arrives ahead of its reply.
        // null when Asterisk reports DIALSTATUS as having no value (2.11.x returned "0").
        return await channel.GetVariableAsync("DIALSTATUS", cancellationToken);
    }
    catch (AgiApplicationNotFoundException missing)
    {
        return $"Asterisk has no {missing.Application} application";
    }
}
```

An `IAgiChannel` of your own returns the integer of the reply, and throws on `-2` as `AgiChannel` does (or returns it;
the activities fail either way):

<!-- skip-doc-snippet -->
```csharp
public async ValueTask<int> ExecAsync(string application, string args = "", CancellationToken cancellationToken = default)
{
    // Each part in double quotes, with \ and " escaped, as AgiChannel sends them since 2.12.0.
    static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    var line = string.IsNullOrEmpty(args) ? $"EXEC {Quote(application)}" : $"EXEC {Quote(application)} {Quote(args)}";
    var reply = await SendCommandAsync(line, cancellationToken);
    var result = int.Parse(reply.Result, CultureInfo.InvariantCulture);
    return result == -2 ? throw new AgiApplicationNotFoundException(application) : result;
}
```

### Value reads return a value holding line feeds whole; raw `SendCommandAsync` still stops on one

**What changed.** Asterisk does not escape a line feed inside a value, so a variable holding `a`, a line feed and `b`
is answered over two lines, `200 result=1 (a` and `b)`. Up to 2.11.x `GetVariableAsync` returned `a` and the next
command read `b)` as its own reply: any value holding a line feed could forge the reply to the next command. In
2.12.0, `GetVariableAsync`, `GetFullVariableAsync` and `DatabaseGetAsync` send a second command after the value
command, `GET FULL VARIABLE "N"` with a new random N, and read up to Asterisk's echo `200 result=1 (N)`. The value is
everything between `200 result=1 (` and the last `)` before the echo, line feeds included, less the `HANGUP` notices
that follow its last line, so it comes back whole and the channel stays in step. A carriage return right before the
line feed that ends the reply's last line is dropped as part of the line ending; every other carriage return is kept,
including one before a line feed inside the value (`a`, CR LF, `b` comes back as `a`, CR LF, `b`). Asterisk ends its
lines with a line feed alone. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0.

Raw `SendCommandAsync` does not fence a value command. A `200` reply whose value in parentheses does not end on its line throws
`AgiException`, and the channel is then out of step: every later call throws `AgiException` with nothing sent. A
value whose first line ends in `)` still looks like a whole reply there.

**Who is affected.**

- Scripts that read values through the three methods: nothing to change; a value with line feeds arrives whole.
- Scripts that send `GET VARIABLE`, `GET FULL VARIABLE` or `DATABASE GET` through `SendCommandAsync`: move them to
  `GetVariableAsync`, `GetFullVariableAsync` or `DatabaseGetAsync`.
- Tests that answer the SDK with a scripted or recorded FastAGI peer: each value read sends one more command, and
  the peer must answer `GET FULL VARIABLE "N"` with `200 result=1 (N)`, echoing the N it received.
- Code that cancels a value read: a cancel after the command was handed to the connection, or a connection that
  closes during the read, leaves the channel out of step, as a cut reply does. In 2.11.x the next command was sent.
- No signature changes, so nothing reports at compile time.

**What to do.** Read values with those three methods. In a scripted peer, echo each fence. A script that cancels a value
read should end the session. Where `SendCommandAsync` must be used for a value command, catch `AgiException` and end
the script.

### Asterisk's `HANGUP` notice is no longer read as a reply

**What changed.** When a channel hangs up, Asterisk sends a line of its own, `HANGUP`, which answers no command. Up to
2.11.x `FastAgiReader.ReadReplyAsync` returned that line as the reply to the next command (status `-1`, empty result),
and every reply after it was the previous command's, one line off. From 2.12.0 the reader sets the notice aside and
returns the command's own reply, and the notice is reported by the new `HangupNoticeReceived` on `FastAgiReader`,
`AgiChannel` and `IAgiChannel`. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0:

- After a hangup inside `EXEC`, the notice follows the `-1` reply, never before it: 40 to 48 ms later when nothing is
  sent, or right after a command sent at once after the reply, ahead of that command's own reply. The reader takes
  it while it waits for the next reply, so `HangupNoticeReceived` turns `true` when the first reply that follows the
  notice is read: with a command sent at once, which goes out before the notice arrives, that is the command's own
  reply.
- Asterisk goes on answering after the notice: `GET VARIABLE` returns the variable's value, `EXEC Playback` runs
  (`200 result=0`), and `CHANNEL STATUS` and `STREAM FILE`, which need a live channel, are refused with `511`, which
  `AgiChannel` throws as `AgiHangupException`.

**Who is affected.** A script that sent commands after its channel hung up now gets each command's own reply and,
for a command that needs a live channel, `AgiHangupException`, where it used to read a shifted reply. Code that read
`ReadReplyAsync` directly no longer sees a `HANGUP` reply, nor `GOSUB`'s interim `100` line, and gets a usage-error
block as one reply with `StatusCode` `520` (2.11.x returned its first line with `-1`); `ReadLineAsync` still returns
every line as it comes.
`IAgiChannel.HangupNoticeReceived` has a default implementation that returns `false`, so an `IAgiChannel` of your own
compiles unchanged.

**What to do.** Nothing, unless your script branched on a reply whose raw line was `HANGUP`: read
`HangupNoticeReceived`, or catch `AgiHangupException` from the next command that needs a live channel.

### `StreamFileAsync` returns `'\0'` when no key stopped the file

**What changed.** `IAgiChannel.StreamFileAsync` and `AgiChannel.StreamFileAsync` return `'\0'` when the file played to
its end with no key, and the key otherwise. Asterisk sends a key as its character code and `result=0` for no key; up to
2.11.x `AgiReply.ResultAsChar` read the one-character result `0` as the digit, so no key and the key `0` both came back
as `'0'`. `ResultAsChar` now reads the result only as a character code, for every reply read with it. Measured on
Asterisk 22.12.0, 23.6.0 and 24.0.0:

| Asterisk replies | When | 2.11.x returned | 2.12.0 returns |
|---|---|---|---|
| `200 result=0 endpos=…` | no key, the file played to its end | `'0'` | `'\0'` |
| `200 result=48 endpos=…` | the caller pressed `0` | `'0'` | `'0'` |
| `200 result=49 endpos=…` | the caller pressed `1` | `'1'` | `'1'` |
| `200 result=-1 …` | an error, or the channel went away | `'\0'` | `'\0'` |

**Who is affected.**

- Code that compared the key with `'0'` to find out that nobody pressed a key: that branch no longer runs.
- Code that read `ResultAsChar` from a `GET OPTION`, `CONTROL STREAM FILE`, `WAIT FOR DIGIT`, `SAY` or `RECEIVE CHAR`
  reply sent through `SendCommandAsync`: the same reading applies.
- `GetDataAsync` changed too; see the next section.
- No signature changes, so nothing reports at compile time.

**What to do.** Test for `'\0'` where you tested for `'0'` as no key. `'\0'` does not tell no key from an error; when
that matters, send the command and read `AgiReply.ResultAsInt` (`0` no key, `-1` an error). Before (2.11.x):

<!-- skip-doc-snippet -->
```csharp
var key = await channel.StreamFileAsync("menu", "123", cancellationToken);
if (key == '0') await PlayMenuAgainAsync(); // also ran when the caller pressed 0
```

After:

<!-- skip-doc-snippet -->
```csharp
var key = await channel.StreamFileAsync("menu", "123", cancellationToken);
if (key == '\0') await PlayMenuAgainAsync();
```

### `GetDataAsync` returns the digits and whether the read timed out

**What changed.** `IAgiChannel.GetDataAsync` and `AgiChannel.GetDataAsync` return `ValueTask<AgiDigitsResult>` instead
of `ValueTask<string>`. `AgiDigitsResult` carries `Digits`, the keys typed without a terminating `#`, and `TimedOut`.
Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0:

| Asterisk replies | When | 2.11.x returned | 2.12.0 returns |
|---|---|---|---|
| `200 result= (timeout)` | no key before the timeout | `""` | `("", true)` |
| `200 result=12 (timeout)` | `1 2`, then nothing until the timeout | `"12"` | `("12", true)` |
| `200 result=1234` | the maximum of 4 reached | `"1234"` | `("1234", false)` |
| `200 result=12` | `1 2 #` | `"12"` | `("12", false)` |
| `200 result=` | `#` alone | `""` | `("", false)` |
| `200 result=-1` | the file cannot be played, or the channel hung up | `"-1"` | throws `AgiException` |

**Who is affected.**

- Code that calls `GetDataAsync` and uses the result as a string: the compiler reports `CS0029`
  (`string d = await …`) or `CS0019` (`await … == "1"`).
- Code that implements `IAgiChannel`: `CS0738` until its `GetDataAsync` returns `ValueTask<AgiDigitsResult>`.
- Code that compared the result with `"-1"`: that reply now throws.
- A test peer that answered `GET DATA` with a line Asterisk does not send for it (for example
  `200 result=0 endpos=800`): `GetDataAsync` now throws. `200 result=0` still reads as the digit `0`.
- Code that passed `maxDigits` with `timeout: 0`: the maximum is now sent (`GET DATA "file" 0 N`) and Asterisk stops
  there, where 2.11.x let the caller type on.

**What to do.** Take the digits from the result, and catch `AgiException` where you tested for `"-1"`. Before (2.11.x):

<!-- skip-doc-snippet -->
```csharp
var digits = await channel.GetDataAsync("menu", timeout: 5000, maxDigits: 1, cancellationToken);
if (digits == "-1") return;
if (digits.Length == 0) await PlayMenuAgainAsync(); // also ran when the caller pressed # alone
```

After:

<!-- skip-doc-snippet -->
```csharp
try
{
    var (digits, timedOut) = await channel.GetDataAsync("menu", timeout: 5000, maxDigits: 1, cancellationToken);
    if (timedOut && digits.Length == 0) await PlayMenuAgainAsync();
}
catch (AgiException) { return; } // the file could not be played, or the caller hung up
```

An `IAgiChannel` of your own changes its signature to
`ValueTask<AgiDigitsResult> GetDataAsync(string file, int timeout = 0, int maxDigits = 0, CancellationToken cancellationToken = default)`.
It may also implement `DatabaseGetAsync`, a default interface member: leaving it out still compiles, and the default
throws `NotSupportedException`.

### Digits, text and speech reads are fenced, and text and speech have methods of their own

**What changed.** Asterisk does not escape what it puts in the replies to `GET DATA`, `RECEIVE TEXT` and
`SPEECH RECOGNIZE`, so a line feed in a received text, in a speech engine's result or among the digits splits the reply,
and up to 2.11.x the next command read the rest as its own reply. That a `GET DATA` reply splits was measured with an IAX2
peer that sent a line feed as a key, on Asterisk 22.12.0, 23.6.0 and 24.0.0. In 2.12.0 these reads send the same second
command as the
[value reads](#value-reads-return-a-value-holding-line-feeds-whole-raw-sendcommandasync-still-stops-on-one),
`GET FULL VARIABLE "N"` with a new random N, and read up to Asterisk's echo `200 result=1 (N)`:

| Call | 2.11.x | 2.12.0 |
|---|---|---|
| `GetDataAsync` | one command | two commands; digits split by a line feed throw `AgiException`, and the channel stays in step |
| `ReceiveTextAsync(timeout)` | did not exist | returns the text whole, `""` for an empty text and `null` when no text came |
| `SpeechRecognizeAsync(prompt, timeout)` | did not exist | returns an `AgiSpeechResult`: `Outcome` says how the read ended, `Fields` is the rest of the reply, whole |
| `SendCommandAsync` with a `GetDataCommand`, `ReceiveTextCommand` or `SpeechRecognizeCommand` | one command; the first line only | two commands; every line of the reply is in `AgiReply.RawLine`, joined by line feeds |
| `SendCommandAsync` with the same command as a string | one command; the first line only | not fenced: one command and the first line only, as in 2.11.x, except that a `RECEIVE TEXT` reply whose first line has no `)` after its `(` (a text with a line feed) throws `AgiException` and stops the channel |

Both new methods take a `TimeSpan` and send it in the unit of their command, rounded up: whole seconds for
`SPEECH RECOGNIZE`, milliseconds for `RECEIVE TEXT`. `TimeSpan.Zero` waits with no time limit in the first and returns at
once in the second. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0.

**Who is affected.**

- Tests that answer the SDK with a scripted or recorded FastAGI peer: each of these reads sends one more command, and the
  peer must answer `GET FULL VARIABLE "N"` with `200 result=1 (N)`, echoing the N it received. A peer that does not
  answer it leaves the read waiting. After a cancelled digits read, the first command of the next call is a fence too,
  and it must be echoed the same way.
- Code that cancels a digits read (`GetDataAsync`, or a `GetDataCommand` through `SendCommandAsync`): the cancel returns
  at once and sends nothing to Asterisk, whose read, its prompt included, goes on until the next command arrives or it
  ends by itself. The next call, whatever it is, first sends a fence and drops every line up to its echo. It waits up to
  250 ms for the echo and then, with a second fence, up to 5 seconds; if it has not read the echo by then, that call and
  every later one throw `AgiException`. Keys typed before the cancel are lost. A later read may return keys typed after
  it; that was not measured. In 2.11.x the next command was sent at once: when it arrived during the wait it read its
  own reply, and when it arrived just after the read had ended by itself it could read that read's reply. Measured over
  FastAGI on the three versions above: a command that arrives during the read ends it with no reply and loses the keys
  already typed, and after a cancelled `GetDataAsync` the next `GetVariableAsync` or `GetDataAsync` read its own reply.
  The echo always came in time there, so the `AgiException` after 5 seconds is covered by unit tests only. Other
  transports were not measured.
- Code that cancels a text or speech read (`ReceiveTextAsync`, `SpeechRecognizeAsync`, or a `ReceiveTextCommand` or
  `SpeechRecognizeCommand` through `SendCommandAsync`): a cancel after the command was handed to the connection leaves the
  channel out of step, also while the command still waits for the caller. Every later call then throws `AgiException` with
  nothing sent. In 2.11.x, with those two command classes, the next command was sent and read the reply of the cancelled
  one.
- Code that cancels one of the three commands sent as a string: unchanged. The next command is sent with no fence, and it
  can read the reply of the cancelled one.
- A connection that closes during one of these reads leaves the channel out of step: every later call throws
  `AgiException` with nothing sent.
- Code that sends one of the three command classes: `RawLine` can now hold line feeds, and so can `Extra` (the text of
  `RECEIVE TEXT`) and `Result` (the digits of `GET DATA`).
- An `IAgiChannel` of your own compiles unchanged: `ReceiveTextAsync` and `SpeechRecognizeAsync` are default interface
  members that throw `NotSupportedException` until you implement them.
- No signature changes, so nothing reports at compile time.

**What to do.** In a scripted peer, echo each fence. Let the command's own timeout end a read instead of cancelling it.
End the session after you cancel a text or speech read; after a cancelled digits read you can go on. Replace a
`RECEIVE TEXT` or `SPEECH RECOGNIZE` sent through `SendCommandAsync` with the new method; keep `SpeechRecognizeCommand` where you need its `Offset`. `ReceiveTextAsync` does not receive every kind of
text: measured on the same three versions over PJSIP, a SIP `MESSAGE` that reached the channel during the wait was not
returned, and Asterisk replied `200 result=-1`, which the method returns as `null`. Before (2.11.x):

<!-- skip-doc-snippet -->
```csharp
var reply = await channel.SendCommandAsync(new ReceiveTextCommand { Timeout = 5000 }, cancellationToken);
var text = reply.Extra; // the text up to its first `)` or line feed
```

After:

<!-- skip-doc-snippet -->
```csharp
var text = await channel.ReceiveTextAsync(TimeSpan.FromSeconds(5), cancellationToken);
if (text is null) return; // no text came, or the caller hung up
```

For speech, test `Outcome` before you read `Fields`. `AgiSpeechOutcome.NotAttempted` means that Asterisk did not try,
because no `SPEECH CREATE` came before the read or the channel's read format could not be set: repeating the read does not
help. `Fields` is not split into its fields, because Asterisk does not escape a `"` in the engine's text.

### `GetVariableAsync` returns `null` for a variable with no value

**What changed.** `IAgiChannel.GetVariableAsync` and `AgiChannel.GetVariableAsync` return `ValueTask<string?>`.
Asterisk answers `GET VARIABLE` with `200 result=0` when there is no value and with `200 result=1 (value)` when there is
one, and sends the value as it is, parentheses included. Up to 2.11.x both forms were read as text: no value came back
as `"0"`, the same as a variable that holds the text `0`, and a value was cut at its first `)`. Measured on Asterisk
22.12.0, 23.6.0 and 24.0.0:

| Asterisk replies | When | 2.11.x returned | 2.12.0 returns |
|---|---|---|---|
| `200 result=0` | the variable was never set; a function that does not exist, or that failed (`SHARED` with nothing stored) | `"0"` | `null` |
| `200 result=1 ()` | the variable is set to nothing; a function that ran and found nothing (`DB` with a missing key) | `""` | `""` |
| `200 result=1 (0)` | the variable holds the text `0` | `"0"` | `"0"` |
| `200 result=1 (a)b)` | the value `a)b` | `"a"` | `"a)b"`: the value runs to the last `)` |
| not `200`, or a `200` in neither form | the command was refused, or the reply is unreadable | the text after `result=`, or `""` | throws `AgiException` with the reply line; `511` still throws `AgiHangupException` |

`DialActivity.DialStatus` and `QueueActivity.QueueStatus` are read with it, so a status Asterisk left unset, such as
`QUEUESTATUS` on a queue call a member answered, is `null` where 2.11.x gave `"0"`.

Two limits of Asterisk's were measured on the same versions. `GET VARIABLE` sends back at most the first 1023 bytes of
a value, and nothing in the reply marks the cut. When the value read is exactly 1023 bytes as received and the name is
a plain variable name, 2.12.0 reads it again with `GET FULL VARIABLE "${name}"` and returns it whole. Nothing to
change in a caller; code that worked around the cut can drop the workaround. Two things to know:

- Such a read sends two fenced reads, four commands, so a test peer that scripts the replies sees them all.
- A function's value, and a name holding `$ { } ( ) : , \ " [ ]`, a space or a tab, or longer than 8167 UTF-8 bytes,
  is still cut to 1023 bytes. Use `GetFullVariableAsync` to expand such an expression whole.

A value that holds line feeds arrives over several reply lines and is returned whole: see
[Value reads return a value holding line feeds whole](#value-reads-return-a-value-holding-line-feeds-whole-raw-sendcommandasync-still-stops-on-one).

**Who is affected.**

- Code that compared the value with `"0"` to find an unset variable now gets `null`, and code that used the value
  without a check (`.Length`, `.Trim()`, a `switch` on it) throws `NullReferenceException` on an unset variable.
  Interpolating it prints nothing where it printed `0`.
- With nullable reference types enabled, code that returns the value as a `string` reports `CS8603`, and an
  `IAgiChannel` of your own whose `GetVariableAsync` returns `ValueTask<string>` reports `CS8613`.
  These are warnings, and errors under `TreatWarningsAsErrors`. With nullable disabled nothing reports.
- A binary built against 2.11.x keeps working without a recompile (the change is only in the nullable annotation), and
  gets `null` for a variable with no value.
- A `GET VARIABLE` sent through `SendCommandAsync` is unchanged: `AgiReply.Extra` still ends at the first `)`.

**What to do.** Decide what no value means for your script, and say so where you read it: `?? ""` keeps 2.11.x's
empty-text reading for an empty variable, and a test for `null` replaces a test for `"0"`. Before (2.11.x):

<!-- skip-doc-snippet -->
```csharp
var department = await channel.GetVariableAsync("DEPARTMENT", cancellationToken);
if (department == "0") department = "general"; // also hid a department named "0"
```

After:

<!-- skip-doc-snippet -->
```csharp
var department = await channel.GetVariableAsync("DEPARTMENT", cancellationToken) ?? "general";
```

### `SetVariableAsync` quotes and escapes the name and value for you

**What changed.** `IAgiChannel.SetVariableAsync`, `AgiChannel.SetVariableAsync` and `SetVariableCommand` send
`SET VARIABLE "<name>" "<value>"`, with every `\` sent as `\\` and every `"` as `\"`, and `null` sent as `""`. Up to
2.11.x `SetVariableAsync` quoted the value without escaping it and sent the name bare, and `SetVariableCommand` sent
both bare (so a value with a space was refused there too). Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0, through
`SetVariableAsync`:

| You pass | 2.11.x sent | Asterisk stored | 2.12.0 sends | Asterisk stores |
|---|---|---|---|---|
| name `W`, value `a"b` | `SET VARIABLE W "a"b"` | `ab` | `SET VARIABLE "W" "a\"b"` | `a"b` |
| name `W`, value `a\b` | `SET VARIABLE W "a\b"` | `ab` | `SET VARIABLE "W" "a\\b"` | `a\b` |
| name `W Q`, value `v` | `SET VARIABLE W Q "v"` | nothing (usage error) | `SET VARIABLE "W Q" "v"` | `v` |

`SetVariableAsync` also checks the reply: unless Asterisk answers `200 result=1` it throws `AgiException`, whose message
carries the reply (for a usage error, the whole block), and `511` still throws `AgiHangupException`. `200 result=1`
means Asterisk accepted the write, not that it took effect: a write to a dialplan function such as `CDR(x)` or
`CHANNEL(...)` can fail and still be answered that way.

**Who is affected.**

- Code that escaped or quoted a name or value by hand now stores those characters as text: passing `a\"b` to store
  `a"b` now stores `a\"b`, and a value wrapped in your own `"` keeps them.
- Code that wrote a variable Asterisk refused (an unquoted name with a space, for example) and carried on now gets
  `AgiException`.
- A `SetVariableCommand` sent through `SendCommandAsync` is encoded the same way, and its reply is still yours to check.
- No signature changes, so nothing reports at compile time.

**What to do.** Pass the text you want stored, with no escapes and no quotes of your own, for both the name and the
value, and catch `AgiException` where a failed write used to be ignored. Before (2.11.x):

<!-- skip-doc-snippet -->
```csharp
await channel.SetVariableAsync("GREETING", "say \\\"hello\\\"", cancellationToken); // hand-escaped
```

After:

<!-- skip-doc-snippet -->
```csharp
await channel.SetVariableAsync("GREETING", "say \"hello\"", cancellationToken); // stored as: say "hello"
```

Reading a variable back by name is covered in
[Every AGI command sends your text quoted and escaped](#every-agi-command-sends-your-text-quoted-and-escaped).

### Every AGI command sends your text quoted and escaped

**What changed.** Every AGI command object (`Verbara.Sdk.Agi.Commands`) sends each string argument as `"<text>"`, with
every `\` sent as `\\` and every `"` as `\"`, as `SetVariableAsync` does. Up to 2.11.x they sent your text as it was,
and Asterisk split it at spaces and dropped `"` and `\`. `GetVariableAsync`, `StreamFileAsync` and `GetDataAsync` send
their name or file the same way. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0:

| You send | 2.11.x sent | Asterisk did | 2.12.0 sends | Asterisk does |
|---|---|---|---|---|
| `DatabasePutCommand`, family `F`, key `k`, value `a b` | `DATABASE PUT F k a b` | usage error, nothing stored | `DATABASE PUT "F" "k" "a b"` | stores `a b` |
| `GetVariableAsync("W Q")` | `GET VARIABLE W Q` | usage error | `GET VARIABLE "W Q"` | reads `W Q` |
| `StreamFileAsync("/sounds/my tone")` | `STREAM FILE /sounds/my tone ""` | usage error | `STREAM FILE "/sounds/my tone" ""` | plays the file |
| `VerboseCommand`, message `a"b\` | `VERBOSE "a\"b\" 1` | logs `a"b"` | `VERBOSE "a\"b\\" 1` | logs `a"b\` |
| `GosubCommand`, argument `x\y,z` | `GOSUB ctx s 1 x\y,z` | the subroutine gets `xy`, `z` | `GOSUB "ctx" "s" "1" "x\\y,z"` | the subroutine gets `x\y`, `z` |

**Who is affected.**

- Code that quoted or escaped an argument by hand now sends those characters as text. The common case is a variable
  name with a space: `GetVariableAsync("\"W Q\"")` now looks up a name that starts and ends with `"`, and returns
  `null` when only `W Q` exists.
- Code that put several arguments in one property, relying on Asterisk to split them at the spaces, now sends them as
  one argument.
- `SET CALLERID` keeps a limit of Asterisk's: a backslash in the caller-ID name is dropped, quoted or not.
- `EXEC` and the commands built on it: see
  [the next section](#agi-exec-sends-the-application-and-its-argument-string-quoted-and-escaped). Not changed:
  `AgiCommand`, whose `Command` and `Args` are sent as given. It sends `AGI <command>`, which Asterisk 22, 23 and 24
  refuse with `510 Invalid or unknown command`.
- No signature changes, so nothing reports at compile time.

**What to do.** Pass each argument as the text you mean, with no quotes or escapes of your own, and set each command
property to one argument. Before (2.11.x):

<!-- skip-doc-snippet -->
```csharp
var department = await channel.GetVariableAsync("\"CALLER DEPARTMENT\"", cancellationToken); // hand-quoted
```

After:

<!-- skip-doc-snippet -->
```csharp
var department = await channel.GetVariableAsync("CALLER DEPARTMENT", cancellationToken);
```

### AGI `EXEC` sends the application and its argument string quoted and escaped

**What changed.** `ExecAsync` and the command objects that run a dialplan application (`ExecCommand`, `DialCommand`,
`QueueCommand`, `BridgeCommand`, `ConfbridgeCommand`) send `EXEC "<application>" "<arguments>"`: each part in double
quotes, with every `\` sent as `\\` and every `"` as `\"`. Up to 2.11.x they sent both as given, and Asterisk cut the
argument string at the first space and dropped `"` and `\`. The application now receives the argument string as given,
and reads its commas, quotes and backslashes by its own rule, as `Application(arguments)` in `extensions.conf`.
Measured on Asterisk 22.12.0:

| You call | 2.11.x sent | Asterisk did | 2.12.0 sends | Asterisk does |
|---|---|---|---|---|
| `ExecAsync("Set", "X=a b,c")` | `EXEC Set X=a b,c` | stores `a` | `EXEC "Set" "X=a b,c"` | stores `a b,c` |
| `ExecAsync("Set", "X=a\"b")` | `EXEC Set X=a"b` | stores `ab` | `EXEC "Set" "X=a\"b"` | stores `a"b` |
| `ExecAsync("Set", "\"X=a b\"")` (quoted by hand) | `EXEC Set "X=a b"` | stores `a b` in `X` | `EXEC "Set" "\"X=a b\""` | sets a variable named `"X`; `X` stays unset |
| `ExecAsync("Set X=1")` (arguments in the name) | `EXEC Set X=1` | runs `Set` | `EXEC "Set X=1"` | runs nothing: `AgiApplicationNotFoundException` |
| `new DialCommand { Target = "PJSIP/100", Timeout = 30 }` | `EXEC Dial PJSIP/100,30` | dials | `EXEC "Dial" "PJSIP/100,30"` | dials, as before |

**Who is affected.**

- Code that quoted or escaped an argument string by hand for AGI: those characters now reach the application as text.
  A `Queue` option string quoted by hand to keep its commas together now reaches `Queue` with the quotes.
- Code that put arguments in the application name: nothing runs, and `ExecAsync` throws
  `AgiApplicationNotFoundException`. An empty application name throws the same exception instead of an `AgiException`
  carrying the `520` usage block.
- Code that passed `${...}` expecting the value: `EXEC` passes it as text, as it did before.
- The twelve activities that run an application (`DialActivity`, `QueueActivity`, `HoldActivity` and the others) send
  the same argument string as before. What they do changes only when a property holds a space, `"` or `\`.
- An `IAgiChannel` of your own: build the `EXEC` line the same way (see the sample under
  [`ExecAsync` returns the application's value](#execasync-returns-the-applications-value-and-a-missing-application-throws)).
- No signature changes, so nothing reports at compile time.

**What to do.** Pass the application name and the argument string separately, as you would write
`Application(arguments)` in the dialplan, with no quotes or escapes added for AGI. Before (2.11.x):

<!-- skip-doc-snippet -->
```csharp
await channel.ExecAsync("Set", "\"GREETING=hello world\"", cancellationToken); // hand-quoted for AGI
```

After:

<!-- skip-doc-snippet -->
```csharp
await channel.ExecAsync("Set", "GREETING=hello world", cancellationToken);
```

### An AGI environment block Asterisk would not write is refused

**What changed.** Before a script runs, Asterisk sends a block of `agi_<name>: <value>` lines, each variable once and
in a fixed order. Up to 2.11.x the reader kept the last copy of a repeated variable, and kept any other `name: value`
line too, so a value holding a line feed could add a line shaped like `agi_network_script` and choose the script the
server ran. From 2.12.0 the whole block is refused when:

- a line is not an `agi_` variable line (`agi_`, then ASCII letters, digits or `_`, then `:`);
- a variable comes twice; or
- a variable Asterisk writes comes after one it writes later.

The order is: `agi_network`, `agi_network_script`, `agi_request`, `agi_channel`, `agi_language`, `agi_type`,
`agi_uniqueid`, `agi_version`, `agi_callerid`, `agi_calleridname`, `agi_callingpres`, `agi_callingani2`,
`agi_callington`, `agi_callingtns`, `agi_dnid`, `agi_rdnis`, `agi_context`, `agi_extension`, `agi_priority`,
`agi_enhanced`, `agi_accountcode`, `agi_threadid`, then `agi_arg_1`, `agi_arg_2` and so on. Any of them can be
missing. An `agi_` variable that is not in this list is accepted once, anywhere.

| You use | On a refused block |
|---|---|
| `FastAgiServer` | runs no script, does not call your `IMappingStrategy`, logs one Warning with the rule broken and the line number, and closes the connection |
| `AgiRequest.Parse`, `FastAgiReader.ReadRequestAsync` | throws `AgiException` with the same reason |

**Who is affected.**

- A FastAGI peer of your own, such as a test double or a load generator, that repeats a variable, writes the variables
  in another order or adds lines that are not `agi_` variables: its connection is closed and no script runs.
- Code that calls `AgiRequest.Parse` or `FastAgiReader.ReadRequestAsync` with such lines: it now gets an exception.
- Calls from Asterisk are affected only when a value in the block holds a line feed.
- No signature changes, so nothing reports at compile time.

**What to do.** Write each variable once and in the order above, and catch `AgiException` where you parse a block
yourself. If the Warning appears for calls from Asterisk, look in the dialplan for what puts a line feed in the caller
number, the caller name or another value of the block, and remove it before the `AGI` step.

**What it does not catch.** A value holding two line feeds in a row (or with only carriage returns between them) ends
the block at the empty line inside it, and the lines before it can be ones Asterisk writes. A line feed in the last
value of the block can add a further `agi_arg_` line. Do not take a script's choice or its permissions from a value a
caller controls.

### AGI scripts and an activity's late endings leave the caller's context

**If you start a FastAGI server from a UI thread or another thread with a `SynchronizationContext`.** Up to 2.11.x its
scripts and its `IMappingStrategy` ran on that context, so the parts of two scripts that ran on it never ran at the
same moment. From 2.12.0 they run on the thread pool and can overlap. This includes a server that a .NET generic host
starts, through `AddVerbara` too, when you call the host's `StartAsync` from such a thread, as a WPF or WinForms
application does. Protect what your scripts share, and post to your UI thread what must run there. A host started from
a thread with no `SynchronizationContext` (a console application, a worker service, ASP.NET Core) does not change.

**If you await an activity from such a thread.** A `Completed`, `Failed` or `Cancelled` that the start reaches after
its first asynchronous step now arrives at `StatusChanges` off that thread, and so does the completion of
`StatusChanges` when you dispose an `ExternalMediaActivity` whose audio stream is connected. The `Cancelled` that
`CancelAsync` itself announces, or a disposal that has nothing to wait for, still arrives on the thread that called it,
unless an observer is handling another status at that moment. Post to your UI thread from the observer, and do not
block on it: the ending is announced before the start returns, and inside the activity's lock unless a disposal or a
`SetStatus` of your own announces it, so a UI thread that is cancelling the same activity, or is blocked on its
`StartAsync`, would wait for your observer while your observer waits for it.

### Starting a FastAGI server that already runs changes nothing

**What changed.** Up to 2.11.x a second `StartAsync` on a running `FastAgiServer` broke it. With a fixed port it threw
`SocketException`, marked the server `Faulted`, and the server soon stopped serving calls, with its port still open.
With port 0 it moved the server to another port and left the first one open. A stop after a second start on a fixed
port, or after starts that overlapped, could wait for good. From 2.12.0 the second start returns normally and nothing
changes, as in the SDK's other servers. When several starts overlap, one of them binds.

A start made while a stop is still ending now gives you a running server: the stop ends the server it found, not the
new one, so `State` can read `Listening` when `StopAsync` returns. Before, the new server ran while `State` said
`Stopped`.

**Who is affected.** Hosts that start the same server from two places, for example the hosted service and their own
code, or that restart it without waiting for the stop. Nothing reports a compiler error.

**What to do.** Nothing, unless you counted on that `SocketException` to learn that the server was already running:
read `IsRunning` first. A port that another process holds still throws it, and the server is then `Faulted` until you
stop it, as before.

### A script's cancellation callback that throws no longer breaks the server's stop

**What changed.** `FastAgiServer.StopAsync` cancels the token your scripts were given, and so runs the callbacks they
registered on it. Up to 2.11.x, one that threw made `StopAsync`, `DisposeAsync` and the end of an `await using` block
throw `AggregateException`, before the server had finished stopping: `State` stayed `Stopping` until another stop. From
2.12.0 the server stops, `State` reads `Stopped`, and the failures of all the callbacks are logged in one Error line:
`[AGI] A script's cancellation callback failed while the server was stopping`. An `OutOfMemoryException` from a callback
still reaches the caller inside an `AggregateException`, once the server has stopped.

**What it does not cover.** An `async` callback that throws after its first `await`: .NET raises that exception on the thread
pool, where it still ends the process. Catch it inside the callback.

**Who is affected.** Hosts with a script that calls `Register` on its `CancellationToken` with a callback that can throw.
Nothing reports a compiler error.

**What to do.** Nothing, unless you caught that `AggregateException` to learn of the failure: read the log line instead.

### A script's cancellation callback that throws no longer ends the process at the connection's time limit

**What changed.** When a connection has lasted `FastAgiServer.ConnectionTimeout`, 5 minutes by default, the server cancels
the token its script was given, and so runs the callbacks the script registered on it. Up to 2.11.x those callbacks ran on a
timer, and one that threw ended the host's process, with every other call in it. From 2.12.0 the script's token is
cancelled at the same moment, that connection ends as usual, the server goes on serving, and the failures of that
connection's callbacks are logged in one Error line:
`[AGI] A script's cancellation callback failed when its connection's time limit ran out`. An `OutOfMemoryException` from a
callback is logged in that line too: unlike a stop, a time limit has no caller to throw it to.

**What it does not cover.** An `async` callback that throws after its first `await`: .NET raises that exception on the thread
pool, where it still ends the process. Catch it inside the callback.

**Who is affected.** Hosts with a script that calls `Register` on its `CancellationToken` with a callback that can throw,
and that can last as long as `ConnectionTimeout`. Nothing reports a compiler error.

**What to do.** Nothing. If your host was restarted by its supervisor when this happened, look for the log line instead, and
fix the callback that throws.

### Nothing follows the `Cancelled` of an activity that was asked to stop

**If you derive your own activity and call `SetStatus`.** Once the activity has ended `Cancelled` because it was asked
to stop, or has been disposed, `SetStatus` does nothing; up to 2.11.x the late status reached your observers, or the
call threw `ObjectDisposedException`. If you used `SetStatus(ActivityStatus.Pending)` to start a cancelled activity
again, create a new activity instead: `StartAsync` now throws `InvalidOperationException` there. After `Completed` or
`Failed`, `SetStatus` still announces the status. When `CancelAsync` stops a starting or running activity, `Status`
reads `Cancelled` as it returns, even if your observers receive it a moment later because one of them is still handling
a status of yours. An ending your work wrote itself before anything asked it to stop stays the last status when you
then dispose the activity. `CancelAsync` leaves such an ending as it is and announces nothing, as before; an ARI
activity's `OnCancellingAsync` still runs.

**If one of your observers blocks on the activity's `StartAsync`.** An observer that waits for the start with `Wait()`,
`Result` or `GetAwaiter().GetResult()` while it handles a status your activity wrote with `SetStatus` from outside its
work, for example from an event handler or another thread, now waits for good if the activity is stopped meanwhile, by
`CancelAsync`, a disposal or the token you passed. The `Cancelled` follows the status your observer is handling, and the
start returns after the `Cancelled`. Up to 2.11.x that wait returned, because the `Cancelled` overtook the status your
observer was still handling. An observer that blocks on the start while it handles a status the work itself wrote with
`SetStatus` waits for good whether or not the activity is stopped: the start waits for the work, and the work waits for
the observer. So does one that blocks while it handles a `Completed`, `Failed` or `Cancelled` that the activity announces
itself. Both already waited for good in 2.11.x. `await` the start in the observer instead, or wait for it outside the
observer.

**If an activity's work returns normally when it is stopped.** Work that returns normally after `CancelAsync` or a
disposal asked it to stop ends `Cancelled`, where it could end `Completed`; after you cancel only the token you passed
to `StartAsync`, it still ends `Completed`.

### An activity can be disposed while it runs, and more than once

**If you dispose an activity while it runs.** It now ends `Cancelled`, and the pending `StartAsync` returns without
throwing; up to 2.11.x that start could throw `ObjectDisposedException` instead, so a `catch` you wrote for it is no
longer needed. You can dispose an activity more than once; a second call made while the first is under way can return
before the first has ended. A disposal does not wait for an observer that is handling a status: it returns, and the
`Cancelled` of a running activity and the completion of `StatusChanges` follow that status. As before, it does wait for
an observer that is still handling the current status it received as it subscribed.

While an observer is still handling a status of the activity's own when the disposal returns, `Status` can still be
read, `CancelAsync` returns and `StartAsync` can throw `InvalidOperationException` instead of `ObjectDisposedException`;
once `StatusChanges` has completed, all three throw `ObjectDisposedException`, which up to 2.11.x they did at once.

## Provider replies

### An unreadable Whisper, Azure Whisper or Google reply throws `SpeechProviderFailureException`

**What changed.** When `WhisperSpeechRecognizer`, `AzureWhisperSpeechRecognizer` or `GoogleSpeechRecognizer` cannot read
the reply body it received, `StreamAsync` throws `SpeechProviderFailureException` from the `await foreach`. In 2.11.x it
threw `JsonException`, whose message named an internal type and not the provider, and left out the body. The new
exception has `Provider` set to the recognizer's `ProviderName`, `Signal` set to `ErrorFrame` and `Code` set to `null`.
Its message carries the body verbatim, and `InnerException` is the `JsonException`. This covers the 2.11.0 case
(`{"text":null}`), the new required-field case below, and a body that is not JSON at all. A self-hosted
Whisper-compatible server that answers HTTP 200 `{"error":"failed to read WAV file"}` therefore reaches the caller, and
a `PipelineErrorEvent` subscriber, with that text in the message.

**Who is affected.** Code that enumerates `StreamAsync` on one of these three recognizers itself and catches
`JsonException`, as the 2.11.0 guide showed. Nothing reports a compiler error: against 2.12.0 that `catch` no longer
runs, and the exception escapes it. Through `VoiceAiPipeline` nothing changes: the pipeline still counts the
transcription as failed, publishes a `PipelineErrorEvent` and goes back to listening.

**What to do.** Catch `SpeechProviderFailureException`, the type every provider of this SDK raises for a failure,
instead of `JsonException`:

```csharp
using Verbara.Sdk.Audio;
using Verbara.Sdk.VoiceAi;

static async Task<string?> TranscribeAsync(
    SpeechRecognizer recognizer, IAsyncEnumerable<ReadOnlyMemory<byte>> audio, AudioFormat format, CancellationToken ct)
{
    try
    {
        await foreach (var result in recognizer.StreamAsync(audio, format, ct))
            return result.Transcript;

        return null;
    }
    catch (SpeechProviderFailureException)
    {
        // The message names the provider and carries what it replied: a failed transcription, not silence.
        return null;
    }
}
```

### A rejected or unanswered request to an HTTP speech provider throws `SpeechProviderFailureException`

**What changed.** The six providers that call their vendor over HTTP — `WhisperSpeechRecognizer`,
`AzureWhisperSpeechRecognizer` and `GoogleSpeechRecognizer` (`Verbara.Sdk.VoiceAi.Stt`), and
`AzureTtsSpeechSynthesizer`, `SpeechmaticsSpeechSynthesizer` and `LmntSpeechSynthesizer` on its HTTP transport
(`Verbara.Sdk.VoiceAi.Tts`) — now throw `SpeechProviderFailureException` from the `await foreach` when the vendor answers
with a status outside 2xx. In 2.11.x they threw the `HttpRequestException` of `EnsureSuccessStatusCode`, which no
`StreamAsync` or `SynthesizeAsync` contract listed, so a caller that caught the documented type missed every HTTP
rejection. The new exception has:

- `Signal` set to the new `SpeechProviderFailureSignal.HttpStatus`;
- `Code` set to the status as a string (`"401"`, `"429"`, `"503"`);
- a message naming the provider and carrying the start of the reply body (at most 512 characters, on one line, with
  the provider's own API key replaced by `[redacted]`), or saying the reply had no body;
- `InnerException` set to an `HttpRequestException` whose `StatusCode` is the same status.

A request that got no HTTP answer at all is a provider failure too. A refused or reset connection, a name that does
not resolve and a TLS failure, which threw `HttpRequestException` in 2.11.x, and the `HttpClient` timeout, which threw
`TaskCanceledException` (an `OperationCanceledException`, so it read as your own cancellation), now throw
`SpeechProviderFailureException` with:

- `Signal` set to `SpeechProviderFailureSignal.Transport`, the value a WebSocket provider already uses for a
  connection that died mid-session;
- `Code` set to `null`, because no complete answer arrived;
- `InnerException` set to the exception the `HttpClient` raised.

A reply cut off before it ended is the same `Transport` failure with no `Code`, even when its status line arrived.
Whisper, Azure Whisper and Google read the whole reply before judging it, so for them that includes a 4xx or 5xx whose
body was cut off, or a body not finished within the `HttpClient` timeout. Azure TTS, Speechmatics and LMNT over HTTP
stream the body: a connection that dies mid-body, which threw a raw `HttpIOException` in 2.11.x, now throws this
failure after the audio that did arrive. Their `HttpClient` timeout covers only the wait for the headers, so a body
that stalls after them still ends only when you cancel your token.

Only a token you cancelled still throws `OperationCanceledException`.

**Who is affected.** Code that enumerates `StreamAsync` or `SynthesizeAsync` on one of these six providers itself and
catches `HttpRequestException`, or reads its `StatusCode`, to handle a rejection or an unreachable vendor, or that
catches `OperationCanceledException` to handle a vendor that did not answer in time. Nothing reports a compiler error:
against 2.12.0 that `catch` no longer runs for a non-2xx reply or for a request with no answer. A `switch` over
`SpeechProviderFailureSignal` that lists every value without a default arm now misses `HttpStatus`. Through `VoiceAiPipeline` nothing changes: a failed
recognition or synthesis is still counted, still publishes a `PipelineErrorEvent`, and the pipeline goes on.

**What to do.** Catch `SpeechProviderFailureException` and read `Code` for the status, as for every other provider
failure; a `Transport` failure with no `Code` means the vendor could not be reached or did not answer. Drop the
`HttpRequestException` handler:

```csharp
using Verbara.Sdk.Audio;
using Verbara.Sdk.VoiceAi;

static async Task<bool> SpeakAsync(
    SpeechSynthesizer synthesizer, string text, AudioFormat format, Func<ReadOnlyMemory<byte>, ValueTask> play,
    CancellationToken ct)
{
    try
    {
        await foreach (var chunk in synthesizer.SynthesizeAsync(text, format, ct))
            await play(chunk);

        return true;
    }
    catch (SpeechProviderFailureException failure)
        when (failure.Code is "429" or "503" || failure.Signal == SpeechProviderFailureSignal.Transport)
    {
        // The vendor is busy, unreachable or silent: retry later. Every other code (401, 400, ...) needs a
        // configuration fix. A token you cancelled still throws OperationCanceledException, not caught here.
        return false;
    }
}
```

### A reply missing a field its contract requires is rejected

**What changed.** For the fields below, the vendor's published contract says the field is always sent. Up to 2.11.x a
reply that omitted the key, renamed it or changed its case was read as if the field were empty: an empty transcript,
no audio, a function call with an empty name. From 2.12.0 that reply is rejected:

| Surface | Required key | What you see when it is missing |
|---|---|---|
| Whisper, Azure Whisper | `text` | `StreamAsync` throws `SpeechProviderFailureException` (see [the unreadable-reply section](#an-unreadable-whisper-azure-whisper-or-google-reply-throws-speechproviderfailureexception)) instead of completing with no result. |
| Deepgram (Stt) | `channel.alternatives`, and `transcript` in each alternative | When `channel` is an object, the message is counted as unreadable and skipped; later results still arrive. |
| Speechmatics (Stt) | `language_pack_info.word_delimiter` | When the greeting carries a language pack, the greeting is counted and skipped; the session goes on with its default delimiter. |
| OpenAI Realtime audio delta | `delta` | The event is skipped, logged at Warning and counted on `openai_realtime.frames.unparseable`; the call goes on, without that audio chunk. |
| OpenAI Realtime transcript delta and final transcript | `delta`, `transcript` | The same skip; the call goes on, without that transcript event. |
| OpenAI Realtime function call | `call_id`, `name`, `arguments` | The same skip; no `IRealtimeFunctionHandler` runs and no function output is sent for that call. |
| OpenAI Realtime error | `error`, and `message` in it | A `RealtimeErrorEvent` is published whose message is the raw event, and no skip is counted. |

On the streaming providers the skip is counted on the provider's unreadable-message counter and does not end the
session. An explicit `null` is not a missing key: a `null` Realtime `error` or `error.message` still publishes
`unknown error`, and a `null` Speechmatics delimiter still selects the default. A key the SDK does not know is still
accepted.

**Who is affected.** Code that drives one of these surfaces against a server, proxy or saved reply that leaves out or
renames one of these keys. Against the vendors themselves nothing changes, because their contracts already send them.
Nothing reports a compiler error.

**What to do.** Make test doubles, saved replies and proxies keep these keys with their exact spelling. To notice a
skipped Realtime event, watch `openai_realtime.frames.unparseable`. A function call the vendor sent without its
`call_id`, `name` or `arguments` gets no function output from the bridge.

**What is still not checked.** Only the twelve keys in the table are checked. The other 61 reply fields the SDK reads
(35 speech-to-text, 20 text-to-speech, 6 Realtime) keep the 2.11.x behaviour: an absent, renamed or recased key takes
the field's default, and nothing reports it when the reply is read. They are left unchecked for one of two reasons: the
vendor's contract does not say the field is always sent, or the field sits in a message whose type is decided first,
where requiring it would reject other message types. AssemblyAI, Cartesia (speech-to-text and text-to-speech),
ElevenLabs and LMNT have no openly licensed machine-readable contract to check against, so none of their fields is
checked; Deepgram confidence and the Speechmatics transcript metadata are outside the checked set too. A key the SDK
does not know is still accepted, so this release does not detect a provider format change in general: keep an eye on the
transcripts and audio you get, not only on the counters.

## Circuit breaker

`CircuitBreakerState` now keeps a circuit's phase, its opening time and its probe's admission time in one value, and
every change of phase replaces that value in one atomic step from the exact value the call read. A call can no longer
act on a phase that changed under it, or read a phase without its time. Two outcomes of calls that overlap each other
change because of it; each is a narrow race, and neither changes a public signature. Every outcome not listed here is
what 2.11.x does.

### A probe whose circuit a failure re-opened is rejected

**What changed.** The call that takes the probe once the open window has elapsed reads the clock once more before
`ShouldAllow` returns, so that the probe's window runs from that reading. If the circuit moved in that gap, the call is
now decided by what it finds:

| Found in the gap | 2.12.0 | 2.11.x |
|---|---|---|
| A failure re-opened the circuit | rejected | admitted, when less than an open window had passed since the call took the slot |
| A success closed the circuit | admitted, as every call on a closed circuit is | admitted only when less than an open window had passed since the call took the slot |
| Another call took the slot over | rejected | rejected |

Rejected means what it means everywhere else: `false` from `CircuitBreakerState.ShouldAllow`,
`CircuitBreakerOpenException` from `ResiliencePolicy.ExecuteAsync`, and a skipped delivery
(`asterisk.push.webhooks.circuit.skipped`) in webhook delivery. In 2.11.x the admitted call ran against a circuit that
had just re-opened, and the next window's probe could land right after it: two calls reached the failing dependency in
one open window.

**Who is affected.** Only a call whose admission overlaps a failure of another call to the same key. Expect, in that
race, one more `CircuitBreakerOpenException` or skipped delivery and one fewer real call. Nothing reports a compiler
error.

**What to do.** Nothing. A direct caller of `ShouldAllow` already handles `false`; it now gets it in this case too.

### A failure that overlaps the taking of the probe re-opens the circuit

**What changed.** A failure recorded against an open circuit, at or above the threshold, reads the clock before it
decides. If another call takes the probe during that reading (the circuit moves from open to half-open), the failure now
re-opens the circuit for a full open window from a new clock reading, `RecordFailureReportingTrip` returns `true`, and
`circuit.opened` (and `asterisk.push.webhooks.circuit.opened` in webhook delivery) counts one opening. In 2.11.x the
failure returned `false`, moved nothing and counted nothing, and the probe went on.

The call that took the probe is rejected if it has not returned from `ShouldAllow` yet (the previous section). If it has,
its call runs, and its result lands on the re-opened circuit: a success closes it, and a failure leaves it open.

As in 2.11.x, a failure that read the circuit open and finds that a success closed it during the same reading opens the
closed circuit and counts the opening. With a threshold above one, that opening uses the failure's own count, taken
before the success reset it, so `ConsecutiveFailures` reads `0` on the open circuit. 2.12.0 keeps this behaviour
unchanged.

**Who is affected.** A reader of `circuit.opened` or `asterisk.push.webhooks.circuit.opened`, which can count one more
opening in this race, and a direct caller of `RecordFailureReportingTrip`, which gets `true` for it. Nothing reports a
compiler error.

**What to do.** Nothing in code. An alert on the rate of openings sees each such race as a real opening, which it is:
the circuit is open again for a full window.

## AudioSocket servers

### An AudioSocket session nobody serves is hung up

**What changed.** Up to 2.11.x both AudioSocket servers read a connection that no application ever touched and never
answered it, so the caller was held in silence until Asterisk's write failed or the caller hung up: `AudioSocket()` did
not return while the caller kept sending audio. In 2.12.0 each server hangs such a session up after a deadline. It
writes one AudioSocket hangup frame and closes the connection, so on Asterisk 20 and later `AudioSocket()` returns and
the dialplan continues. It logs one Warning naming the channel id and counts the session once.

| | Voice AI (`Verbara.Sdk.VoiceAi.AudioSocket`) | ARI (`Verbara.Sdk.Ari`) |
|---|---|---|
| Option | `AudioSocketOptions.UnservedSessionTimeout` | `AudioServerOptions.UnservedStreamTimeout` |
| Default | 60 s | 30 s |
| The clock starts | once every `OnSessionStarted` subscriber has returned and the server keeps the connection | when the stream is announced on `OnStreamConnected` |
| A touch, which cancels it for good | the first `ReadAudioAsync`, `WriteAudioAsync` or `HangupAsync` | the first `ReadFrameAsync` or `WriteFrameAsync` |
| Counter | `audiosocket.sessions.unserved` | `audio.streams.unserved`, tag `audio.transport=audiosocket` |
| Invalid value | the server's constructor throws `ArgumentOutOfRangeException` | `StartAsync` throws `ArgumentOutOfRangeException` |

Both options take a value more than zero and at most 4,294,967,294 ms (49.71 days), or `Timeout.InfiniteTimeSpan`.

- **A deadline for the first touch, not an inactivity timeout.** A session that was read, written (or, Voice AI only,
  hung up) once is never ended by it, however long it is quiet afterwards. A session that ends any other way before the
  deadline (the caller hangs up, its owner disposes it, the server stops) is not counted.
- **Voice AI: a subscriber still running serves the session.** The clock does not run until every `OnSessionStarted`
  subscriber has returned, however long one takes. The session broker's subscriber returns once it has started its
  handler: `VoiceAiPipeline` reads before that, so its sessions never start the clock, and `OpenAiRealtimeBridge` reads
  once its vendor connection is up, so the clock runs until then. The default is ten times the slowest time measured
  from a session's start to its first touch by the SDK's own consumers under load (a bridge whose vendor connection took
  about 5.6 s), rounded up; that is why it is not lower.
- **Voice AI: no subscriber at all ends every session at once.** A server with no `OnSessionStarted` subscriber now ends
  each session as soon as it is admitted, with one hangup frame and a Warning, as it already ended one whose every
  subscriber failed. `UnservedSessionTimeout = Timeout.InfiniteTimeSpan` does not change this: nobody could ever serve
  such a session.
- **ARI: a stream with no observer is kept until the deadline.** A consumer can find it through `GetStream` and read it,
  as `ExternalMediaActivity` does.
- **ARI: the AudioSocket server only.** `WebSocketAudioServer` reads the same `AudioServerOptions` and ignores
  `UnservedStreamTimeout`: a WebSocket stream nobody serves is kept as before.
- **ARI: `IdleTimeout` was documented as an inactivity timeout and never was one.** It bounds only the wait for an
  AudioSocket connection's identification frame and the read of a WebSocket connection's upgrade request; an identified
  stream that carries nothing is not closed by it, in 2.11.x or now. Its documentation says so from 2.12.0.
- **A first touch that comes too late.** Once the deadline has hung a session or stream up, a read ends as it does
  after any other ending (`ReadAudioAsync` ends; `ReadFrameAsync` returns an empty frame), and a write throws
  `ObjectDisposedException` without sending anything. A write that races the expiry and loses gets the same exception:
  the hangup frame is the last frame the server writes.

**Who is affected.** An application that keeps a session or a stream without reading or writing it for longer than the
default, for example one that parks a call and serves it later, and a Voice AI server run with no `OnSessionStarted`
subscriber. Applications that read or write within the deadline (the SDK's own pipeline, broker, bridge and
`ExternalMediaActivity` do, within a fraction of a second to a few seconds) see no difference. Nothing reports a
compiler error.

**What to do.** Watch the Warning (`was not served within UnservedSessionTimeout` / `was not read or written within
UnservedStreamTimeout`) and the counters. If an application touches its sessions later than the default, raise the
option above that delay. To keep the 2.11.x behaviour for a session nobody touches, set it to
`Timeout.InfiniteTimeSpan`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.VoiceAi.AudioSocket;
using Verbara.Sdk.VoiceAi.AudioSocket.DependencyInjection;

static void KeepUntouchedSessions(IServiceCollection services, AudioServerOptions ariAudio)
{
    services.AddAudioSocketServer(options => options.UnservedSessionTimeout = Timeout.InfiniteTimeSpan);
    ariAudio.UnservedStreamTimeout = Timeout.InfiniteTimeSpan;
}
```

A Voice AI server with no `OnSessionStarted` subscriber has no setting that keeps its sessions: subscribe the handler
that serves them.

### The Voice AI AudioSocket server's stop returns after every session's hangup

**What changed.** Up to 2.11.x `AudioSocketServer.StopAsync` (and its disposal) returned once it had ended its live
sessions, without waiting for their hangups. A session's hangup is raised by its read loop, so its
`audiosocket.connections.closed` count, its duration and every `OnHangup` handler could run after the stop returned.
That held most visibly for a session that had ended on its own just before the stop (the caller hung up or closed, or
its subscriber disposed it). In 2.12.0 the stop waits for the hangup of every session the server admitted: when it
returns, each one's close is counted, every `OnHangup` handler has returned and its place under
`MaxConcurrentSessions` is given back.

- **The wait is bounded.** It lasts at most about five seconds and ends early when the stop's token is cancelled. A stop
  that returns with hangups still running logs one Warning (`The stop returned with … session hangup(s) still running`)
  and does not throw.
- **A stop called from a hangup handler.** A stop called on an `OnHangup` handler's own thread does not wait for that
  handler's own session, so it does not wait for itself. A stop started on another thread (for example in `Task.Run`)
  that the handler then blocks on is waited for like any other: it waits for that handler's session up to the bound,
  and the handler stays blocked until then.
- **A subscriber still running is not waited for.** An `OnSessionStarted` subscriber that has not returned when the
  stop runs keeps running; its session is ended with one hangup frame, as before, and the subscriber sees it ended.

**Who is affected.** An application whose `OnHangup` handlers take long, or block: the server's stop, and so the host's
shutdown, now waits for them, up to the bound. An application that read the closed count, or relied on its hangup
handlers having run, right after the stop now finds them done. Nothing reports a compiler error.

**What to do.** Nothing, unless a hangup handler blocks. Keep hangup handlers short, and move slow work out of them;
the Warning names how many hangups the stop left running.

### A Voice AI AudioSocket session whose serving fails before it starts reading is released

**What changed.** When serving an admitted session failed before the session started reading (for example, a metric or
trace listener of the host's threw while the connection was counted or its span started), `AudioSocketServer` closed
the connection but never raised the session's hangup. Its channel id and its place under `MaxConcurrentSessions` stayed
held for the life of the server: a call coming back with the same channel id was refused after the same-id grace. In
2.12.0 such a session is ended with one AudioSocket hangup frame and its hangup is raised once: its close is counted
once, the channel id and the place are given back, its span is stopped, and the stop, which now waits for hangups
([previous section](#the-voice-ai-audiosocket-servers-stop-returns-after-every-sessions-hangup)), does not wait for it.
A host logger that throws while the failure is reported no longer keeps the session from ending, and a trace listener
that throws when a kept session's span stops no longer hangs up the call.

**Who is affected.** Only a host whose metric, trace or log listeners throw inside the server. Nothing reports a
compiler error.

**What to do.** Nothing. The failure is still logged at Error; fix the listener that throws.

## Servers and a failing host

### A host logger or metric listener that throws no longer stops an AGI, ARI or AudioSocket server

**What changed.** `Microsoft.Extensions.Logging` rethrows what a log provider throws to the code that wrote the line, and
a `MeterListener` callback runs inside the code that counts. Up to 2.11.x either failure could stop the server's own work
in `FastAgiServer`, the ARI `AudioSocketServer`, `WebSocketAudioServer` and `AriOutboundListener`, and the Voice AI
`AudioSocketServer`. The worst case was silent: a log sink that failed while a failed accept was being reported ended the
accept loop, so the server took no connection again while it still read as running. In 2.12.0:

- **A log line that fails costs that line.** Accepting, starting, serving, stopping and disposing go on as if it had been
  written. `StartAsync`, `StopAsync` and `DisposeAsync` of these servers no longer rethrow what the logger throws: a start
  whose port is bound returns normally and serves. The lost line is not reported anywhere.
- **A metric listener that throws costs that measurement** on the counts of refused connections, unserved streams, closed
  streams, transport failures, AudioSocket error frames, failures of the observers of the ARI servers and streams, and
  failures of the Voice AI server's `OnSessionStarted` subscribers (`audiosocket.subscriber_faults`); on what became of an
  AGI request (`agi.scripts.executed`, `agi.scripts.failed`, `agi.scripts.not_found`, `agi.hangups`,
  `agi.script.duration`); and when the Voice AI server's `audiosocket.sessions.active` gauge is published or withdrawn.
  On the count of an accepted AGI or Voice AI connection, of an opened stream, or of the frames and bytes one connection
  carries, it can still end that connection, never the server.
- **A listener that throws no longer hides a failure of your own code.** Up to 2.11.x, one that threw on
  `agi.scripts.failed` kept the script's exception out of the log, and one that threw on `agi.scripts.executed` made a
  script that had completed read as a connection error. One that threw on `audiosocket.subscriber_faults` kept the
  subscriber's failure out of the log and closed the connection of a call another subscriber was serving; after a
  subscriber that threw synchronously, the later ones were not called either.
- **An AGI connection is always closed.** A metric listener that throws on `agi.connections.accepted` ends that
  connection: closed, reported once at Error, with no script run.
- **An AGI `ConnectionTimeout` no timer accepts** (`TimeSpan.MaxValue`, say) now closes each connection with an error.
  Before, each connection was left open, with nobody serving it and nothing logged.
- **A null logger throws `ArgumentNullException` when the server is constructed.** Before, the first line failed instead.

None of these guards catches an `OutOfMemoryException` that reaches it as such. One raised inside a log provider does not:
`Microsoft.Extensions.Logging` wraps it in an `AggregateException`, so it costs the line like any other provider failure.

**Who is affected.** Hosts whose log provider or metric listener can throw, for example on a full disk; hosts that set an
AGI `ConnectionTimeout` longer than a timer accepts (4294967294 ms, about 49.7 days); and code that builds one of these
servers with a null logger. Nothing reports a compiler error.

**What to do.** Watch your log provider's own health: do not count on an exception from one of these servers to learn that
it fails. For an AGI connection without a time limit set `ConnectionTimeout` to `TimeSpan.Zero`, not to a very large value.

## Span tags

### The `live.server` span tag is removed

**What changed.** The `live channel-reconcile` and `live state-load` spans no longer carry `live.server`. The tag held
the Asterisk version, not a server identity, and 2.11.0 marked it obsolete. The spans keep `server.id`, the pool id,
which 2.11.0 added on `live channel-reconcile`, `live state-load` and `live originate` when the server is in a
`VerbaraServerPool`; a standalone server's spans carry neither tag. The `live.server.subscriber_faults` counter is a
meter instrument, not this tag, and is unchanged.

**Who is affected.** A dashboard, query or alert that reads `live.server`. Nothing reports a compiler error and no
public symbol changes: against 2.12.0 the tag is simply absent, so a filter on it matches no span, and a group-by on it
puts every span in one empty bucket.

**What to do.** Filter and group on `server.id` to tell pooled servers apart. If you read `live.server` for the
Asterisk version, read `VerbaraServer.AsteriskVersion` instead, or record it on your own resource attributes.

## Meter instruments

### The conference subscriber-fault counter is renamed

**What changed.** The counter of `ConferenceManager` subscriber failures on the `Verbara.Sdk.Live` meter is
`live.conferences.subscriber_faults`. In 2.11.x it was `live.meetme.subscriber_faults`. The rename is made in one
step: 2.12.0 never publishes the 2.11.x name, so no failure is counted twice. What the counter counts, its unit
(`faults`) and its description are unchanged, and the meter keeps the same number of instruments. Its siblings are
named the same way: `live.channels.subscriber_faults`, `live.queues.subscriber_faults`, `live.agents.subscriber_faults`
and `live.bridges.subscriber_faults`.

**Who is affected.** A dashboard, query or alert that reads `live.meetme.subscriber_faults`. Nothing reports a
compiler error and no public symbol changes: against 2.12.0 that series simply stops, so a query on it reads 0 and an
alert on it never fires. A query that sums every instrument of the `Verbara.Sdk.Live` meter ending in
`.subscriber_faults` reads the same total as before.

**What to do.** Read `live.conferences.subscriber_faults` instead. A dashboard that spans the upgrade can read both
names, since each release publishes only one of them.

## Call sessions

### A successful attended transfer into a bridge returns the call to connected

**What changed.** When Asterisk reports a successful attended transfer (`AttendedTransfer` with `Result: Success` and
`DestType: Bridge`) whose destination bridge already holds two or more of the call's channels, the call goes back to
`Connected` at the transfer itself: one `CallTransferredEvent`, then one `CallConnectedEvent` with the same timestamp
and a `WaitTime` of zero. That connection names no member, so `CallSession.AgentId` and `AgentInterface` are `null`
after it. The destination is already in the bridge when Asterisk reports the transfer, and nothing
after the report announces a connection, so up to 2.11.x the call stayed `Transferring` for the rest of its life and
ended `Failed`, with the hang-up cause it read (normally 16). In 2.12.0 it ends as a connected call does: `Completed`
when its legs clear normally. The return to connected is a connection, not a resume, and raises no
`CallResumedEvent`. A transferer whose hold had no end of hold before the transfer stops counting when its channel hangs
up just after the transfer; see
[A held channel's hold ends at its hang-up while the call goes on](#a-held-channels-hold-ends-at-its-hang-up-while-the-call-goes-on).

`BridgeTransferInfo` gains `DestinationBridgeId` (Asterisk's `DestBridgeUniqueid`). `BridgeManager` has two
`OnAttendedTransfer` overloads: the 2.11.x one, which takes no ids, and one that takes the three channel ids and the
destination bridge, which the server's own dispatch calls. No overload takes the channel ids without the destination
bridge.

Every other transfer keeps the 2.11.x behaviour: a transfer that did not succeed, a transfer to an application, a report
that names no destination bridge, a destination bridge holding fewer than two of the call's channels, and a call that is
on hold when the transfer is reported stay `Transferring` until a later report returns them. A blind transfer is
unchanged.

**Who is affected.** Code that reads the state of a call after an attended transfer, counts `CallConnectedEvent`s per
call (an attended transfer now adds one, as a blind transfer already did), or reads the final state of a call that was
transferred: a transfer that ended `Failed` with cause 16 in 2.11.x now ends `Completed`.

**What to do.** Treat `Connected` after a `CallTransferredEvent` as the transfer's success. If you counted the extra
`Failed` endings of transferred calls as failures, stop: they were successful transfers.

### A connected inbound call ends on its caller's own hang-up cause

**What changed.** Up to 2.11.x a connected call ended on the cause of its last departure: the leg that hung up last
decided `Completed` (cause 16) or `Failed` (any other cause). In 2.12.0 a connected inbound call that the session engine
observed whole ends on the cause of its caller's own channel:

| The call | 2.11.x | 2.12.0 |
|---|---|---|
| The caller hangs up with 16, the agent's leg then clears with 21 | `Failed`, cause 21 | `Completed`, cause 16 |
| The caller's channel hangs up with 21 (or 17, 34, …), the agent's leg then clears with 16 | `Completed`, cause 16 | `Failed`, cause 21 |
| The caller's channel reports cause 0 | the last departure's cause | the last departure's cause: 0 decides nothing |

The final state still follows the state table: a call still reported transferring ends `Failed`, as before.

The caller's own cause decides only a call the session engine observed end to end and whose caller is still the
channel that created it: opened live from its creating channel, which arrived ringing, under an attachment already
installed, never detached or re-attached, on the same server instance over the SDK's own AMI connection, without a
reconnect, a dropped event, a failed session handler or connection observer, or an `Events` or `Filter` action on that
AMI session, with no other channel of the call joining a queue, no conversation going on after the caller hung up, and
not restored. Any other call ends as in 2.11: on the last departure when it ends connected, on the waiting caller's
cause when it ends waiting in a queue or left alone. An originated call (an AMI `Originate`) is one of them: the rule
covers inbound calls only.

**Who is affected.** Code that counts `Failed` endings, reads `HangupCause` of connected calls, or reports per-leg
causes as the call's.

**What to do.** Read `Completed`/`Failed` of a connected inbound call as what its caller's channel reported. If you need
the agent's leg cause, read it from the leg's own `Hangup`.

### A call with two overlapping holds stays on hold until its last held channel is resumed

**What changed.** `HoldTime` is the union of the hold intervals of the call's channels. A second hold while one runs
joins it; an end of hold of a channel that is not held ends nothing; and `CallResumedEvent` is raised once, at the end
of hold of the last held channel. Up to 2.11.x the first end of hold resumed the call and stopped the clock, although
another channel was still held. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0, in both orders of the two ends of hold.

**Who is affected.** Code that reads `State == OnHold`, `HoldTime` or `TalkTime` of a call on which both parties put
each other on hold, or that pairs `CallHeldEvent` with `CallResumedEvent`.

**What to do.** Nothing, unless you resumed your own hold timer at the first `Unhold`: resume it at
`CallResumedEvent`.

### A held channel's hold ends at its hang-up while the call goes on

**What changed.** Asterisk sends no `Unhold` for a held channel that hangs up. Up to 2.11.x that channel's hold ran
until the call ended, so after an attended transfer in which the transferer had put the call on hold, `HoldTime` kept
growing through the whole conversation that followed the transfer. In 2.12.0 the hold of a held channel ends at its
`Hangup` when the call goes on: `HoldTime` counts only to that hang-up. On the recorded attended transfers (Asterisk
22.12.0, 23.6.0 and 24.0.0, an agent transferring the caller and a caller transferring its agent) the hold lasted about
2.5 s and the call went on about 1.5 s after the transferer hung up; 2.11.x reported about 4.0 s of hold. While another
channel of the call is still held, the hold goes on. A call that ends at that hang-up stops its hold at the ending, as
before.

The hang-up moves no state and raises no notification: a call on hold stays `OnHold` until a later report moves it,
and a later hold of another of its channels counts again without a second `CallHeldEvent`. `TalkTime` grows by what
`HoldTime` no longer counts.

A hold starts and ends on the SDK's own clock when it handles Asterisk's report, as in 2.11.x. If the process or its
host is paused while a report waits, `HoldTime` is off by that pause.

**Who is affected.** Code that reads `HoldTime` or `TalkTime` of a call one of whose held channels hangs up before
the call ends, most often a call transferred by a party that had put it on hold.

**What to do.** Nothing, unless you stored hold durations computed by 2.11.x and compare them with 2.12.0's: those
calls now report less hold time and more talk time.

### A caller who leaves a queue by its exit key ends the visit unanswered

**What changed.** A queue's exit key (a `Queue()` with a `context` option, the caller pressing a key) makes app_queue
report a leave with no abandon before it, at another dialplan location than the join's. In 2.12.0 such a leave ends the
visit unanswered: the call no longer waits in `Queued` to its end. A call that was connected before the visit is left
alone at the leave (see [the next section](#a-call-whose-other-party-leaves-is-left-alone)); a call never connected
returns, at its caller's next report, to the state it had before the visit. The new `QueueSession.CallsLeftByKey`
counts such visits, once, at the leave; app_queue counts them neither answered nor abandoned, and so do
`CallsAnswered` and `CallsAbandoned`. A leave is judged by its location only while no event may have been lost since the
visit opened (no reconnect and no event dropped by the connection's full event buffer); otherwise it is counted
abandoned at the call's next join or ending, as before. `CallsOffered` equals answered + abandoned + left by key +
waiting only for a settled set of visits within one metrics window. A visit first seen in a queue snapshot (for
example after a reconnect) is outside that set. One that a member answers is counted offered and answered, as usual. For
one that no member answers the join location is unknown, so a leave with no abandon report is not judged a key exit, and
the visit is counted offered and, unless an event may have been lost since, in no other term.

**Who is affected.** Code that reads a call's state after a key exit, or that reconciles `CallsOffered` against the
other counters.

**What to do.** Add `CallsLeftByKey` to any sum of a queue's outcomes.

### A call only the PBX answered is not connected

**What changed.** A call answered only by the PBX itself (an IVR, an announcement, a `Dial()` nobody answered followed
by `Answer()`) no longer counts as connected. Its caller's answer is recorded once, in the new
`CallSession.PbxAnsweredAt`, and saved with the call; it moves no state. Up to 2.11.x:

| The call | 2.11.x | 2.12.0 |
|---|---|---|
| An IVR call that hangs up with cause 16, never dialing anyone | `Completed`, `ConnectedAt` = the answer, a `WaitTime` and a `TalkTime` | `Completed`, `PbxAnsweredAt` = the answer, no `ConnectedAt`, `WaitTime` or `TalkTime` |
| A `Dial()` nobody answered, then the dialplan's `Answer()`, then a normal hang-up | `Connected` at the answer, one `CallConnectedEvent`, `Completed` | stays `Dialing` (`Ringing` if the dialed party rang), no `CallConnectedEvent`, `Failed` |

The answer is read as the PBX's only when every dial the caller's channel placed ended unanswered, no queue visit of
the call is open, the call was never connected, and the engine saw the call whole up to that answer. Otherwise (an event
lost, a reconnect, a restored call) the call ends as in 2.11: the answer is back-filled as the connected time, and
`PbxAnsweredAt` is still kept. An answer the engine cannot vouch for (a reload, the first attach's walk, a wrapped
`IAmiConnection`, an `Events` or `Filter` action, a detach, another server instance, a handler or observer fault, a
caller moved to another channel) is handled as before and records no `PbxAnsweredAt`.

**Who is affected.** Dashboards that count IVR calls as answered, sum talk time over them, or count
`CallConnectedEvent`s per call.

**What to do.** Read `PbxAnsweredAt` for "the PBX picked up", and `ConnectedAt` for "a person answered".

### An answered call whose hang-up reports no cause ends completed

**What changed.** Asterisk reports hang-up cause 0, "not defined", on some ordinary endings: the application of an
originate that returns, an AMI `Hangup` action that names no `Cause` on a channel that is in no bridge. A call that was
answered while still in its initial state (an IVR, an announcement, a voice bot, an originate whose far end answers) and
that no dial or queue reached now ends `Completed` on cause 0, as it already did on cause 16. Up to 2.11.x:

| The call hangs up with cause 0 | 2.11.x | 2.12.0 |
|---|---|---|
| An originate whose far end answered | `Failed`, no `ConnectedAt` | `Completed`, `ConnectedAt` = the answer, a `TalkTime` |
| A call only the PBX answered | `Failed`, no `ConnectedAt` | `Completed`, `PbxAnsweredAt` = the answer, no `ConnectedAt` or `TalkTime` |
| A call nobody answered | `Failed` | `Failed` |

The third column of the second row holds when the SDK followed the call from its start to its end. If it lost an event,
reconnected or restored the call from a store, `ConnectedAt` is the answer, with a `TalkTime`, as on cause 16. A call restored
from a record that 2.11.x or earlier saved holds no answer, and still ends `Failed` on cause 0.

The cause that decides is the one of the call's last channel. `HangupCause` is still `NotDefined`: the SDK does not turn
it into `NormalClearing`. Any other cause of that channel still ends the call `Failed`, and so does cause 0 on a call that
was dialed, queued, left alone or connected, which includes a call the SDK first saw already answered, for example after a
restart of your host.

**Who is affected.** Dashboards and alerts on `sessions.completed` and `sessions.failed`, and code that reads `Failed` as
"the IVR, the bot or the broadcast did not work". The failed count drops and the completed count rises by the same number. An
originate whose far end answered also adds a `sessions.talk_time` sample, and counts wherever you read `ConnectedAt` as
"answered".

**What to do.** If you need the old split, or want to look for faults, read the calls that ended `Completed` with
`HangupCause == HangupCause.NotDefined`: an application that fails can leave its channel with cause 0 as well, and the
hang-up alone does not tell it from one that returned. A dialplan that ends in `Hangup()` reports cause 16.

**If you run a voice bot over `AudioSocket()`**, check those calls. Asterisk gives up on an `AudioSocket()` that sees no audio
in either direction for 2 seconds: a caller whose phone sends no audio packets (silence suppression, a call on hold) and a
bot that sends nothing. The application fails, the dialplan does not go on, and the channel hangs up with cause 0 (on Asterisk 22.12.0, 23.6.0 and 24.0.0).
Such a call counted as `Failed` up to 2.11.x and now counts as `Completed`, so an alert on `sessions.failed` no longer sees it. Alert
on `Completed` with `NotDefined` instead, or on Asterisk's own log line, `Reached timeout after 2000 ms of no activity`.

### A call whose other party leaves is left alone

**What changed.** The new state `CallSessionState.LeftAlone` (value 11, after `TimedOut`, so no other value moves) and
the new notification `CallLeftAloneEvent` name a call that was connected and whose caller's channel now runs its
dialplan with nobody else. A call enters it in two ways, each announced by one `CallLeftAloneEvent`:

- **After its bridge empties.** The caller's own channel leaves a bridge it leaves empty (the agent hung up first, as
  with `Dial(…,g)`), from `Connected` or `OnHold`, and the caller's next own report is a dialplan step (`Newexten`). A
  step that belongs to the caller's own hang-up does not count: a step into the `h` extension, and any step after
  Asterisk reported that the caller's hang-up has begun (its `SoftHangupRequest` or `HangupRequest`, or its
  `HangupHandlerRun`), such as the steps of a hang-up handler pushed with `CHANNEL(hangup_handler_push)`. So a caller
  with a hang-up handler whose agent hangs up first is not left alone, while a caller whose dialplan carries on after
  `Dial(…,g)` is, even when a hang-up handler runs later. A hang-up that begins after the call was left alone does not
  undo the entry. Up to 2.11.x the call stayed `Connected` and ended on its last departure.
- **At the leave of an unanswered queue visit.** A call that was connected before joins a queue, and the visit ends
  with nobody answering (a timeout or another abandon, then the leave; or the exit key). Up to 2.11.x the call waited in
  `Queued` until its caller's next report and then went back, silently, to the state it had before the visit
  (`Connected`, or `Transferring` after a blind transfer into the queue); with no such report it stayed `Queued` to its
  end. A caller that hangs up while it waits is not left alone at the leave: Asterisk reports its `HangupRequest`
  before the abandon and the leave, and the call ends with that hang-up as a connected call waiting in a queue does.

While left alone, an answer of the caller's channel, a hold, an end of hold or an entry into a bridge where nobody is
moves no state and publishes nothing. A hold reported while left alone counts in `HoldTime`, and so lowers `TalkTime`.
A return to `Connected` by a dial or a bridge names no member, so `CallSession.AgentId` and `AgentInterface` are `null`
after it.
The call leaves the state when:

| Report | New state | Notification |
|---|---|---|
| A dial of the caller's that someone answers (`DialEnd` with `ANSWER`), or the caller's entry into a bridge where someone already is | `Connected` | one `CallConnectedEvent`, naming no queue and no agent, whose `WaitTime` runs from the moment the call was left alone; `ConnectedAt` stays the first connection's |
| A queue join | `Queued` | one `CallQueuedEvent` |
| The caller's channel hangs up with cause 16 | `Completed` | `CallEndedEvent` |
| The caller's channel hangs up with any other cause, 0 included | `Failed` | `CallEndedEvent` |

A reload that no longer finds the call ends it `Completed`. A store keeps a left-alone call as `Connected` plus a mark,
so a process still on 2.11.x reads it as a connected call. A call that was never connected is never left alone.

**Who is affected.** Code that switches over `CallSessionState` (add the new value, or a `default` branch), counts
endings per state, reads a call's state after its agent hung up first or after a queue timeout, or expects a transferred
call to stay `Transferring` after the queue it was sent to times out.

**What to do.** Handle `LeftAlone` wherever you handle `Connected`: for most reports it is "connected, nobody with the
caller". Subscribe to `CallLeftAloneEvent` to see the agent's side end while the caller is still in the dialplan.

#### The entry after a bridge empties needs the `dialplan` class

Asterisk sends `Newexten` only to an AMI user whose `read` includes `dialplan` and whose event filter lets it through.
Without it, a call whose bridge empties stays `Connected` to its end, as in 2.11.x; the entry at an unanswered queue
visit's leave needs only the queue reports and still happens. The
[recommended filter of the troubleshooting guide](troubleshooting.md#the-cost-of-dialplan-and-a-filter-that-removes-it)
drops every `Newexten` on purpose; a host that uses it as written never sees the first kind of entry.

The engine tells you which applies, per server, from what arrives, without sending anything to the PBX:
`ICallSessionManager.GetDialplanStepReception(serverId)` returns a `DialplanStepReceptionInfo` whose `Reception` is
`NotYetObserved` after each login and when another server is attached under the id, `Receiving` once a dialplan step
arrives on that AMI session, and `NotReceiving` when a caller that arrived ringing on that session entered a bridge with
no step before it. `PreviousSessionReception` keeps the last value an earlier session verified. A server's
`NotReceiving` is logged at `Warning` (EventId 22, `DialplanStepsMissing`) once, and again only if steps had arrived in
between: `No dialplan steps arrive from server {ServerId}: …`; a later step logs once at
`Information` (EventId 23, `DialplanStepsArrive`). A reconnect that finds the same again logs nothing. An `Events` or
`Filter` action on the session does not hide a restriction. A server that carries only originated calls stays
`NotYetObserved`, since the judgement needs a caller the engine saw arrive, and so does a server whose connection is
not the SDK's `AmiConnection` (a wrapper of it included): its AMI sessions cannot be told apart. The method returns `null` for a
server the engine was never attached to. On the interface it has a default body that returns `null`, so an
implementation of your own that does not override it compiles unchanged and reports no reading; `CallSessionManager`
implements it. `DialplanStepReceptionInfo` is set through its properties (`ServerId`, `Reception`, `ChangedAt`,
`PreviousSessionReception`), not a positional constructor.

## Session stores

### A batch's later saves can start off the caller's context

**What changed.** The default `SessionStoreBase.SaveBatchAsync` no longer returns to the caller's
`SynchronizationContext`, or to its `TaskScheduler` when it runs on a custom one, between saves. Once a save has really
waited, the later ones start off it. They still run one at a time and in order.

**Who is affected.** A custom store that does not override `SaveBatchAsync`, is called from a thread with such a context
or from a task on such a scheduler, and counts on it in `SaveAsync`: it touches state tied to the context, such as a
UI-bound collection, or lets an exclusive scheduler keep its work from overlapping with other work. The Redis and
Postgres stores are not affected.

**What to do.** Post that work to the context yourself, or start it on the scheduler yourself, or protect the shared
state with a lock of its own. Put `ConfigureAwait(false)` on the store's own awaits: a save that starts on the context
and awaits without it still hangs a caller that blocks on the batch. The same applies to an `IAmiConnection`,
`IAriClient`, `IAriOutboundListener` or `IVerbaraServer` of your own, if you block on the hosted service that starts or
stops it.

### In Redis, an older session's ending no longer hides the live session with the same `linkedid`

**What changed.** One server can hold two sessions under one `linkedid`: a leg that outlives its ended call opens a
session of its own. Up to 2.11.x, when the older session's ending reached Redis after the newer session's live save (a
save resent after Redis restarted, a store that wraps the SDK's and waits before writing, or two processes watching one
server), it took that server's entry in the `linkedid` index. `GetByLinkedIdAsync` then returned the ended session in
place of the live one until the live session was saved again. In 2.12.0 an ending never takes the entry of another
session of that server that is live, with or without `ActiveRecordTtl`. The ended session still writes its own record,
and `GetAsync` finds it.

If the live session's process died without ending it, the `linkedid` lookups no longer return the ended session. With
`ActiveRecordTtl` set, the dead session's record expires and they answer `null`; without it, they keep answering the
dead live session until it is ended or deleted, as they already did for a session nobody ended.

**Who is affected.** A host on `Verbara.Sdk.Sessions.Redis` that calls either `GetByLinkedIdAsync` overload while one
server holds two sessions under one `linkedid`. Nothing reports a compiler error and no public symbol changes. The
check runs in the process that ends the session, so a 2.11.x process that saves to the same Redis still takes the entry
when it ends a session.

**What to do.** Move every process that saves to the same Redis to 2.12.0. Code that expected the `linkedid` lookup to
return a session it knows has ended should read that session with `GetAsync` and its id.

### A stored session that cannot be read is skipped by a list read and by the maintenance

**What changed.** The Redis and Postgres stores read each record of a list on its own. `GetActiveAsync`, the Redis
maintenance and the Postgres sweep skip a record they cannot read (one that is not valid JSON for this release, such
as one written by a later release, one with no session id, LinkedID or server id, or one that holds a null
participant, event or held channel, a participant without its unique id, channel or technology, a hold time too far
from zero to add to or take off, or a number that is no call state of this release; in Redis also a session key that
is empty or holds another type), log a Warning with its session id, and go on with the rest; up to 2.11.x one such
record could fail the whole read, and a state number no release has was read as a call that nothing could end. A
record that leaves out, or holds as null, its participants, events or metadata is read with none of them instead of
failing. The Postgres sweep reads the expired rows in session-id order, page after page, past every row it read, ended
or skipped; a page of rows it cannot read no longer stops it. A read of one session (`GetAsync`, either
`GetByLinkedIdAsync`) still throws on a record it cannot read, and now also on one with no session id, LinkedID or
server id, one with any of the unusable parts above, or one that holds a JSON `null` or an empty value, which up to
2.11.x it returned as a call with that part missing or null, or as no call (or, in a lookup, skipped as another
server's call).
A key that does not exist is still no call.

`DeleteAsync` of the Redis store removes a session whose record cannot be read, a key of another type included; up to
2.11.x it threw on a record it could not parse and on a key of another type, and the session stayed. The session's
entries in the LinkedID index go with it when the record still says its LinkedID. When it does not, they stay, and no
lookup answers with them. An entry that names another session is never removed. The Postgres store's `DeleteAsync` goes
by the row's key and never read the record.

The stored record also gains optional members (what the call knew of its queue visit, its holds and its answers), each
written only when it holds something. A 2.11.x process reads a 2.12.0 record, and the other way round.

**Who is affected.** A host that reads the active list or runs the store's maintenance across a rolling upgrade or a
rollback. Nothing reports a compiler error and no public symbol changes.

**What to do.** Nothing. Watch for the Warning: a record skipped on every run is one no process of yours can read, and
`DeleteAsync` with the session id it logs removes it. During a rolling upgrade, check first that no process of a later
release wrote it.

### In Postgres, a batch save that fails throws the database's error

**What changed.** `PostgresSessionStore.SaveBatchAsync` throws the exception that ended the batch. Up to 2.11.x, when the
connection was lost in the middle of a batch (Postgres restarted, for example), it threw an `ObjectDisposedException`
about its transaction, with the database's error only as the `InnerException`; when Postgres refused the commit, it
threw an `InvalidOperationException` about a completed transaction. Both are now the `NpgsqlException` that `SaveAsync`
already throws, usually a `PostgresException` with its `SqlState`.

**Who is affected.** Code that catches `ObjectDisposedException` or `InvalidOperationException` around a batch save of this
store for one of those two failures. Nothing reports a compiler error.

**What to do.** Catch `NpgsqlException`, and read `SqlState` or `IsTransient` before you retry. A batch that failed can be
saved again whole: each row is an upsert.

## Cluster locks

### `IDistributedLock` has a `TryReleaseAsync` that says whether it removed the lock

**Who this reaches:** a class of your own that implements `IDistributedLock` (a test fake included), in source or in an
already-built binary, and code that needs to know whether a release removed its lock. Code that only calls
`TryAcquireAsync` and `ReleaseAsync` keeps compiling, and a binary of it built against 2.11.x keeps loading. Two of its
releases now throw: one the database does not let through, and one on `InMemoryDistributedLock` with a cancelled token.
Both are described below.

`IDistributedLock` gains `ValueTask<bool> TryReleaseAsync(string resource, string owner, CancellationToken cancellationToken = default)`.
It returns `true` when that call removed the lock entry naming `owner`, including one whose expiry has passed and that
no other owner has taken; `false` when it removed nothing (the lock was never taken, was already released, or another
owner holds it). `false` also covers a lock the same owner acquired anew while the call ran, after its expiry or after a
removal; an implementation may keep that one. A call that throws after the release was sent leaves unknown whether the
lock it set out to release was removed: it may have been, or may still be after the exception. A later `false` does not
prove another owner took the lock. `ReleaseAsync` keeps its signature and removes the same entries without reporting.

`false` never means that the owner still holds the lock it set out to release. When the database refuses to delete the row
(a trigger or a row-security policy on `cluster_distributed_lock`), both methods of `PostgresDistributedLock` throw
`InvalidOperationException` and the row stays; up to 2.11.x `ReleaseAsync` returned as if it had released the lock. They
throw the same exception after 100 `DELETE`s in a row that removed nothing while the row still names the owner with the
same `acquired_at`. The likely cause is a trigger that writes the row again instead of letting it go; callers that renew
the same lock within milliseconds of each other while it is released can cause it too.

Neither method removes a lock the same owner acquired or renewed after the call ended or after its cancellation was
requested, whichever came first, so an owner may acquire its lock again right after a release that threw. An acquisition
that overlaps the release counts from the moment the store applied it, not from the moment it returned. Up to 2.11.x a
`PostgresDistributedLock` release that was still on its way to the server could remove that new lock. It now reads the
row's version first and deletes that version only, which costs a second round trip per release.

The member is abstract, so the change is source- and binary-breaking for an implementation of your own. Its source
reports `CS0535` (`'CustomLock' does not implement interface member 'IDistributedLock.TryReleaseAsync(string, string,
CancellationToken)'`) until it adds the member. A binary built against 2.11.x that holds it fails with
`TypeLoadException` when the class is loaded (`Method 'TryReleaseAsync' in type 'CustomLock' … does not have an
implementation`). So add the member, rebuild the assembly that holds the class, and deploy it together with 2.12.0.

Implement it as an atomic compare-and-remove, and return whether you removed the entry. Comparing `owner` alone is not
enough: in a remote store, a request that arrives after the call ended finds the entry the same owner acquired since, and
removes it. Read something that every acquisition and renewal changes (a row version, or a token written with each one),
check the cancellation token, and remove the entry only while it names `owner` and still carries the value you read. Send
that value with the removal; a script or subquery that reads it on the server reads the new one. When nothing matched and
the owner only renewed its unexpired lock, check the cancellation token again and repeat with the new value: a value read
after the cancellation may belong to a lock the owner acquired since. Limit those repeats, and throw at the limit. When
nothing matched and the entry still carries the value you sent, the store refused the removal: throw, do not return
`false`.

`InMemoryDistributedLock` also changes behaviour. A release that raced another owner's takeover of an expired lock could
delete the new owner's lock; it no longer does. A release of a held lock whose token is already cancelled now throws
`OperationCanceledException` and keeps the lock, as `PostgresDistributedLock` does; it used to ignore the token and
release. If a `finally` block releases with a token that may be cancelled, pass `CancellationToken.None`.

## NATS bridge

### A stopping NATS bridge sends or reports the events it holds

**What changed.** When its host stopped, the NATS bridge dropped the events still waiting for the broker, with no log
line and no count. With the broker up it could also close its connection before the last events were written. In 2.12.0
the stop sends what the bridge holds while it is connected, for at most two seconds and never past the host's shutdown
token. What it cannot send is added to `asterisk.push.nats.events.failed`, and one Warning gives the number. If the
broker is away, the stop does not wait. The Warning can also give 0: every event was handed to the NATS client, but the
broker did not confirm the last ones, for example because it was away at the stop or the bridge was disposed without one.

A bridge that was stopped can also be started again. In 2.11.0 the second start reused the connection that the stop had
closed, and every event failed. Now it opens a new one. A start waits for a stop that is still in progress, does nothing
if the bridge already runs, and throws `ObjectDisposedException` if the bridge was disposed.

An event that meets an `OutOfMemoryException` is still counted as failed at once, but the bridge no longer logs or swallows
that exception: it reaches `TaskScheduler.UnobservedTaskException`.

**Who is affected.** An alert on `asterisk.push.nats.events.failed` can now fire when a host stops during a broker
outage: those events were lost before too, uncounted. An alert on the Warning (event id 13) can fire with 0. A stop can
take up to two seconds longer if the broker is connected but does not answer. Nothing reports a compiler error.

**What to do.** Nothing, unless events must survive a restart: the bridge keeps them only in memory. An event published
while the host stops, for example in a service's `StopAsync`, is normally neither sent nor counted, whatever the order of
registration: publish what must arrive well before the host begins to stop.
`asterisk.push.nats.events.published` counts events handed to the NATS client, not events the broker received; its
description now says so.

## Dependencies

Four libraries the SDK depends on have a higher floor than in 2.11.0. Each section below has the same shape, and
restore names the package and both versions:

- A project that references the library itself at an older version fails restore with NU1605 (a warning the .NET SDK
  treats as an error), whether the version is on the `PackageReference` or in `Directory.Packages.props`.
- A project that pins it through central transitive pinning (`CentralPackageTransitivePinningEnabled`) fails with
  NU1109.
- A version in `Directory.Packages.props` for a package the project does not reference, without transitive pinning,
  pins nothing: restore takes the new floor.

### Npgsql 10.0.4 or later

**What changed.** `Verbara.Sdk.Data.Npgsql`, `Verbara.Sdk.Cluster.Postgres` and `Verbara.Sdk.Sessions.Postgres` declare
`Npgsql >= 10.0.4`. 2.11.0 declared `>= 10.0.3`.

**Who is affected.** An application that references or pins `Npgsql` 10.0.3, as above. An application that neither
references nor pins Npgsql below 10.0.4 sees nothing.

**What to do.** Move the pin to 10.0.4 or later. It is a patch release of the same library with no public API change.

### StackExchange.Redis 3.6.0 or later

**What changed.** `Verbara.Sdk.Sessions.Redis` declares `StackExchange.Redis >= 3.6.0`. 2.11.0 declared
`>= 3.4.35`. 3.6.0 fixes a bug of 3.0.7 and later in which a connection stops sending for good and every command on it
times out until the connection is replaced. 3.5.15, which it includes, addresses two advisories in the client:
[GHSA-xwcw-j975-4rq6](https://github.com/seredis/StackExchange.Redis/security/advisories/GHSA-xwcw-j975-4rq6) (a
hostile server could make the client buffer gigabytes for one reply) and
[GHSA-jjm8-4h9p-fx33](https://github.com/seredis/StackExchange.Redis/security/advisories/GHSA-jjm8-4h9p-fx33) (the
password could reach structured logs).

For the first, 3.5.15 adds a maximum reply size, and its default is 2 GiB: upgrading alone still lets a hostile server
make the client buffer up to that much for one reply.

3.6.0 requires `Microsoft.Extensions.Logging.Abstractions >= 10.0.16`. `Verbara.Sdk.Sessions.Redis` keeps one
floor for its six `Microsoft.Extensions.*` dependencies, so all of them rise from `>= 10.0.13` to `>= 10.0.16`. Every other package still
declares `>= 10.0.0`.

**Who is affected.** An application that uses `Verbara.Sdk.Sessions.Redis` and references or pins, as above, either
`StackExchange.Redis` below 3.6.0 or one of its `Microsoft.Extensions.*` dependencies below 10.0.16. Also an application
whose own code uses the client directly; the two changes most likely to reach it are:

- `RedisValue` equality, hashing and ordering treat numeric text the same way however the value is stored. A value made
  from a .NET string such as `"1,000"`, `"(5)"` or `" 5 "` is now compared as text, as one made from bytes already was,
  and no longer equals 1000, -5 or 5. Plain numeric text such as `"5."`, `"+5"` or `"1e2"` still equals 5, 5 and 100.
  Explicit conversions such as `(long)value` are unchanged.
- A new analyzer warning, `SER309`, marks `ConfigurationOptions.ToString()` and logged or printed uses of
  `IConnectionMultiplexer.Configuration`, whose text can hold the password. It fails a build that treats warnings as
  errors, even if the project does not reference StackExchange.Redis itself. Use `ToString(includePassword: false)`. It
  does not see a configuration string your code keeps in its own `string`.

**What to do.** Move the `StackExchange.Redis` pin to 3.6.0 or later and those `Microsoft.Extensions.*` pins to 10.0.16
or later. If you do not fully trust the Redis server or the network to it, add `maxReplySize=<bytes>` to the configuration
string you pass to `UseRedis`, above the largest reply you expect. Read the 3.5.0, 3.5.15 and 3.6.0 release notes if your
own code uses the library directly. If you give the client an
`ILoggerFactory` and authenticate with a password, follow GHSA-jjm8-4h9p-fx33 to check the logs you already have:
upgrading does not remove a password from them.

### NATS.Client.Core 3.4.1 or later

**What changed.** `Verbara.Sdk.Push.Nats` declares `NATS.Client.Core >= 3.4.1`. 2.11.0 declared `>= 3.3.2`.

**Who is affected.** An application that references or pins `NATS.Client.Core` below 3.4.1, as above.

**What to do.** Move the pin to 3.4.1 or later. It is a minor release: read its release notes if your own code uses
the library directly.

### OpenTelemetry 1.22

**What changed.** `Verbara.Sdk.OpenTelemetry` declares its five OpenTelemetry packages at `>= 1.22.0`
(`OpenTelemetry.Exporter.Prometheus.AspNetCore` at `>= 1.22.0-beta.1`). 2.11.0 declared 1.21.0 and 1.21.0-beta.1.
OpenTelemetry 1.22 changes four behaviours:

- The `HttpClient` the OTLP exporter creates no longer keeps cookies from the endpoint's responses.
- With `ExportProcessorType.Simple`, the OTLP exporter sends each span from a thread of the processor. The call that
  ends a span can return before the span is sent, and at most 2048 spans wait before further ones are dropped.
- `Baggage.Current` flows into an awaited method as a snapshot: a change made there no longer reaches the caller. The
  static `Baggage` helpers use an empty baggage you pass them, where they used `Baggage.Current`.
- On .NET outside Windows, with the experimental OTLP disk retry on, creating the exporter throws
  `UnauthorizedAccessException` when the retry directory, or one above it, is writable by its group or by other users,
  `/tmp` included.
- With batch export, the default, `ForceFlush()` waits for exports still in progress. It can take longer, or return
  `false` where it reported success too early.

**Who is affected.** An application that references or pins any of the five below 1.22, as above, or that pins another
OpenTelemetry package they need, such as `OpenTelemetry.Api`, below 1.22 with central transitive pinning (NU1109). For
the behaviours:

- one whose OTLP endpoint, or the load balancer in front of it, relies on a cookie it set (session affinity);
- one that sets `ExportProcessorType.Simple` and counts on a span being sent when it ends, for example in a
  short-lived process or a test;
- one that writes `Baggage.Current` in an awaited method and reads it in the caller, or passes an empty baggage to a
  static `Baggage` helper;
- one that turned on the disk retry (`OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY=disk`).

An application that calls `WithAllSources()` with `WithOtlpExporter`, `WithPrometheusExporter` or `WithConsoleExporter`
and does none of the above needs no change: the default endpoint, protocol, headers and timeout, the
`OTEL_EXPORTER_OTLP_*` settings and the SDK's metric names are the same.

**What to do.** Move every OpenTelemetry pin together, never one alone. Then, for what applies to you:

- Cookies: set a fixed one through `Headers` (`o.Headers = "Cookie=route=a"`), or give the exporter a client that keeps
  them through `HttpClientFactory`. Over HTTP/protobuf in a host that registers `IHttpClientFactory`, the exporter takes
  its client from there, and that client keeps cookies as before.
- `Simple`: call `ForceFlush()` on the `TracerProvider` where you need the spans sent, and check that it returned `true`.
- Baggage: return the changed baggage from the method and assign it to `Baggage.Current` in the caller. The AppContext
  switch `OpenTelemetry.Baggage.AllowUnsafeLegacyFlow`, set at startup, restores the old flow for the time being.
- Disk retry: point it at a directory only the application's user can write to, under parents that user or root owns.
  A directory an older version created keeps its permissions, so tighten it by hand. Where the platform sets the
  permissions of the volume (a Kubernetes `emptyDir`, an OpenShift volume) and nobody else can reach it,
  `OTEL_DOTNET_EXPERIMENTAL_OTLP_DISK_RETRY_CHECK_PERMISSIONS=false` turns the check off.

## Database schema

### Postgres migration 002

**What changed.** `PostgresSessionStoreOptions` gains `ActiveRecordTtl` and `CompletedRetention`, both unset by
default. With them, an active row whose process died is ended, and ended rows are deleted after the retention. They
read and write columns, a table and an index that the new script `002_add_session_owners.sql` adds.
`ActiveRecordTtl` takes at least 30 seconds and `CompletedRetention` more than zero; a value out of range throws
`OptionsValidationException` when the store resolves.

**Who is affected.** Only a host that sets either option. With both unset the store sends the same SQL as 2.11.x and
nothing in the schema has to change.

**What to do.** Before the first process that sets an option starts, apply `002_add_session_owners.sql` from the
package's `Migrations` folder. The 2.11.x processes can keep saving while it runs:

- Run each statement on its own, outside a transaction block (`psql -f` does this; do not pass
  `--single-transaction`). The index is built `CONCURRENTLY`, which Postgres refuses inside a transaction. A migration
  runner that wraps a file in one transaction must run the last statement by itself.
- The two `ALTER TABLE` statements briefly take an exclusive lock on the table. Set a `lock_timeout` if long
  transactions run against it.
- A concurrent index build that fails or is cancelled leaves an `INVALID` index, which `IF NOT EXISTS` then skips.
  Drop it with `DROP INDEX CONCURRENTLY` and run the last statement again.
- Set the same option values on every process of the deploy.

The [session store guide](session-store-backends.md#records-of-a-process-that-is-gone-activerecordttl) has how the
options behave and their limits.
