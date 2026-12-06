# Migrating to conference participants keyed by channel (2.9.0)

Required by the release cadence: a minor that carries a breaking change ships a migration guide.

`VerbaraServer.MeetMe` tracks ConfBridge conferences from `ConfbridgeJoin`, `ConfbridgeLeave` and,
new in 2.9.0, `ConfbridgeEnd`. Up to 2.8.0 it keyed each room's participants by user number.
ConfBridge sends no user number, so every participant was recorded as user 0: a room with two
participants reported one, and the first participant to leave removed the room while the other was
still talking. 2.9.0 keys participants by channel name.

> **Names from 2.12.0.** 2.11.0 renamed these types to `VerbaraServer.Conferences`, `ConferenceManager`,
> `ConferenceRoom`, `ConferenceUser` and `ConferenceUserState` (namespace `Verbara.Sdk.Live.Conferences`), and 2.12.0
> removed the `MeetMe*` names; see [Upgrading to 2.11.0](migration-2.11.0.md#vsdk0008). The prose below keeps the
> names of the release it describes; the compiled snippets use the current names.

## What changed

Two public members change shape, in `Verbara.Sdk.Live` (`Verbara.Sdk.Live.MeetMe`):

| Member | 2.8.0 | 2.9.0 |
|---|---|---|
| `MeetMeRoom.Users` | `ConcurrentDictionary<int, MeetMeUser>`, keyed by user number | `ConcurrentDictionary<string, MeetMeUser>`, keyed by the channel name of each participant's join |
| `MeetMeManager.OnUserLeft` | `(string roomNumber, int userNum)` | `(string roomNumber, string channel)` |

Three members are added:

- `MeetMeUser.UniqueId` (`string?`): the `Uniqueid` of the participant's join.
- `MeetMeManager.OnUserJoined(string roomNumber, int userNum, string channel, string? uniqueId)`:
  the overload `VerbaraServer` now calls. The three-argument `OnUserJoined` keeps its signature and
  leaves `UniqueId` null.
- `MeetMeManager.OnConferenceEnded(string roomNumber)`: what `VerbaraServer` calls on
  `ConfbridgeEnd`.

What the table now does:

- **Every caller counts.** Two participants in one conference are two entries, and `UserCount` is 2.
- **The first leave no longer removes the room.** A leave removes only the participant whose channel
  it names. The room is removed when its last participant leaves.
- **`UserJoined` and `UserLeft` are raised once per participant.** In 2.8.0 a second participant's
  join replaced the first under key 0 and raised `UserJoined` again for the same entry, and only one
  `UserLeft` was ever raised for the room.
- **The end of a conference raises `UserLeft` for whoever is still held.** On `ConfbridgeEnd`, each
  participant still in the room is set to `Left` and `UserLeft` is raised once for it, then the room
  is removed. On the wire the last participant's `ConfbridgeLeave` arrives before `ConfbridgeEnd`, so
  usually nobody is left by then and the end only removes what remains. An end for a room that is not
  held changes nothing, and a later join for the same conference creates the room again.
- **A leave or join with no conference or no channel is not applied.** It is logged at `Debug` under
  the `[CONFERENCE]` tag.

## Who is affected

- Code that indexes `Users` by `int` (`room.Users[0]`, `Users.ContainsKey(n)`, `Users.Keys` read as
  numbers). It no longer compiles (`CS1503` for an `int` argument).
- Code that calls `OnUserLeft(string, int)`. It no longer compiles either.
- Code that relied on a room vanishing at the first leave, or on one `UserJoined`/`UserLeft` per
  room. It compiles and now sees every participant.
- A binary built against 2.8.0 that uses either changed member fails at run time with
  `MissingMethodException` when it reaches that call. Recompile against 2.9.0.

Code that only enumerates `Users.Values`, reads `UserCount`, `Rooms` or `GetRoom`, or subscribes to
`UserJoined`/`UserLeft` compiles unchanged and gets the right numbers.

## Before and after

Reading the participants. 2.8.0, keyed by user number:

<!-- skip-doc-snippet -->
```csharp
// 2.8.0: every ConfBridge participant sat under key 0
var room = server.MeetMe.GetRoom("100");
if (room is not null && room.Users.TryGetValue(0, out var user))
{
    Console.WriteLine($"{user.Channel} is in room 100");
}

server.MeetMe.OnUserLeft("100", 0);
```

2.9.0, keyed by channel:

```csharp
using Verbara.Sdk.Live.Conferences;

static void ShowRoom(VerbaraServer server)
{
    var room = server.Conferences.GetRoom("100");
    if (room is null)
    {
        return;
    }

    Console.WriteLine($"room 100 holds {room.UserCount} participants");
    foreach (var (channel, user) in room.Users)
    {
        Console.WriteLine($"{channel} joined with uniqueid {user.UniqueId}, state {user.State}");
    }

    if (room.Users.TryGetValue("PJSIP/1001-00000001", out var one))
    {
        Console.WriteLine($"{one.Channel} is in room 100");
    }
}
```

Recording a leave yourself (only if you feed a `ConferenceManager` outside `VerbaraServer`), with the
`Channel` of the `ConfbridgeLeave`:

```csharp
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Live.Conferences;

static void Apply(ConferenceManager conferences, ConfbridgeLeaveEvent leave)
{
    conferences.OnUserLeft(leave.Conference ?? "", leave.Channel ?? "");
}
```

Counting with the events instead of the table:

```csharp
using Verbara.Sdk.Live.Conferences;

static void Watch(VerbaraServer server)
{
    server.Conferences.UserJoined += (room, user) =>
        Console.WriteLine($"{user.Channel} joined {room.RoomNumber}; {room.UserCount} now");
    server.Conferences.UserLeft += (room, user) =>
        Console.WriteLine($"{user.Channel} left {room.RoomNumber}; {room.UserCount} remain");
}
```

## `UserNum` and `UniqueId`

- **`UserNum` is `0` for every ConfBridge participant.** `ConfbridgeJoin` carries no user number
  (no `Usernum` header on Asterisk 20, 22 or 23), so there is nothing else to store. It is kept as
  what Asterisk sent and never identifies a participant. The key is the channel.
- **`UniqueId` is the join's `Uniqueid`.** It decides no replacement and no leave: a leave is
  matched by channel. It is null when the join carried none, or when the participant was recorded
  through the three-argument `OnUserJoined`. From 2.12.0 it also confirms a relief: a `Hangup` with
  `Cause: 0` removes the participant held under its channel only when the two unique ids are equal,
  or when the participant was held without one (next section).
- A second join for a channel already held in the room replaces that participant and raises
  `UserJoined` again; it does not add a second entry. From 2.10.0, when both joins carry a
  `Uniqueid` and they differ, the participant it replaced reads `Left` and `LeaveNotObserved` as
  `true`, with no `UserLeft`. Otherwise it is the same participant and reads as it did: the
  instance that join replaced keeps reading `Joined`, so hold the latest one.

## A participant whose leave names another channel

A leave removes only the participant whose join named the same channel. If a participant's leave
named a different channel, that participant would stay held, counted, and keeping its room alive.

What was measured on Asterisk 20.20.1, 22.10.1 and 23.4.1, with Local channels: every
`ConfbridgeLeave` (`ConfbridgeKick` of one participant, `ConfbridgeKick` of all, and a `Redirect`
out of the conference) named the channel and `Uniqueid` of the participant's own join. A participant
reached through a Local channel's `Dial` kept its name from join to leave. Asterisk refuses to move a
ConfBridge participant with `Action: Bridge` (`Unable to add Channel1 to bridge`), and no `Rename` or
masquerade frame reached a participant on any exit those versions allowed.

What was measured on Asterisk 20.20.1, 22.11.0, 23.5.0 and 24.0.0-rc2, with SIP participants, ten
runs per version and transfer:

- An attended transfer of a participant by `REFER` is announced: a `ConfbridgeLeave` for the
  participant, with its own channel and `Uniqueid`, and a `ConfbridgeJoin` for the channel that takes
  its place.
- An `INVITE` with `Replaces` is not announced. The participant that joined only hangs up, and the
  channel that takes its place sends no `ConfbridgeJoin`. Up to 2.11.x the old participant stayed
  held, counted and keeping its room alive, until `ConfbridgeEnd` for its conference removed it,
  raising `UserLeft` then; the new one appeared only at the next reload. If that end was missed too,
  for example while the AMI connection was down, the reload after the reconnect removed the old one
  (next section).
- A `ConfbridgeLeave` can arrive after its channel's `Hangup`: one leave of 760 did, 1.1 ms after it,
  on 23.5.0. So Live does not treat a participant's `Hangup` as its leave, and applies the
  `ConfbridgeLeave` that follows as observed. The one exception, from 2.12.0, is below.
- No frame renamed a participant on any of these exits, nor on a `Redirect` out of the conference.
  Asterisk refused to move a participant with `Action: Bridge`, `PickupChan`, `Pickup()` and an ARI
  move.

What was not measured: a masquerade that does take a participant out of a conference. If one
produced a leave under another channel name, the participant would stay held until `ConfbridgeEnd`
or the next reload removes it, as above.

### A relieved participant leaves at its `Hangup` (2.12.0)

The `Hangup` of a participant relieved by an `INVITE` with `Replaces` carries `Cause: 0`. On Asterisk
22.12.0, 23.6.0 and 24.0.0 it did in 120 of 120 reliefs, always with no leave, and no other exit of
a participant did, in 0 of 1,080 exits of 18 other kinds. From 2.12.0 that `Hangup` removes the
participant at once (`Left`, `LeaveNotObserved` `true`), and the server reads that room's listing to
find the channel that took its place:

- one relief pending and one new channel: `UserReplaced(room, relieved, successor)`, with no
  `UserLeft` or `UserJoined`;
- no new channel, in that listing and in the one asked right after it, or a listing that did not
  complete: `UserLeft`, not observed, and the successor appears at the next reload;
- two or more reliefs and at least one new channel, or one relief and two or more new channels:
  `UserReplaced(room, relieved, null)` for each, and the new channels are added with no event.

A new channel is one the room does not hold as the listing is applied; a channel it already holds,
by a join or by a reload's listing, is never new. So a successor that a reload after a reconnect
admitted first ends the relief as `UserLeft`, not observed, while the successor stays held. A listing
during which another relief of the same room was signed adds and announces nothing; the room is
listed again, and the listing asked after both resolves both, with no successor named.

A `Hangup` with any other cause, or none, still removes no participant. A `ConfbridgeLeave` that
arrives later for a relieved participant raises nothing. The contract, and how to keep a roster across
it, is in [the 2.12.0 migration guide](migration-2.12.0.md#a-participant-relieved-by-an-invite-with-replaces-leaves-its-room-at-its-hangup).

What Live still does not see:

- No exit with neither a leave nor a `Hangup` was found. On the same three images, a `BridgeKick` and a
  `ChannelRedirect()` from another channel came with a leave and `Cause: 16` in 60 of 60 each, and a
  re-`INVITE` with no common codec with a leave and `Cause: 38` in 60 of 60. An AMI `Bridge` or `Park`
  action on a participant was refused in 60 of 60 each, and the participant stayed in its room. An
  `INVITE` with `Replaces` on the SIP leg behind a `Local` participant leaves the participant in its
  room (120 of 120); the replaced leg hangs up with `Cause: 16`. If Asterisk has such an exit, it would
  leave the participant held until `ConfbridgeEnd` or the next reload.
- These exits were not driven: a re-`INVITE` or `UPDATE` that times out or is refused, an endpoint
  removed mid-call, a park by DTMF feature, an Asterisk restart or reload, a transport loss, session
  timers and ARI. None was driven under load. The worst any of them can do is leave a participant held,
  as up to 2.11.x, or announce a participant that did hang up as a leave not observed.
- A listing sent the moment the `Hangup` is read listed the successor in 180 of 180 reliefs, 60 of them under load.
  Under another load, or if a listing ever misses it, the relief resolves as a leave not observed and the
  successor appears at the next reload.
- A named successor is inferred, not reported: no field links it to the relieved participant. It can
  name the wrong channel only when a listing misses the successor and, within that listing's round
  trip (about 0.1 to 0.4 ms measured), another channel enters the room before its join is handled or
  a second relief's successor is listed before that relief's `Hangup` is handled.

## Reconnect

From 2.9.0 a reconnect no longer clears the conference table. The reload after it asks Asterisk
for its rooms (`ConfbridgeListRooms`, then one `ConfbridgeList` per room) and reconciles the table
against the answers:

- A room or participant Asterisk lists and the table lacks is added, with its muted and talking
  state from the listing, and raises no `UserJoined`.
- A participant the table holds and the listing no longer reports is removed and raises `UserLeft`
  once, whether its room is still listed or not. `No active conferences.` empties the table, with
  one `UserLeft` per participant it held.
- A participant held and still listed is kept; `UserStateChanged` is raised if the listing shows a
  different muted or talking state and no newer live report of that field arrived during the
  listing's read, including its dispatch wait. Mute and talking are checked separately; a repeated
  live report still protects its field, while the other field can refresh.

A live state report for a participant not yet held creates no participant or event. If it arrives
during a listing's read, a later admission from that listing uses the newer reported value silently.
A leave or conference end invalidates the old participant rows. A later live join retains its new
state and does not allow an older listing to restore participants from the ended room.

The listings need `reporting` in the AMI user's `write` line. Without it Asterisk refuses them
(`Permission denied`), the table keeps what it held, and the load logs the refusal at Warning once
per AMI session. If you reset per-participant state when the connection came back, as 2.8.0 needed,
you can follow `UserJoined` and `UserLeft` instead. A start of the server loads the rooms the same
way.

On 2.9.0 the two look the same to a `UserLeft` handler: a participant the reload found gone and
one Asterisk reported leaving. From 2.10.0 `MeetMeUser.LeaveNotObserved` says what Live observed:
`true` when a completed listing no longer reported the participant, whether it omitted the
participant or the room, `No active conferences.` included, and `false` when Live had observed a
`ConfbridgeLeave` for its channel name or the `ConfbridgeEnd` of its room before the removal.
Consumers cannot set it.

```csharp
using Verbara.Sdk.Live.Conferences;

static void WatchLeaves(ConferenceManager conferences)
{
    conferences.UserLeft += (room, user) =>
    {
        var source = user.LeaveNotObserved ? "found gone by Live" : "reported by Asterisk";
        Console.WriteLine($"{user.Channel} left {room.RoomNumber}: {source}");
    };
}
```

An inferred leave carries no Asterisk timestamp or reason: the moment `UserLeft` is raised is when
Live found the participant gone, not when the participant left.

`true` means Live had not applied the report when it removed the participant; it does not mean
Asterisk sent none: a report can arrive after the removal, and a leave Live could not match to a held
participant (a renamed channel, a reused name) is not observed, so the next reconciliation reads
`true`. Leaves are matched by channel name: a report that names a reused
channel is applied to the participant held under that name, which then reads `false` although it
did not leave.

On the queue side the same property exists on `AsteriskQueueEntry`, and `RemoveQueue` still raises
no `CallerLeft`: see
[A reload announces the callers and participants it finds gone](migration-2.9.0.md#a-reload-announces-the-callers-and-participants-it-finds-gone).

## Package validation against 2.8.0

If you run package validation with 2.8.0 as the baseline, `Verbara.Sdk.Live` reports two `CP0002`:

- `M:Verbara.Sdk.Live.MeetMe.MeetMeRoom.get_Users`
- `M:Verbara.Sdk.Live.MeetMe.MeetMeManager.OnUserLeft(System.String,System.Int32)`

Both are the intended breaks above. Package validation reports nothing for the added members,
`UserStateChanged` among them.

## Muted and Talking follow Asterisk

From this release `MeetMeUser.Muted` and `MeetMeUser.Talking` are set; before, both always read
`false`.

- `Muted` is set from the join's `Muted` header (an absent or unreadable value reads `false`), before
  `UserJoined` is raised, then by each `ConfbridgeMute` and `ConfbridgeUnmute` naming the
  participant. It is the participant's mute request as Asterisk reports it, not whether the
  participant is audible. A whole-room mute from the conference keypad sends no event; a reload reads
  the real state.
- `Talking` follows `ConfbridgeTalking`. Asterisk sends it only for a user profile with
  `talk_detection_events=yes`; without it `Talking` stays `false`.
- A mute, unmute or talking event for a participant the table does not hold creates no participant
  and raises no event; a listing being read can retain that report for its later admission.
- `MeetMeManager.UserStateChanged` is raised once when a participant's `Muted` or `Talking` changes;
  not for an event that leaves the value as it was, and not on the join.

If you read `ConfbridgeMute`, `ConfbridgeUnmute` or `ConfbridgeTalking` yourself to fill that state,
you can read the participant instead.

## What did not change

- `Rooms`, `GetRoom`, `UserCount`, `Clear`, `UserJoined` and `UserLeft` keep their signatures.
  `Clear` still raises nothing. From 2.10.0 it sets `Left` and marks `LeaveNotObserved` on each
  participant the table held, as a join with another `Uniqueid` does for the participant it
  replaces, with no `UserLeft`.
- The type names stay `MeetMe*` in 2.9.0 and 2.10.x. 2.11.0 names them `Conference*` and deprecates the
  `MeetMe*` names: see [the 2.11.0 guide](migration-2.11.0.md#the-conference-types-are-named-for-what-they-track).
