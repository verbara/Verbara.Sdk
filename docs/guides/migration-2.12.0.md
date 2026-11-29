# Upgrading from 2.11.x to 2.12.0

This is the one migration guide for 2.12.0. It has one section per change a reader may have to act on, and says who
each one reaches and what to do. The [CHANGELOG](../../CHANGELOG.md) has the full entry for each.

| Package | Change | Kind |
|---|---|---|
| `Verbara.Sdk.Live` | [The MeetMe names of the conference table are removed](#the-meetme-names-of-the-conference-table-are-removed) | removed types and member, BREAKING |
| `Verbara.Sdk.Live` | [`ConferenceManager` is sealed](#conferencemanager-is-sealed) | sealed class, BREAKING |
| `Verbara.Sdk.Activities` | [`MeetmeActivity` is deprecated for `ConfBridgeActivity`](#vsdk0010) | deprecated type (`VSDK0010` warning) |
| `Verbara.Sdk.Live` | [The `live.server` span tag is removed](#the-liveserver-span-tag-is-removed) | span tag removed (no compiler error) |
| `Verbara.Sdk.Live` | [The conference subscriber-fault counter is renamed](#the-conference-subscriber-fault-counter-is-renamed) | meter instrument renamed (no compiler error) |
| `Verbara.Sdk.Sessions.Postgres` | [Migration `002` before turning on record expiry](#postgres-migration-002) | new opt-in options, schema migration |

## Before you start: move every package at once

Move every `Verbara.Sdk.*` package to 2.12.0 together, then recompile. The packages are built and tested as one
release; a 2.11.x package loaded next to a 2.12.0 one is not a combination anything verifies.

## Deprecated surface removed

2.11.0 printed "Removed in Verbara.Sdk 2.12.0." in the warning of each symbol below, and linked the warning to its
id's heading in the [2.11.0 guide](migration-2.11.0.md#vsdk0008). Those symbols are gone. `VSDK0008` is retired:
nothing in the SDK carries it any more, so a `NoWarn` or `#pragma warning disable VSDK0008` you kept for it suppresses
nothing and can be deleted.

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

## Database schema

### Postgres migration 002

**What changed.** `PostgresSessionStoreOptions` gains `ActiveRecordTtl` and `CompletedRetention`, both unset by
default. With them, an active row whose process died is ended, and ended rows are deleted after the retention. They
read and write columns, a table and an index that the new script `002_add_session_owners.sql` adds.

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
