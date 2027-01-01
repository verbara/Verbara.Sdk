# Troubleshooting Guide

## Connection Issues

### AMI: Connection refused / timeout

**Symptoms:** `SocketException: Connection refused` or timeout on `ConnectAsync`.

**Checklist:**
1. Verify Asterisk is running: `asterisk -rx "core show version"`
2. Check AMI is enabled in `/etc/asterisk/manager.conf`:
   ```ini
   [general]
   enabled = yes
   port = 5038
   bindaddr = 0.0.0.0
   ```
3. Verify firewall allows port 5038
4. Check AMI user has correct permissions. `read = all` and `write = all` work, but grant only what the SDK uses: see [AMI: the classes the SDK's user needs](#ami-the-classes-the-sdks-user-needs).
   ```ini
   [verbara]
   secret = your_password
   read = system,call,agent
   write = agent,reporting,originate
   ```
5. Increase `ConnectionTimeout` if network is slow:
   ```json
   { "Asterisk": { "Ami": { "ConnectionTimeout": "00:00:10" } } }
   ```

### AMI: Authentication failed

**Symptoms:** `AmiAuthenticationException` after connect.

**Checklist:**
1. Verify username/password match `manager.conf`
2. Check `deny`/`permit` ACL in the AMI user section
3. Reload manager config: `asterisk -rx "manager reload"`. A reload does not end the session of an AMI user deleted from `manager.conf`: an application logged in as that user stays connected until its session ends, and is refused only when it logs in again.

### AMI: the classes the SDK's user needs

Asterisk checks each action against the `write` line of the AMI user and sends each event only to users whose `read` line holds its class. The actions the SDK sends on its own, with the classes Asterisk 22.12.0-rc2, 23.6.0-rc2 and 24.0.0-rc2 register them under (`manager show command <Action>`; the three agree):

| Action | Sent by | `write` needs one of |
|--------|---------|----------------------|
| `CoreSettings` | the connection, after login, to read the Asterisk version (if refused, it tries the CLI `core show version` through `Command`, which needs `command`, and then records the version as unknown) | `system`, `reporting` |
| `Status` | the live state's load and the reconciliation sweep | `system`, `call`, `reporting` |
| `QueueStatus` | the live state's load | none |
| `Agents` | the live state's load | `agent` |
| `Ping` | the heartbeat | none |
| `Originate` | `VerbaraServer.OriginateAsync` | `originate` |
| `Atxfer` | `AttendedTransferActivity` | `call` |
| `BridgeList` | the live state's load, after a completed `Status` | none |
| `ConfbridgeListRooms`, `ConfbridgeList` | the live state's load, after a completed `Status`, to restore the conference rooms; from 2.12.0 one room's `ConfbridgeList` after a participant's `Cause: 0` `Hangup`, to find the channel that relieved it (asked once more when it shows no new channel); and your code, if it lists conferences | `reporting` |

So `write = agent,reporting,originate` covers them, plus `call` if you run the attended-transfer activity; drop `originate` if you never originate through the SDK, and add the class of any other action your own code sends. For `read`, see [Missing events](#missing-events): `system`, `call` and `agent`, plus `dialplan` for the queue time-out count and, without the filter's `Newexten` line, for a live channel's current dialplan location.

A refused action is answered `Response: Error` / `Message: Permission denied`, and Asterisk also raises a `RequestNotAllowed` security event to every AMI session whose `read` includes `security`. A user without `reporting` is refused every conference listing, whether a room exists or not. The live state's load asks `ConfbridgeListRooms` on every load, so such a user costs one security event per load, the conference rooms are not restored after a reconnect, and the load logs `[LIVE] ConfbridgeListRooms refused: …` at Warning once per AMI session (Debug after that). Put `reporting` in the SDK's user's `write` line to restore the rooms.

**No AMI account is read-only.** Asterisk 22.12.0-rc2, 23.6.0-rc2 and 24.0.0-rc2 register 21 actions with no class at all, so any user that has logged in can run them, whatever its `write` line says, even an empty one. Most only read or manage the session (`Login`, `Ping`, `QueueStatus`, `BridgeList`, …), but eight change the server's state: `BridgeKick`, `BridgeDestroy`, `BridgeTechnologySuspend`, `BridgeTechnologyUnsuspend`, `QueueWithdrawCaller`, `QueueChangePriorityCaller`, `QueueReset` and `QueueReload`. They cannot be restricted by class: limit who can log in (`deny`/`permit`, the secret) instead of relying on `write` to make an account harmless.

### ARI: WebSocket connection failed

**Symptoms:** `WebSocketException` on `ConnectAsync`.

**Checklist:**
1. Verify ARI is enabled in `/etc/asterisk/ari.conf`:
   ```ini
   [general]
   enabled = yes

   [admin]
   type = user
   password = secret
   read_only = no
   ```
2. Check HTTP server in `/etc/asterisk/http.conf`:
   ```ini
   [general]
   enabled = yes
   bindaddr = 0.0.0.0
   bindport = 8088
   ```
3. Verify firewall allows port 8088
4. Reload: `asterisk -rx "ari reload"` and `asterisk -rx "http show status"`

---

## Event Issues

### Events dropped (AMI)

**Symptoms:** `[AMI_EVENT] Dropped` in logs, `ami.events.dropped` counter increasing with `reason=buffer_full`. The log reports an overflow as an episode: `[AMI_EVENT] Dropped: event_type=<type> channel=<channel>` at Warning for the first event the full buffer refuses, the same line at Debug for every later one, and one Warning with the count and the duration, `[AMI_EVENT] Dropped <n> events while the buffer was full (<ms> ms)`, when the buffer accepts an event again or is released (the session is lost, or your `DisposeAsync` or `DisconnectAsync` ends the connection). Count the drops on the summary line or on the counter, which still counts every refused event; the Warning lines no longer do. (`reason=caller_ending`, logged once per released buffer as `[AMI_EVENT] Discarded on caller ending: count=<n>`, is expected: your `DisposeAsync` or `DisconnectAsync` ended the connection with events still buffered, which it does not deliver — see [the migration guide](ami-caller-ending-buffered-events-migration.md). It needs no tuning.)

**Cause:** Event pump buffer is full. Subscribers are processing events slower than they arrive.

**Solutions:**
1. Increase buffer capacity:
   ```json
   { "Asterisk": { "Ami": { "EventPumpCapacity": 50000 } } }
   ```
2. Speed up event handlers — offload heavy work to background queues
3. Filter high-volume events (e.g., `VarSet`) early in your observer
4. Monitor with: `dotnet-counters monitor --process-id <pid> Verbara.Sdk.Ami`

A dropped `Hangup` makes the session sweep verify on its own, once the drop has been delivered through (the connection has dispatched every event it received up to it): the first tick after that sends one `Status`, tagged `sessions.trigger = event-loss` when no call's age prompted it first, and the call ends at that reconciliation, whatever its age (see [Session Reconciliation Sweep](#session-reconciliation-sweep)). Without Hosting, a reconciliation of your own ends it: from 2.11.0 `VerbaraServer.UnreconciledLossDelivered` says when to start it and `VerbaraServer.HasUnreconciledLoss`, read after it, whether the drop is still unreconciled (see [High-Load Tuning](high-load-tuning.md#session-reconciliation)); its `live channel-reconcile` span says whether the read covered the events received before its `Status` (`live.reconcile.covered`, with `live.status.refused`, `live.reconcile.deferred`, `live.reconcile.kept_stale` or `live.reconcile.overlapped` beside a `false`). Otherwise, with `Verbara.Sdk.Live` alone, the next reconnect's reload ends it.

See [High-Load Tuning Guide](high-load-tuning.md) for sizing recommendations, when a dropped `Hangup` is verified and what it costs, and the route without Hosting.

### Events dropped (ARI)

**Symptoms:** `ari.events.dropped` counter increasing with `reason=buffer_full`.

**Cause:** Same as AMI — the ARI event buffer was full, and each new event discarded the oldest one buffered. Measurements tagged `reason=caller_ending` are not this: they count the events still buffered when your own `DisconnectAsync` or `DisposeAsync` ended the connection, are expected, and need no tuning ([migration](ari-connection-state-and-accept-loop-migration.md#the-dropped-events-counter-counts-a-full-buffer-and-carries-a-reason)).

**Solutions:** Speed up or offload the observers, as for AMI; the ARI buffer's capacity is fixed. ARI typically has lower event volume than AMI. Alert on `reason=buffer_full` only.

### Missing events

**Symptoms:** Expected events never arrive.

**Checklist:**
1. Verify AMI user has `read = all` (or specific classes like `read = system,call,agent`: queue events are in the `agent` class, since `queue` is not an AMI class, and `system` carries `FullyBooted`, which the live state's load waits for). Without the `agent` class Asterisk sends none of app_queue's events, so the SDK sees a queued call as a plain dial: no `CallQueuedEvent`, no `QueuedAt`, no queue metrics, and no member in `CallSession.AgentInterface`
2. Check ARI application name matches your Stasis app
3. Ensure you subscribe before the events fire (subscribe before `ConnectAsync` or use `ReplaySubject`)
4. Events with both an `Event` and a `Response` header (`OriginateResponse`, `ChallengeResponseFailed`, a `UserEvent` sent with a `Response` header) were taken for responses and never delivered up to 2.6.1. Upgrade.
5. Every event of a session stopped after one `OnEvent` handler threw: up to 2.6.1 a throwing or faulting handler ended delivery silently. Upgrade; a failing handler is now logged as `[AMI_EVENT] OnEvent handler threw on <EventType>` at Warning, counted on `ami.events.handler_faults`, and delivery goes on.
6. `QueueSession.CallsTimedOut` stays 0 although callers time out of the queue: the AMI user lacks the `dialplan` class. app_queue reports a timeout only by setting `QUEUESTATUS` on the caller's channel, and Asterisk sends that `VarSet` only to a user whose `read` includes `dialplan` (`read = all` includes it). Without it the timed-out callers are still counted in `CallsAbandoned`; nothing else in the queue metrics needs the class. Add it behind the filter below. See [Queue metrics](../../src/Verbara.Sdk.Sessions/README.md#queue-metrics).
7. A caller who left the queue while the AMI connection was down keeps counting in `QueueSession.CallsWaiting` until the reload after the reconnect has read the queues: a completed `QueueStatus` that no longer lists the caller ends the wait and counts the visit abandoned. A reload whose `QueueStatus` did not complete closes nothing. An answer during the outage cannot be observed, so such a visit counts abandoned too.
8. An observer subscribed with `Subscribe(IObserver<ManagerEvent>)` misses what it should have done for some events, with nothing in the log: up to 2.7.0 an exception from its `OnNext` was swallowed without a trace. Upgrade; each failure is now logged as `[AMI_EVENT] Observer threw on <EventType>` at Warning with the exception and counted on `ami.events.observer_faults`. The observer stays subscribed and receives the next event; fix what throws.
9. A subscriber of `ICallSessionManager.Events` (or `IAgentSessionTracker.StateChanges`) misses notifications, the queue or agent metrics miss calls, or a call whose channels are gone keeps its session, its ending never saved: up to 2.8.x a subscriber that threw stopped that notification for every subscriber after it, the SDK's own trackers included, and the exception unwound through the engine's work for the call and through a reload's reconciliation. In 2.8.x, when a server event raised it, it showed only as `[AMI_EVENT] Observer threw on <EventType>`, naming the live state's AMI observer; before 2.8.0 it left no trace. Upgrade; each failure is now caught at the subscriber, logged at Warning as `A subscriber of the session events threw on <EventType> for session <SessionId>; …` (or `A subscriber of the agent state changes threw …`) with the exception, and counted on `sessions.events.subscriber_faults`; the others and the engine go on. A subscriber subscribed directly stays subscribed; one composed through an operator (`Where`, `Select`, `OfType`, …) is ended on its first failure, so subscribe directly and filter inside the handler. What a subscriber throws on another thread (`ObserveOn`, `async void`, `Task.Run`) is not caught. See [Domain Events](../../src/Verbara.Sdk.Sessions/README.md#domain-events).
10. An observer of `IAriClient` stops receiving events while the client reads `Connected`, and every other observer stops too, with nothing in the log: up to 2.9.x an exception from one observer's `OnNext` ended delivery for the rest of the connection, reconnects included, and one from `OnCompleted` left `DisposeAsync` before it released the client. Upgrade; each failure is now logged as `[ARI] Observer threw on <EventType>` at Warning and counted on `ari.events.subscriber_faults`, and delivery goes on.
11. A live channel's `Context`, `Extension` and `Priority` keep the values it was created with after a `Redirect`, a `Goto` or any later dialplan step, and its `ExtensionHistory` stays empty: the AMI user does not receive `Newexten`. Up to 2.9.x the table never read it; from 2.10.0 it follows every `Newexten` it receives, which needs the `dialplan` class in the user's `read` and a filter that lets `Newexten` through. The recommended filter below excludes it, on purpose: see [the cost of `dialplan`](#the-cost-of-dialplan-and-a-filter-that-removes-it). A caller ID set in the dialplan (`NewCallerid`, class `call`) reaches the channel's `CallerIdNum` and `CallerIdName` with no extra class. A session keeps the location and identity it opened with.
12. A `ChannelManager` subscriber (one of the seven channel events) misses nothing but logs `[CHANNEL] Subscriber failed: event=<Event> unique_id=<UniqueId>; the other subscribers still receive it` at Warning, counted on `live.channels.subscriber_faults` (meter `Verbara.Sdk.Live`): that subscriber threw. From 2.10.0 the failure stays with that subscriber: the later subscribers still receive the event, the table finishes its work (a reload's reconciliation included), and nothing is thrown from the call that made the change. Up to 2.9.x it skipped the later subscribers and was rethrown from that call, which an AMI connection then logged as `[AMI_EVENT] Observer threw on <EventType>`. Fix what throws.
13. An ARI outbound connection logs `[AriOutbound] OnConnectionAccepted observer threw on connection: …` or `[AriOutbound] Events observer threw on <EventType>: …` at Warning, counted on `ari.outbound.subscriber_faults` (meter `Verbara.Sdk.Ari`, tag `surface` `connection_accepted` or `events`): an observer of `IAriOutboundListener.OnConnectionAccepted` or of `AriOutboundConnection.Events` threw. From 2.11.0 the failure stays with that observer: the connection stays open, tracked (`ActiveConnectionCount`, `GetByApplication`) and read; the later observers are still told about the connection, the event or the end of the stream; an observer subscribed directly stays subscribed; and an observer that throws on the listener's completion does not keep `DisposeAsync` from finishing. A logger that throws while writing the Warning is ignored; the fault is already counted. `OutOfMemoryException` is not caught, only what throws on the delivering thread is, and a subscription composed through an Rx operator (`Where`, `Select`, …) is ended by that operator on its first failure, which is still counted and logged. **Up to 2.10.x** an `OnConnectionAccepted` observer that threw closed the connection it was told about and kept the later observers from it (`[AriOutbound] Connection error` at Error), an `Events` observer that threw on an event closed the connection, and one that threw on the completion kept the later observers from it. If your code threw from an observer to refuse a connection, refuse it in your own code instead: call `DisconnectAsync` on the connection, or restrict `AllowedApplications`.
14. A Voice AI session ends as failed, a turn gets no reply, a recognition or synthesis is counted failed with a `PipelineErrorEvent` that names the provider or the handler, or another subscriber of `VoiceAiPipeline.Events` or `OpenAiRealtimeBridge.Events` misses events, when one subscriber throws: up to 2.10.x the exception left the pipeline's or the bridge's loop, ended the session (`voiceai.sessions.failed`, `openai_realtime.sessions.failed`) and skipped the later subscribers of that event, and one thrown on the completion left `DisposeAsync`. On the pipeline's `TranscriptReceivedEvent`, `ResponseGeneratedEvent` and `SynthesisEndedEvent` it did not end the session: those are published inside the recognition, handler and synthesis steps, and the step took the exception for its own failure. It logged `VoiceAi pipeline error [<Stt|Handler|Tts>] …`, raised a `PipelineErrorEvent` naming the step, counted `stt.transcriptions.failed` or `tts.syntheses.failed`, and dropped the rest of the turn (no reply generated, or none spoken, or the turn left out of the history), so a dashboard on those signals sees fewer from 2.11.0. From 2.11.0 the failure stays with that subscriber: the others still receive the event, the session goes on and is not counted failed, and the failure is counted (`voiceai.pipeline.subscriber_faults` on meter `Verbara.Sdk.VoiceAi`, `openai_realtime.subscriber_faults` on meter `Verbara.Sdk.VoiceAi.OpenAiRealtime`) and then logged once at Warning with the exception: `VoiceAi pipeline event subscriber threw on <EventType>; …` or `[<ChannelId>] A Realtime event subscriber threw on <EventType>; …` (`completion` for one thrown at the disposal, which belongs to no call: the bridge's line then reads the channel id `00000000-0000-0000-0000-000000000000`). A logger that throws on that line is ignored. If your code ended a session by throwing from a subscriber, end it yourself: cancel the token you passed to `HandleSessionAsync`, or let the conversation handler return. Fix what throws.
15. An activity (`ActivityBase`, `AmiActivityBase`, `AriActivityBase` and every shipped activity) is stuck in `Starting`, `StartAsync`, `CancelAsync` or `DisposeAsync` throws an exception that is not the activity's, or a `StatusChanges` subscriber misses statuses, when another subscriber throws: up to 2.10.x a subscriber's exception, from the replay of the current status inside `Subscribe` included, left the call that raised the status, skipped the later subscribers, and on an ARI activity skipped `OnCancellingAsync`; one thrown on `InProgress` ended the activity `Failed` before it executed, and one thrown on `Completed` turned it `Failed`. From 2.11.0 the failure stays with that subscriber and the activity's work goes on: it executes, with its side effects (a dial dials), and ends `Completed`. The failure is **counted, not logged**, because the activity bases hold no logger: watch `activities.status.subscriber_faults` (meter `Verbara.Sdk.Activities`, which `VerbaraTelemetry.MeterNames` now lists), tagged `activity.type` with the activity's type name. Fix what throws.

These rules, for every subscriber surface above, hold for a subscription made directly on the surface: it stays subscribed after it throws. A subscription composed through an Rx operator (`Where`, `Select`, `OfType`, …) is ended by the operator on its handler's first exception (System.Reactive 7.0.0); its failure is still counted, and logged where the publisher logs, once, and the other subscribers go on. Subscribe directly and filter inside the handler to keep receiving. The plug-ins and internal types this rule does not cover are listed in [Where the subscriber rule does not apply](#where-the-subscriber-rule-does-not-apply).

#### The cost of `dialplan`, and a filter that removes it

The class carries every `VarSet` and `Newexten` of every channel. Measured on a test dialplan, it was 44 % to 51 % of all the events a `read = all` user received (Asterisk 18.26.4, 22.9.0 and 23.4.1); on queues with `setqueuevar` and `setqueueentryvar` on, adding it to a user's `read` added 125.5 % bytes (Asterisk 20.20.1, 22.9.0 and 23.4.1).

**Recommended:** read `dialplan` behind an `eventfilter` that drops the class's events except the `VarSet` of `QUEUESTATUS`, and passes every other event. The same text works on Asterisk 20, 22 and 23, whose `manager.conf.sample` documents this filter syntax. Put it in the AMI user's section of `manager.conf`:

```ini
; Without location tracking: drops every Newexten. Delete this one line to have live channels follow their
; dialplan location (Context, Extension, Priority, ExtensionHistory); that costs most of the class's volume.
eventfilter(action(exclude),name(Newexten)) =
; Drops every VarSet but QUEUESTATUS (the queue time-out count).
eventfilter(action(exclude),name(VarSet),header(Variable),method(regex)) = ^([^Q]|Q([^U]|$)|QU([^E]|$)|QUE([^U]|$)|QUEU([^E]|$)|QUEUE([^S]|$)|QUEUES([^T]|$)|QUEUEST([^A]|$)|QUEUESTA([^T]|$)|QUEUESTAT([^U]|$)|QUEUESTATU([^S]|$)|QUEUESTATUS.)
```

There are two profiles, and the filter as written is the first:

- **Without location tracking** (the recommendation): both lines. A live channel's `Context`, `Extension` and `Priority` stay those it was created with (or that a reload read), and its `ExtensionHistory` stays empty. Call sessions never see a call left alone after its bridge empties: such a call stays `Connected` to its end, and the session engine logs `No dialplan steps arrive from server {ServerId}: …` once per server at `Warning` (EventId 22). A call left alone at an unanswered queue visit's leave is still reported, since that needs only the queue reports. See [the left-alone state](migration-2.12.0.md#the-entry-after-a-bridge-empties-needs-the-dialplan-class).
- **With location tracking**: delete the `name(Newexten)` line and keep the `VarSet` line. Each `Newexten` then moves the channel's `Context`, `Extension` and `Priority` and adds a visit to its `ExtensionHistory` (the last 100 are kept). The price is the volume above: `Newexten` is one event per dialplan step of every channel, the larger part of the 44 % to 51 % the class adds.

The second line excludes every `VarSet` whose variable is not `QUEUESTATUS`; the pattern spells "not `QUEUESTATUS`" out because the filter's regular expressions have no lookahead. Behind it, on Asterisk 20.20.1, 22.9.0 and 23.4.1, the user received 1.28 % more bytes than the same user without `dialplan` (4.36 % more on calls that time out), and `CallsTimedOut` counted every timeout. The consequence: the user receives no other `VarSet` and no `Newexten`, so your own `VarSetEvent` observers see only `QUEUESTATUS`. No feature of the SDK reads another `VarSet`.

**What call sessions are defined over.** Sessions reads the call events Asterisk delivers to its AMI session, and its states, times and endings are defined over those events only. Any Asterisk-side setting that withholds a call event from that session (an `eventfilter` or `disabledevents` line in `manager.conf`, a `read` class without `call`, a Stasis message type declined in `stasis.conf`, or an `Events` mask or `Filter` set on the session) changes what Sessions reports, endings included. Give the AMI user the `call` class, add `dialplan` for the left-alone state after a bridge empties (a call left alone at an unanswered queue visit's leave needs only the queue reports), and do not filter call events. When an `Events` or `Filter` action is sent through the SDK's own connection, Sessions sees it and ends that AMI session's calls by the previous release's rule; a setting made on the Asterisk side it cannot see. Known limit: a setting that withholds both an attended transfer's report and the bridge reports of the parties who stay can make a call whose caller was replaced end on that caller's cause.

### A queue created after the load is missing

Asterisk sends no event when it creates a queue after Live's load (a `queue reload` that adds one, or a realtime
insert). Live asks for such a queue on its own, alone, the first time a queue event names it — a caller joining, a
member added, paused or changing device state — and admits its parameters, members and waiting callers without
reconnecting. A queue no event has named yet is found by an explicit refresh, which lists every queue and asks for
nothing else:

```csharp
using Verbara.Sdk.Live.Queues;
using Verbara.Sdk.Live.Server;

static async Task<AsteriskQueue?> RefreshAndFindQueueAsync(VerbaraServer server, string queueName,
    CancellationToken cancellationToken)
{
    await server.ReconcileQueuesAsync(cancellationToken); // QueueStatus only; no reconnect
    return server.Queues.GetByName(queueName);
}
```

A refused, cancelled or cut-short refresh removes nothing. Neither the refresh nor the queue Live asks for on its own
polls: a queue that is never named by an event and never refreshed stays unknown until the next reconnect's reload.
Live asks for a queue alone only after the AMI session's listing of every queue (the load, a reconnect's reload or a
refresh) has ended, however it ended, so when that listing was applied in full the events that arrive while Live starts
send no extra `QueueStatus`; when a handler, a cancellation or a refusal cut it short, each queue those events named
and the table does not hold listed is asked for alone once it ends. A queue removed with
`Queues.RemoveQueue` or `Queues.Clear` is listed again, with its members and callers, by the next event that names it.

### Shutdown waits for an event handler

**Symptoms:** `DisposeAsync` or `DisconnectAsync` of an `AmiConnection` takes as long as the event handler that was running when it was called.

**Cause:** the ending waits for the event being dispatched, so a handler doing long work holds it. An `OnEvent` handler has no way to learn that the connection is ending.

**Solution:** subscribe the handler with the overload that also takes a token. On an `AmiConnection` the token is cancelled when your own `DisconnectAsync` or `DisposeAsync` ends the connection, and by nothing else (not by a loss, a reconnect or a give-up). Pass it to the handler's work; dispose the subscription to remove the handler.

```csharp
static async ValueTask ArchiveAsync(ManagerEvent evt, CancellationToken cancellationToken) =>
    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken); // long work that honours the token

static IDisposable SubscribeArchiver(IAmiConnection connection) =>
    connection.Subscribe((evt, ct) => ArchiveAsync(evt, ct));
```

The ending still waits for the handler to return: the token asks it to stop, it does not abandon it. A handler that ends with `OperationCanceledException` once your ending has cancelled its token is not a fault (one Debug line, `[AMI_EVENT] Event handler stopped on the caller's ending`); any other failure is logged and counted as an `OnEvent` handler's is. Token handlers and `OnEvent` handlers are called in the order they subscribed. An `IAmiConnection` of your own that does not forward the overload (a wrapper that forwards only the other members) still delivers every event to the handler, through its `OnEvent`, but with a token that is never cancelled; forward `Subscribe(Func<ManagerEvent, CancellationToken, ValueTask>)` to the inner connection to pass the token on.

### What a Live event handler may do

The events of `ChannelManager` (`ChannelAdded`, `ChannelRemoved`, `ChannelStateChanged`, `ChannelDialBegin`, `ChannelDialEnd`, `ChannelHeld`, `ChannelUnheld`), `QueueManager` (`QueueUpdated`, `MemberAdded`, `MemberRemoved`, `MemberStatusChanged`, `MemberPaused`, `CallerJoined`, `CallerLeft`) and `ConferenceManager` (`UserJoined`, `UserLeft`, `UserStateChanged`; `MeetMeManager` before 2.11.0, the same manager) are raised with none of the manager's locks held, also when a reload's reconciliation raises them. The delivery rules below apply to these three managers.

`BridgeManager` and `AgentManager` also raise their events with none of their locks held, and isolate each subscriber as the last rule below says.

- **A handler may call into the manager**, on its own thread or by waiting for another thread that does: a live event method, a reload's reconciliation, `Clear`, `RemoveQueue`. These calls do not need the handler to release a manager lock.
- **Each manager queues notifications in the order of the changes it reports.** While earlier notifications finish within the one-second turn wait, a channel's admission is reported before its later changes and removal, a leave follows the join it ends, and a member's removal follows its addition.
- **A change no handler is subscribed to is not queued**, and costs nothing, in each of the three managers: a handler subscribed after the change does not receive it, as with any .NET event.
- **An outer call (one not made from a handler) raises its own notifications before it returns, on its own thread, if it claims them for delivery before a competing call's one-second wait expires.** A call paused after queuing a notification but before claiming it can lose that claim: once another call's wait expires, that call may adopt the unclaimed notification even while the original call is still active. The adopted callback runs on the adopting thread; its handler failure is reported as that subscriber's failure (one Warning) and is thrown from neither call. A pause alone does not cause adoption without another call delivering events.
- **An event waits for the earlier ones of the same manager to finish, for up to one second.** When a handler runs longer (for example, because it waits for another thread that calls into the manager), events of other threads may be raised alongside it once that second has passed. Strictly non-overlapping delivery is not guaranteed after that bound: a `ChannelAdded` held past it by an earlier subscriber can be raised after the same channel's `ChannelRemoved`, when another thread reported the hangup meanwhile. The session engine does not rely on the order (from 2.12.0): a channel whose removal reached it before its arrival opens no call, joins none and is not saved, where before it opened a second call for the `linkedid` that was announced started and never ended. A subscriber of your own that keeps state per channel should make the same check.
- **A call a handler makes into the manager**, on its own thread or on a thread or task it starts or awaits, is reported after that handler returns, and after the other subscribers of the event being raised, never nested inside it. Such a call can return before its notifications are raised.
- **A handler must not wait for another event of the same manager caused by its own calls** (for example, a `ChannelAdded` handler blocking until the `ChannelRemoved` of a hangup it handed to a task has been raised): that event is raised only after the waiting handler returns, so the wait never ends. Hand such work off instead of blocking on it.
- **The objects an event carries are the same live objects held by the manager.** A handler reads them as they are when it runs, which can be newer than the change that raised the event: after a reload refreshes both fields of a participant, both `UserStateChanged` notifications read both new values. A `ChannelAdded` handler can likewise read `State == Down` after another thread has hung up the channel. Sessions internally preserves only the state reported at snapshot admission for its initial session classification; public channel arguments remain live, with no frozen state or metadata.
- **A `ChannelManager` subscriber that throws stops nothing else.** Every subscriber of a channel event receives it, in subscription order, whatever an earlier one threw; the failure is logged once at Warning (`[CHANNEL] Subscriber failed: …`) with the exception, the event and the channel's unique id, and counted on `live.channels.subscriber_faults`. Nothing is thrown from any call, adopted notification or not, and the table finishes its work, a reload's reconciliation included. A subscriber stays subscribed. `OutOfMemoryException` is not caught, and only what throws on the delivering thread is (not what a handler starts on another thread or task). The SDK's own subscribers, the session engine included, are reported the same way.
- **A `QueueManager` or `ConferenceManager` subscriber that throws stops nothing else.** From 2.11.0 they follow the `ChannelManager` rule above: every subscriber of a queue or conference event receives it, in subscription order, whatever an earlier one threw; the failure is logged once at Warning (`[QUEUE] Subscriber failed: event=<Event> queue=<Queue> subject=<Subject>; …`, where the subject is the member's interface, the caller's channel or, for `QueueUpdated`, the queue; or `[CONFERENCE] Subscriber failed: event=<Event> room=<Room> channel=<Channel>; …`) with the exception, and counted on `live.queues.subscriber_faults` or `live.conferences.subscriber_faults` (meter `Verbara.Sdk.Live`; `live.meetme.subscriber_faults` up to 2.11.x). Nothing is thrown from any call, adopted notification or not: not from the live AMI event that made the change, not from `StartAsync`, not from a reconnect's reload or `ReconcileQueuesAsync`, which all finish their work. A subscriber stays subscribed. `OutOfMemoryException` is not caught, and only what throws on the delivering thread is. A logger that throws while writing the Warning is ignored; the fault is already counted. **Up to 2.10.x** a throwing subscriber kept the later subscribers of that notification from running, and the first exception was rethrown from the manager call that made the change (so a live event's failure surfaced as `[AMI_EVENT] Observer threw on <EventType>`, and a load or a reload failed with it). If your code relied on that exception to stop a start or a reload, make that decision in your own code: read the counter or the Warning instead, and fix what throws.
- **An `AgentManager` or `BridgeManager` subscriber that throws stops nothing else** (from 2.11.0). Every subscriber of `AgentLoggedIn`, `AgentLoggedOff`, `AgentStateChanged`, `AgentConnected`, `BridgeCreated`, `BridgeDestroyed`, `ChannelEntered`, `ChannelLeft` or `TransferOccurred` receives the event, in subscription order, whatever an earlier one threw; the failure is logged once at Warning (`[AGENT] Subscriber failed: event=<Event> subject=<AgentId>; …` or `[BRIDGE] Subscriber failed: event=<Event> bridge_id=<BridgeId> channel=<Channel>; …`, the channel being the one that entered or left, or a blind transfer's target) with the exception, and counted on `live.agents.subscriber_faults` or `live.bridges.subscriber_faults` (meter `Verbara.Sdk.Live`). The events that follow in the same report are still raised: an `AgentConnect` raises `AgentStateChanged` and then `AgentConnected` whatever a state subscriber threw, and a `BridgeEnter` still links the bridge's two channels (`AsteriskChannel.LinkedChannel`) after `ChannelEntered`. Nothing is thrown from any call: not from the live AMI event, not from `StartAsync`, not from a reconnect's reload (its agents' `AgentLoggedIn` and its bridge reconciliation's `BridgeDestroyed` included), not from `ReconcileQueuesAsync` when it settles an agent. A subscriber stays subscribed; `OutOfMemoryException` is not caught; only what throws on the delivering thread is; a logger that throws while writing the Warning is ignored. **Up to 2.10.x** a throwing subscriber skipped the later subscribers and the events after it in the same report (a throwing `AgentStateChanged` subscriber skipped `AgentConnected`; a throwing `ChannelEntered` one left the two channels unlinked), and its exception left the call: a live event's surfaced as `[AMI_EVENT] Observer threw on <EventType>`, a load or a reload failed with it, and `ReconcileQueuesAsync` rethrew it after settling the other agents. Read the counter or the Warning instead, and fix what throws.
- **An `UnreconciledLossDelivered` subscriber that throws stops nothing else** (from 2.11.0). Every subscriber of `VerbaraServer.UnreconciledLossDelivered` is invoked on its own, in subscription order, whatever an earlier one threw; the failure is logged once at Warning (`[LIVE] An UnreconciledLossDelivered subscriber threw; the other subscribers were still told`) with the exception, and counted on `live.server.subscriber_faults` (meter `Verbara.Sdk.Live`) before the line is written, so a logger that throws on it leaves the fault counted and the later subscribers told. Neither the connection nor the server fails; `OutOfMemoryException` is not caught. Fix what throws.

Keep handlers short all the same: every later event of a `ChannelManager`, `QueueManager` or `ConferenceManager` waits for the handler running, up to that second.

### Where the subscriber rule does not apply

The rule this guide gives for subscribers, in the subscriber items of [Missing events](#missing-events) and in the section above (a subscriber that throws stops nothing else: the other subscribers still receive the event, the work that raised it goes on, and the failure is counted and logged) covers the SDK's fan-out surfaces: the events, observables and observer lists that any number of subscribers can join. It does not cover the seams below. Each one is either a plug-in the SDK calls for an answer it cannot go on without, so there are no "other subscribers" to protect, or a public type in an `Internal` namespace, which is not a supported surface. What a failure of each one does:

- **`ITurnDetector.Analyze`** (Voice AI pipeline). The pipeline asks the session's detector about every audio frame. An exception from it ends the pipeline's listening: no later utterance is captured, the ones already captured are still answered, and then the session ends as failed: `voiceai.sessions.failed` grows and `HandleSessionAsync` throws the exception. Under `AddVoiceAiPipeline` the session broker logs it as `VoiceAi session error [<ChannelId>]` at Error and hangs the call up. The pipeline itself logs no error when the detector throws, only its usual Information line that it stopped.
- **`SpeechRecognizer` and `SpeechSynthesizer`** (your subclasses). A failure of `StreamAsync` or `SynthesizeAsync` is that step's failure, not a subscriber's: the pipeline logs `VoiceAi pipeline error [<Stt|Tts>] …`, raises a `PipelineErrorEvent` naming the step, counts `stt.transcriptions.failed` or `tts.syntheses.failed`, drops the rest of that turn and goes on listening. The `ProviderName` getter is read before that handling, when the step starts: one that throws ends the pipeline's processing, so that utterance and every later one get no reply, nothing is logged then, and the session is counted failed (`voiceai.sessions.failed`, with the broker's Error line and hangup) only when the call ends. Return a constant.
- **`IRealtimeFunctionHandler`** (OpenAI Realtime bridge). `ExecuteAsync` is isolated: a function that throws is answered to the model with an error output carrying the exception's message, and the session goes on (its contract still asks for a JSON error rather than a throw). The metadata getters are not. `Name` is read when the bridge is resolved, to build the function registry, and again in every session's `session.update`: a `Name` that throws, or two handlers with the same name, makes that resolution throw, and since the session broker of `AddOpenAiRealtimeBridge` needs the bridge, the host does not start; a `Name` that changes between reads can fail sessions or advertise a name the registry does not know. `Description` and `ParametersSchema` are read for every session's `session.update` too, after the vendor connection has opened: a getter that throws, or a `ParametersSchema` that is not valid JSON, fails every session at its start (`[<ChannelId>] Realtime session error: <message>` at Error, `openai_realtime.sessions.failed`, and the broker's Error line and hangup). Return constants.
- **`ISocketConnectionFactory` and the `ISocketConnection` it creates** (AMI transport). An `AmiConnection` calls `Create` once per connect attempt. A factory or a connection that throws while connecting (`Create`, `ConnectAsync`) fails that attempt as an unreachable Asterisk would: `ConnectAsync` throws it, and during a reconnect it is logged as `[AMI] Reconnect attempt failed` at Warning and the loop tries again, up to `MaxReconnectAttempts`. A failure while the connection's `Input` is read, once connected, is a lost connection: `Lost` is raised with it and, with `AutoReconnect`, the reconnect begins (see [Detecting an AMI loss](#detecting-an-ami-loss)).
- **`PushEvent.EventType` and `PushEvent.Metadata`** (push event bus). The bus isolates its observers: one that throws is logged at Error (`Observer threw while handling push event '<EventType>'`) and the others still receive the event. The event's own getters are not covered: they belong to your event type, and the bus reads them to publish and to dispatch. A getter that throws inside `PublishAsync` leaves `PublishAsync`, and that event is not published. One that throws when the dispatch loop reads it ends the loop: no observer receives that event or any later one, nothing is logged, and every observer receives `OnCompleted`. Keep both getters plain properties.
- **`AsyncEventPump` and `AriEventPump`** (`Verbara.Sdk.Ami.Internal`, `Verbara.Sdk.Ari.Internal`). Public types in an `Internal` namespace, not a supported surface: `AmiConnection` and `AriClient` create their own pumps and set their callbacks themselves, and no subscription of yours reaches them. A pump you use directly does not isolate anything: a handler passed to `Start` that throws, or returns a faulted task, ends the pump's consumer, so no later buffered event is delivered, and `DisposeAsync` does not rethrow it; an `OnEventDropped` callback that throws leaves `TryEnqueue` on the writing thread.

### Every originate times out after 5 s

**Symptoms:** `VerbaraServer.OriginateAsync` throws `OperationCanceledException` after `DefaultEventTimeout` (5 s by default), even though the call was placed; `SendEventGeneratingActionAsync` with an `OriginateAction` never yields its `OriginateResponse`.

**Cause:** up to 2.6.1 the SDK took `OriginateResponse`, which carries a `Response` header, for an action response and dropped it, so the outcome never arrived. And the wait was bounded by `DefaultEventTimeout`, shorter than a destination that rings.

**Solution:** upgrade. `OriginateAsync` then returns the outcome once the destination answers or the originate's `Timeout` (30 s when not given) runs out; over an `AmiConnection` it waits up to that `Timeout` plus `DefaultResponseTimeout`, whatever `DefaultEventTimeout` is. Remove any workaround that raised `DefaultEventTimeout` or caught the timeout for this.

---

## Reconnection Issues

### Infinite reconnection loop

**Symptoms:** Continuous reconnect attempts filling logs.

**Solution:** Set `MaxReconnectAttempts` to a finite value:
```json
{
  "Asterisk": {
    "Ami": { "MaxReconnectAttempts": 10 },
    "Ari": { "MaxReconnectAttempts": 10 }
  }
}
```

### State lost after reconnect

**Symptoms:** After an AMI reconnect, an Asterisk restart or the application's start, channels, queues or agents are missing from `VerbaraServer`'s managers.

**Expected behavior:** `VerbaraServer.StartAsync` loads the current state from Asterisk, and a session that comes back after a loss loads it again: the `Reconnected` event of a reconnect the connection made itself, or, over an `AmiConnection` and since 2.10.0, your own successful `ConnectAsync`. A load asks for the channels (`Status`); then, only when `Status` was answered, the bridges (`BridgeList`) and the conference rooms (`ConfbridgeListRooms`, then one `ConfbridgeList` per room); then the queues with their members and waiting callers (`QueueStatus`), and the agents (`Agents`). On a reload the channel, bridge, conference and queue tables are reconciled against Asterisk's answers, so a call, a bridge, a participant or a waiting caller that ended during the outage is removed, and what is still there is kept as it was. Since 2.10.0 the agents table is replaced, in one step, by a completed `Agents` list. See [Counters and tables across a reconnect](#counters-and-tables-across-a-reconnect).

**Right after Asterisk starts.** Asterisk accepts an AMI login before its modules have loaded. Until app_queue has registered `QueueStatus` and app_agent_pool has registered `Agents`, it refuses them as an unknown command (`Response: Error`, `Message: Invalid/unknown command: …`), which is also its answer when the module is not loaded at all. A load does not take that refusal as "no queues" or "no agents":

- It asks again once Asterisk reports `FullyBooted` on the AMI session. A refusal of a request sent after the report is final: the module is not loaded, and the load does not wait.
- Asterisk sends `FullyBooted` only to an AMI user with `system` in `read`. For a user without it, the load asks again every 200 ms, and logs `[LIVE] QueueStatus not registered yet …` (or `Agents`) at Information.
- The load stops asking 10 s after its first such refusal, logs `[LIVE] QueueStatus never registered …` (or `Agents`) at Warning, and completes without that state. The 10 s is spent once per load, however many of its requests are refused.

So an AMI user without `system`, on a PBX where app_queue or app_agent_pool is not loaded, waits 10 s on every load: the start's and every reload's. Put `system` in the user's `read` line in `manager.conf` (`read = all` includes it) and the load does not wait there.

Measured on 2026-09-28 against Asterisk 20.20.1, 22.9.0 and 23.4.1, with raw AMI sessions logged in as soon as the AMI port accepted after a container restart: `Agents` worked 50–111 ms after the login, `QueueStatus` 80–131 ms after it, and `FullyBooted` arrived 17–28 ms after `QueueStatus` worked. A load whose login lands in that window takes longer, by the time Asterisk still needs to finish starting.

**When the AMI session ends during the load.** Asterisk may close a session it has just opened while it starts, or the network may drop it. The load then stops: it sends nothing more, on that session or on a newer one, and a list it had not applied when the session ended is not applied, so it ends no call on a snapshot it did not finish reading.

- With `AutoReconnect` on (the default) and the connection reconnecting, `StartAsync` returns without an exception and logs `[LIVE] Initial state load interrupted …` at Warning. The reload after the reconnect loads the state; until then the managers hold what the load had applied. A reload cut short the same way logs `[LIVE] Reconnect reload interrupted …` at Warning, and the next reconnect reloads.
- With `AutoReconnect` off, or once the reconnect has given up or the connection has been disconnected, `StartAsync` throws `AmiNotConnectedException`: nothing will bring the connection back for it. Since 2.10.0 the server stays subscribed, so over an `AmiConnection` your own successful `ConnectAsync` reloads the state after that throw.
- `StartAsync` called before the connection is established (`Initial`, or `Connecting` while a connect attempt runs) throws `AmiNotConnectedException`, as it always did. Call it after `ConnectAsync` returns.
- A direct call to `RequestInitialStateAsync` throws `AmiNotConnectedException` whenever its session ends before the load completes, reconnecting or not.

**Live lost its channels after a reconnect** (up to 2.6.1). When Asterisk refused the load's `Status` — `Response: Error`, `Permission denied` for an AMI user whose `write` allows none of `system`, `call` or `reporting` — the load read the refusal as "no channels up" and removed every channel it held, ending every live call in `Verbara.Sdk.Sessions`. Upgrade: a refused `Status` now removes no channel, the load goes on to the queues and the agents, and it logs `[LIVE] Status refused: <Asterisk's message>; the channel table was not reconciled …` at Warning and tags the load's activity `live.status.refused`. Then grant the user `Status`: put `system`, `call` or `reporting` in its `write` line in `manager.conf` (`write = all` includes them). Only an `AmiConnection` reports the refusal; an `IAmiConnection` of your own that wraps one still reads it as an empty snapshot.

**A channel that ended during an outage stays in Live.** With an AMI user that may not run `Status`, no load can reconcile the channel table: a call that ended while the connection was down stays held until its own `Hangup` is seen, which never comes for a hangup lost in the outage. The only sign is the `[LIVE] Status refused` Warning on every load. Grant the user `Status` as above.

**A call that ended during a reload came back, or a call was opened twice** (up to 2.6.1). A load reads the channels with `Status` while events keep arriving. When a channel hung up while that answer was being read, the load took the older snapshot for the newer news and put the channel back: Live raised `ChannelAdded` for it again, and in `Verbara.Sdk.Sessions` it came back as a second copy of a leg in its call, or, for a channel the SDK had never held, as a ghost call of its own. Its hangup had already been seen, so a call with such a leg still up never ended. A call that started during a reload could also be opened twice for one `linkedid`. Upgrade:

- A hangup seen while a load reads `Status`, and a channel another load removed meanwhile, are newer than the snapshot: the snapshot no longer brings that channel back.
- A channel is admitted once, whether the snapshot or its `Newchannel` comes first. A second `Newchannel` for a channel Live already holds raises nothing.
- A `linkedid` holds one call. A leg that arrives after its call ended opens a new call, which `GetByLinkedId` then returns; the ended call keeps its participants and its ending.

**A call ended by a reload carries `cause` = `reload` although it was hung up** (up to 2.8.x). When events backed up — handlers slower than the rate Asterisk sends them — a reload could end a call before its `Hangup` was processed, because the answer to `Status` did not wait behind the events already queued. The call ended with the reload marker (`cause` = `reload` in its metadata) and without the hangup's cause. Upgrade: over an `AmiConnection`, before a completed listing removes anything (a conference listing answered `No active conferences.` included), the reload now waits until every event received before that listing ended has reached the handlers, so a queued `Hangup` ends its call with its own cause. Two cases remain:

- The wait is bounded at 10 s per load. When a handler holds the events longer, the reload applies only what the listings add, removes and ends nothing, logs `[LIVE] <List> barrier ran out after 10 s …` at Warning, tags its activity `live.reconcile.deferred`, and runs one full reload once the handlers have caught up. A reconciliation started from inside an event handler does not wait at all. Keep event handlers short.
- Asterisk can write a channel's `Hangup` just after it answered `Status` without that channel. That call ends `cause` = `reload`, and its `Hangup` arrives after the ending: the marker means "the call's last departure was learned from a reload, not from a `Hangup`", not "the call did not hang up". Since 2.11.0 it does not always mean "no hangup cause" either: a call that was connected and waits in a queue (or is back in `Transferring` after a queue visit that ended unanswered), whose caller's own `Hangup` was seen before a reload proved its remaining legs gone, ends on that caller's cause (`Completed` on normal clearing, `Failed` otherwise) and still carries the marker.

**How long a reload remembers what it saw.** While a load reads `Status`, Live records every hangup it sees so the snapshot cannot bring the channel back; the record is dropped when the read ends. Over an `AmiConnection` the read lasts at most `DefaultEventTimeout` (5 s by default). With `DefaultEventTimeout` set to `TimeSpan.Zero`, or with an `IAmiConnection` of your own, the read, and what it keeps, lasts as long as that connection lets a `Status` go unanswered.

**Queue listing delivery.** A load buffers the complete `QueueStatus` answer before it changes queues or reports snapshot joins. It applies that answer after the queue's own dispatch fence, so a live join already received reaches Sessions first and opens one visit. A refused, interrupted or cancelled answer applies no partial rows, including rows from a rejected startup retry. Waiting behind dispatch does not shift the reported visit start: Live dates a new entry at the row's read instant, and Sessions subtracts its reported `Wait` at that same instant.

When the 10 s bound runs out, the completed queue listing admits its non-destructive table half and removes nothing. Its snapshot join notifications stay pending until the queue's own fence is reached, then report eligible callers once before the scheduled full reload. A second timeout in that scheduled load still delivers or cancels its reports without scheduling another reload. Session end or server disposal cancels pending reports and releases their read window, even while a handler still holds dispatch. That cancellation also stops the scheduled load's active read or wait and does not roll back entries already admitted. Cancellation of a caller token after its timeout load has returned does not cancel transferred work. Queue members keep newer live add/remove, pause/reason and status reports during replay, including device reports for the exact interface. Untouched member fields still refresh from the listing.

### Counters and tables across a reconnect

From 2.9.0 a reconnect no longer empties the bridge, conference and queue tables: the reload reconciles them against Asterisk's listings. What that means for what you read:

- **`live.queue.calls.joined`** counts each caller once, when it first enters Live's queue table, from a live join or from a reload's `QueueStatus`. A caller the reload finds already held is not counted again; it keeps its `JoinedAt` and reported wait. Its position follows the listing unless a newer live join/rejoin supplied a later position. Up to 2.8.x every reconnect counted every waiting caller as joined again.
- **`live.queue.calls.left`** counts every caller that leaves the table, also one the reload proves gone (it left during the outage), one whose channel a reconciliation removed, and one whose `Hangup` Asterisk reported while the table still held it (a caller relieved by a transfer or taken out by a bridge gets no `QueueCallerLeave`). Those removals record no `live.queue.wait_time` sample, raise `CallerLeft` and never `CallerLeaveReported`.
- **The invariant** `live.queue.calls.joined − live.queue.calls.left` = callers held holds **per process, summed over every `VerbaraServer`**, because the `live.*` instruments are shared and carry no server tag. The guarantee covers SDK-managed transitions, including `RemoveQueue`. A consumer calling `QueueManager.Clear()` or directly mutating the public collections is outside that guarantee: `Clear` removes without counting. For "waiting now", read `AsteriskQueue.Entries`, not the difference of the counters.
- **`BridgeCount`** counts the bridges inserted since the server started, destroyed or not: each bridge Asterisk reported created, and each bridge a reload found that the table did not hold. A reconnect no longer resets it; `Clear()` does. **`ActiveBridgeCount`** after a reload equals the bridges Asterisk lists, conference and holding bridges included. A bridge the reload proves destroyed raises `BridgeDestroyed` and advances `live.bridges.destroyed`; a bridge restored from the listing raises no `BridgeCreated` or `ChannelEntered`.
- **Bridge membership and lookup** follow the same manager transition, including when a barrier timeout applies only admissions. A live leave or destruction during replay cannot leave `GetBridgeForChannel` pointing at that departed bridge; cleanup of an old bridge preserves a newer live move. Separate reads or direct edits of the exposed collections do not form an atomic snapshot. Destroyed bridge objects retain their channel IDs during their existing retention period; their channels no longer resolve to that destroyed bridge through the lookup.
- **Agents** (since 2.10.0, on a reload after a reconnect, whoever brought the session back): the table reads what it held until the `Agents` list has completed and then what the list says, in one step, with new `AsteriskAgent` objects and their counters at zero, as a reload always left them. Over an `AmiConnection` a list cut short or refused leaves the table as it was; up to 2.9.x the table was emptied before the list was asked for, so such a reload left it empty or partial. Over any other connection, a wrapper included, the list as delivered replaces the table. `AgentLoggedIn` is raised once for each agent the list reports logged in, after the replacement. An agent the list drops or reports logged off raises no `AgentLoggedOff`, as before: no logoff was observed. An agent an event named after the list was asked for stays as that event left it, on every load, because the list is older, and a reload raises no `AgentLoggedIn` for an agent a live `AgentLogoff` has logged off by the time it reaches that agent, so the last of the two events a subscriber saw agrees with the table. `RequestInitialStateAsync` still only adds what the list reports.
- **Conference rooms** are restored from `ConfbridgeList` with their participants and their muted and talking state, without `UserJoined`. A participant the listing no longer reports raises `UserLeft`, once. This needs `reporting` in the AMI user's `write` line; without it Asterisk refuses the listings and the rooms keep what they held (see [AMI: the classes the SDK's user needs](#ami-the-classes-the-sdks-user-needs)). From 2.12.0 a refused relief listing announces the relieved participant as a `UserLeft` not observed, and the channel that took its place appears at the next reload that can list the room ([migration guide](migration-2.12.0.md#a-participant-relieved-by-an-invite-with-replaces-leaves-its-room-at-its-hangup)).

### Detecting an AMI loss

**Symptoms:** after a PBX crash or a network cut, `VerbaraServer`'s managers show calls, queue callers or agents that Asterisk no longer has, until the connection is back.

**What the SDK reports.** `VerbaraServer.ConnectionLost` (the same event as `IVerbaraServer.ConnectionLost`) is raised once for each loss of the established AMI connection that the application did not ask for, with what ended it:

- no exception (`null`) when the connection's stream ended: Asterisk stopped or crashed, or the connection was reset;
- a `TimeoutException` when the heartbeat's `Ping` went unanswered: a frozen PBX, or one the network no longer reaches;
- the reader's exception when the AMI stream could not be read.

It is raised after the connection's `State` has left `Connected`, whether `AutoReconnect` is on or off, and before the `Reconnected` of the same outage. It is not raised for the application's own `DisconnectAsync` or `DisposeAsync`, nor a second time when the reconnect gives up. From `ConnectionLost` until the reload after the reconnect has completed, the channels, queues and agents the server holds are not being updated: treat them as stale.

**How soon a loss is seen.**

- A stream Asterisk closes or resets is seen at once.
- A peer that goes silent is seen by the heartbeat, within one `HeartbeatInterval` plus the `Ping` wait, which is the smaller of `HeartbeatTimeout` and `DefaultResponseTimeout`. With the defaults (30 s, 10 s and 2 s) that is up to about 32 s after the peer went silent; measured, 2.2–32.0 s. A shorter `HeartbeatInterval` sees it sooner.

**When the reconnect gives up.** With `MaxReconnectAttempts` set to N, the connection gives up after N failed attempts, each made after its backoff delay, and then reads `Disconnected`. The first delay is `ReconnectInitialDelay`; each next one is multiplied by `ReconnectMultiplier` and capped at `ReconnectMaxDelay`. As examples, measured from the moment Asterisk was started again with the application's credentials rejected, not from the loss: 17.2–18.8 s with 1 s ×2 and N = 4; 8.1–9.2 s with 0.5 s ×2 capped at 2 s and N = 4. The give-up is announced on the connection's `StateChanged`, below: its last change, to `Disconnected`, has `IsFinal` set and carries the last attempt's exception as `Cause` (`AmiAuthenticationException` when the credentials were rejected). `ConnectionLost` is not raised for it. The log says it once, at Error, before `[AMI] Disconnected`: `[AMI] Reconnect gave up after <n> attempts; the connection will not come back`, with the same exception attached. A reconnect that your own `DisconnectAsync` or `DisposeAsync` ends writes no such line.

**With `MaxReconnectAttempts = 0`** (the default) the connection never gives up: it retries for ever, rejected credentials included, each attempt failing with `AmiAuthenticationException`. `ConnectionLost` is raised once, for the loss, and nothing after it until the connection is back; `StateChanged` reports each attempt, `Reconnecting → Connecting` and, when it fails, `Connecting → Reconnecting` with the attempt's exception as `Cause`.

**Watching the connection's state.** `IAmiConnection.StateChanged` is raised for every change of `State`, once per change, with `Previous`, `Current`, `Cause` and `ByCaller` (whether the application's own `ConnectAsync`, `DisconnectAsync` or `DisposeAsync` made it). Subscribe to it instead of polling `State`:

- `IsLoss` (the connection left `Connected` without the application asking) marks the start of an outage, once per outage, and is delivered before `ConnectionLost`.
- A reconnect's change to `Connected` is delivered before its `Reconnected`.
- `IsFinal` (a change to `Disconnected` the application did not ask for) means nothing will reconnect the connection: `AutoReconnect` is off, or the reconnect gave up. Only a new `ConnectAsync` connects it again.
- The application's own connect and ending report only changes with `ByCaller` set, and the ending's last ones can arrive after `DisconnectAsync` or `DisposeAsync` has returned.

The changes form a chain: each one's `Previous` is the `Current` of the one before it. An `IAmiConnection` of your own that does not implement the event raises nothing.

**Is it still the session I loaded from?** (since 2.12.0) `StateChanged` and `Reconnected` arrive in order, but later than the change: behind a slow handler, a loss and a reconnect can both happen before either notice is delivered, and `State` reads `Connected` again meanwhile. To tell "the same session" from "lost and reconnected", read `IAmiConnection.StateAndSession` instead of `State`. It returns an `AmiConnectionSnapshot`: the `State` and the `SessionNumber` of the most recent AMI session to reach `Connected`, read together at one instant. The number is 0 before the first connect, 1 once the first session connects, and one more at each later session, whether your `ConnectAsync` or the reconnect loop started it; it does not move on a loss, during the reconnect's attempts or on your ending. Keep the snapshot you read when you loaded, and compare a later read with `IsSameLiveSessionAs`:

```csharp
// When you load: keep the snapshot with what you loaded.
static AmiConnectionSnapshot MarkLoad(IAmiConnection connection) => connection.StateAndSession;

// Later: false when the connection is not connected now, or the session you loaded from was lost and another one
// connected, whether or not StateChanged and Reconnected have been delivered yet. Reload then.
static bool StillCurrent(IAmiConnection connection, AmiConnectionSnapshot loadedAt) =>
    connection.StateAndSession.IsSameLiveSessionAs(loadedAt);
```

`IsSameLiveSessionAs` is `true` only when both reads are `Connected` with the same number. Read the member once into a local and use both properties from it: `connection.StateAndSession.State` followed by `connection.StateAndSession.SessionNumber` is two reads, and the connection can change between them. The number belongs to one connection object: every new connection numbers its first session 1, so compare snapshots of the same connection only, and drop the ones you kept when you replace the connection. An `IAmiConnection` of your own that does not implement the member answers its `State` with a `SessionNumber` of `null`, which is never the same session as anything; a wrapper whose inner connection never changes forwards the member, and one that can switch to another inner connection keeps that default.

**The reconnect does not wait for the lost session's events** (since 2.9.0). With `AutoReconnect` on, the connection logs in again after the backoff while the events the lost session had buffered are still being delivered; the new session's events are buffered meanwhile and delivered after the last of them, so the order holds and nothing is discarded. During that overlap `State` already reads `Connected` and an action sent from a handler goes out on the new session. `Reconnected` is raised once the lost session's last event has been delivered, and only for a session still current then: when the redialled session is lost again first, it reports none (`[AMI] Reconnected not delivered: session <n> is no longer current`, Debug) and the next one reports its own. The overlap is logged at Information, `[AMI] Logged in again while the lost session's events are still being delivered: pending=<n>; …`, and its end at Debug, `[AMI] The lost session's delivery ended <ms> ms after the new login`. `ami.event_pump.pending` counts every buffer still being delivered plus the new one, so it can read above `EventPumpCapacity` during the overlap. Until `Reconnected` the session reconciliation sweep skips its verification (`skipped:reconnect-pending`, below). See [the migration guide](ami-caller-ending-buffered-events-migration.md#290-a-lost-connection-logs-in-again-while-its-events-are-still-being-delivered).

**After a failed `ConnectAsync`.** A `ConnectAsync` that throws (nothing listening, the login refused, the connect timed out) leaves `State` at `Disconnected` and announces `Connecting → Disconnected` with `ByCaller` set and the exception as `Cause` (no cause when your own cancellation token withdrew the attempt); the attempt's socket is released. Call `ConnectAsync` again to retry. Until 2.6.1 the connection read `Connecting` after such a failure, although no attempt was running. A `ConnectAsync` on a connection that is `Connected`, `Reconnecting` or already `Connecting` throws `InvalidOperationException` and changes nothing: with `AutoReconnect` on, a lost connection reconnects on its own.

**Connecting again after a loss.** With `AutoReconnect` off, or once the reconnect has given up, nothing reconnects the connection: call `ConnectAsync` as soon as you see the loss, on `Disconnecting`, `Disconnected`, `IsLoss`, `IsFinal` or by polling `State`. A `ConnectAsync` made while the lost session is still being released (its socket, reader and heartbeat, and the delivery of the events it had buffered) waits for that release, then connects. The wait is bounded by `ConnectionTimeout` (then it throws `OperationCanceledException`, "The connection was ended during the connect.", and a later call waits again), by your cancellation token, and by your own `DisconnectAsync` or `DisposeAsync` (then it throws `ObjectDisposedException`), so a connect can take up to twice `ConnectionTimeout`. A `ConnectAsync` made from inside the connection's own event dispatch (an `OnEvent` handler, an observer's `OnNext`) does not wait, because the release waits for that dispatch: it throws that `OperationCanceledException` at once. Start the connect from a `StateChanged` handler without blocking on it (`_ = Task.Run(...)`): a handler that blocks on it holds every later notification for up to `ConnectionTimeout`. Since 2.10.0 the session it logs in reloads a started `VerbaraServer` over an `AmiConnection`, with no `RequestInitialStateAsync`. See [connecting again after a loss](ami-connection-state-and-health-migration.md#connecting-again-after-a-loss).

**Keep handlers short.** `ConnectionLost` handlers and the connection's `StateChanged` and `Reconnected` handlers run one at a time on a thread-pool thread, in the order the changes, the loss and the reconnect happened. They never hold the connection's reader, heartbeat or reconnect, but the reload after the reconnect waits for every one of them, so a slow handler delays it. A handler that throws is logged (`[AMI] State-change handler error` for `StateChanged`) and the handlers after it still run; a handler that never returns stops every later notification, the reload of every later reconnect included. A handler still running 30 s after its notification began is logged once at Warning, `[AMI] A StateChanged handler has not returned after 30 s; later notifications wait for it` (`Lost` for a `ConnectionLost` handler, `Reconnected` for a `Reconnected` one); the notification is not skipped, and the later ones still wait for it.

### A connection of your own: when its observers may end

**Symptoms:** over an `IAmiConnection` you implemented, a `VerbaraServer` stops hearing events after a reconnect, and hears them again only after the next one.

**Cause.** The SDK's `AmiConnection` keeps every `Subscribe(IObserver<ManagerEvent>)` observer across sessions and never ends one: a loss and its reconnect neither remove it nor call `OnCompleted` or `OnError` on it, so the server subscribes once for its lifetime. A connection of your own may instead end its observers when a session ends. The server handles that, but only in one order: on `Reconnected` it subscribes again when the observer it holds has already been completed or failed, and keeps an observer still open at that moment, taking it to be still streaming. A connection that raises `Reconnected` and only then completes or fails the old observer leaves the server on a dead subscription until its next reconnect.

**What to do.** End the old session's observers before you raise `Reconnected` for the new session, or keep them across sessions as `AmiConnection` does. `ConnectionLost` is raised when your connection ends an observer, so ending it early also tells the server of the loss in time.

---

## AOT / Trimming Issues

### JsonSerializer throws at runtime

**Symptoms:** `NotSupportedException: Serialization and deserialization of 'MyType' is not supported`.

**Cause:** Type not registered with `[JsonSerializable]` in the source-generated context.

**Solution:** Add `[JsonSerializable(typeof(MyType))]` to `AriJsonContext`.

### Source generator not running

**Symptoms:** Missing generated code, `CS0103` errors on generated types.

**Checklist:**
1. Ensure `<OutputItemType>Analyzer</OutputItemType>` is set in the generator project reference
2. Clean and rebuild: `dotnet clean && dotnet build`
3. Check generator output in `obj/Debug/net10.0/generated/`

### Trim warnings

**Symptoms:** `IL2026`, `IL2072` warnings during publish.

**Cause:** Code path uses reflection that the trimmer can't analyze.

**Solution:** The SDK is designed for zero-trim-warnings. If you see warnings from SDK code, please report it. For your own code, use `[DynamicDependency]` or source generators.

---

## Logging Configuration

Enable detailed logging for diagnostics:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Verbara.Sdk.Ami": "Debug",
      "Verbara.Sdk.Ari": "Debug",
      "Verbara.Sdk.Live": "Debug"
    }
  }
}
```

For AMI protocol-level debugging (very verbose):
```json
{
  "Logging": {
    "LogLevel": {
      "Verbara.Sdk.Ami.Connection": "Trace"
    }
  }
}
```

---

## ActivitySource Diagnostics (v1.9.0+)

**When to use:** correlating AMI auth failures with the specific action that triggered the reconnect, measuring per-utterance VoiceAi latency, tracing a session across AGI → Live → Sessions, or diagnosing event-pump lag under load without writing extra logging.

**Registered sources** (9 total):

| ActivitySource | Representative spans |
|----------------|----------------------|
| `Verbara.Sdk.Ami` | connect / login / send-action / receive-event |
| `Verbara.Sdk.Ari` | request / websocket-event |
| `Verbara.Sdk.Agi` | session / command |
| `Verbara.Sdk.Live` | manager-load / entity-update |
| `Verbara.Sdk.Sessions` | session-start / state-transition / reconcile |
| `Verbara.Sdk.Push` | publish / deliver / authorize |
| `Verbara.Sdk.VoiceAi` | pipeline-session / stt-recognition / tts-synthesis |
| `Verbara.Sdk.VoiceAi.AudioSocket` | inbound-connection / frame-roundtrip |
| `Verbara.Sdk.VoiceAi.OpenAiRealtime` | realtime-session / turn |

Discover them at runtime without hard-coding names:

<!-- skip-doc-snippet -->
```csharp
using Verbara.Sdk.Hosting;

builder.Services
    .AddOpenTelemetry()
    .WithTracing(t => t.AddSource([.. VerbaraTelemetry.ActivitySourceNames])
                       .AddOtlpExporter());  // or AddConsoleExporter()
```

**Quick capture without OpenTelemetry:**
```sh
dotnet-trace collect --process-id <pid> \
    --providers "System.Diagnostics.Metrics,Verbara.Sdk.Ami,Verbara.Sdk.VoiceAi"
```
Open the resulting `.nettrace` in PerfView or Chromium `about:tracing`.

**Common issue:** activities report zero spans. Cause: the `ActivitySource` has no listener — add the source to your OpenTelemetry `AddSource(...)` call or set `ActivityListener.ShouldListenTo`.

---

## Session Reconciliation Sweep

The sweep `AddVerbaraSessions` registers checks the held calls against Asterisk's channel snapshot once a held call is older than `SessionOptions.DialingTimeout`, once a call the session engine has not observed in full waits for a channel table that is not complete, or once an event the full buffer dropped has been delivered through, and ends a call whose channels Asterisk no longer reports. `AddVerbaraSessionsMultiServer` registers the same sweep for every server of the pool, each server checked on its own. See [the migration guide](call-session-ending-migration.md#the-reconciliation-sweep-and-long-answered-calls) for what changed in 2.7.0, and [the sweep on a multi-server host](call-session-ending-migration.md#the-sweep-on-a-multi-server-host-280) for 2.8.0.

**Calls end with no hangup cause and `Metadata["cause"] == "reload"`, outside any reconnect.** The sweep found their channels gone: their `Hangup` never reached the SDK, most often because the AMI user filters it out or because the event pump dropped it (`ami.events.dropped`). Each such call ends once, `Completed` if it was answered and `Failed` otherwise. If they are frequent, find out why the hangups are missing; the sweep is what ends those calls at all.

**Calls whose hangup was lost are never ended.** Check, in this order:
- the server log for `[LIVE] Status refused: …` (Warning, once per AMI session): the AMI user may not run `Status`. Put `system`, `call` or `reporting` in its `write` line in `manager.conf` (`write = all` includes them);
- the `verification` tag on the `session reconciliation` span: `skipped:not-connected` while the connection is down, `skipped:outcome-not-reported` when the server's `IAmiConnection` does not report how an action ended (`ReportsEventActionOutcome` is false: a connection of your own that does not forward it and the outcome overload), `skipped:reconnect-pending` from a reconnect's login until the server has handled its `Reconnected` when a call qualifies by age (the lost session's events may still be in delivery and the reload has not run; the next tick verifies) — with no such call the tick reads `skipped:no-candidate` with `loss=pending-undelivered`, since the session change is a loss not yet delivered and the table and loss sources add nothing until it is, `skipped:load-in-flight` while a load of the same server runs (the next tick verifies);
- `sessions.unverifiable` on the same span: a held call the sweep can neither verify nor decide this tick — one older than `DialingTimeout` none of whose channels the channel table holds (no snapshot can prove it gone), or one waiting for a covered table on a server whose last `Status` was refused (counted on every tick until a later `Status` of that server completes) — and is left alone;
- `sessions.trigger` on the same span, and `trigger=` on the tick's Debug line (`Reconciliation sweep: … trigger=<trigger> loss=<loss>`): what prompted the verification, the first that holds in this order — `age` (a held call older than `DialingTimeout` with a channel the table holds), `table` (a call the session engine has not observed in full, waiting for a channel table that is not complete on the current AMI session), `event-loss` (an event the full buffer dropped, delivered through) — or `none` when no call qualified. `loss=pending-undelivered` says a dropped event is still behind the event backlog: the sweep sends nothing for it then and does not wait, and verifies at the first tick after it has been delivered through;
- under the `live channel-reconcile` span of that verification, `live.reconcile.covered`: `true` when the read covered every event received before its `Status` — its snapshot completed on the session it began on, its wait for the backlog was reached, it kept no channel whose creation event was received before its `Status`, and no other channel read of the server overlapped it. A `false` carries the reason beside it where there is one: `live.status.refused`, `live.reconcile.deferred` (the 10 s wait for the backlog ran out; nothing was removed), `live.reconcile.kept_stale` (the number of channels the snapshot omitted that the read kept, because their creation event was received before its `Status` and still being delivered) or `live.reconcile.overlapped` (another channel read of the server, a load, the reload or a caller's own `ReconcileChannelsAsync`, ran beside it); a read run from inside an event handler reads `false` with none. A `false` leaves a dropped event pending, and the sweep verifies again on the next tick: the next covering read clears it;
- `ami.events.dropped` with `reason=buffer_full`: the sweep verifies after a dropped `Hangup` at the first tick after the drop has been delivered through, whatever the call's age (`trigger=event-loss`), and repeats on each later tick until a reconciliation covers the drop. That is not a ceiling: while the backlog persists the drop is not delivered through, a skip above moves the verification to the next tick, and a read that reads `covered = false` is retried ([high-load-tuning.md](high-load-tuning.md#session-reconciliation)). Without the sweep (`Verbara.Sdk.Live` alone, or `ReconciliationInterval = Timeout.InfiniteTimeSpan`) only the next reconnect ends it, unless the host reconciles itself once the drop has been delivered through (same guide); a call the session engine has not observed in full is then kept, with no ending, until a reconciliation covers the drop. Size `EventPumpCapacity` and the handlers so the buffer does not fill (see [Events dropped (AMI)](#events-dropped-ami));
- on a multi-server host, the id the session engine was attached with: the pool sweep picks a server's candidates by its id in the pool, so attach each server with `AttachToServer(server, id)` under that id. A session of a server that left the pool is never verified; the tick's Debug line counts it as `serverless`.

**On a multi-server host, a server receives two `Status` per interval.** The host still runs a loop of its own over `pool.Servers` that calls `ReconcileChannelsAsync`, as the 2.7.0 documentation advised. Since 2.8.0 the registration runs that sweep: remove the loop, or switch the pool sweep off.

**The snapshots are too heavy for the PBX.** One `Status` per interval is sent whenever some held call is older than the dialing timeout — on a multi-server host, to each server holding such a call; its size grows with the channels Asterisk holds (see [high-load-tuning.md](high-load-tuning.md#session-reconciliation)). Lengthen the interval in the registration's `configure` delegate:
```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddVerbaraSessions(o => o.ReconciliationInterval = TimeSpan.FromMinutes(1));
```
or switch the sweep off with `ReconciliationInterval = Timeout.InfiniteTimeSpan` — no timer, no snapshot; calls whose hangup was lost then stay held until a reconnect's reload. Any other interval of zero or less fails the host's start with `ArgumentOutOfRangeException`. No SDK registration binds a `Sessions` configuration section: to set these from configuration, bind the section inside the delegate (`o => builder.Configuration.GetSection("Sessions").Bind(o)`, with `<EnableConfigurationBindingGenerator>true</EnableConfigurationBindingGenerator>` for Native AOT). There, `Timeout.InfiniteTimeSpan` is written `"-00:00:00.001"`.

---

## Multi-Server Pools

**`Server b reported channel id … which the session indexes already hold for a call of server a`** (Warning, once per unordered pair of servers per session manager, then Debug): calls of the two servers are kept apart. A lookup that names no server, and a consumer keyed only by `linkedid`, cannot tell the calls apart when ids collide. Give every Asterisk its own `systemname` in `asterisk.conf`, or, if both server ids watch the same Asterisk, attach it once.

---

## Voice AI / AudioSocket

### `ChannelIdInUse`: a connection presented a UUID that another call still holds

**Symptoms:** `[AudioSocket] Channel <uuid> still has a live session after <n> ms, refusing the connection that presented it again`, at Warning, from `Verbara.Sdk.VoiceAi.AudioSocket.AudioSocketServer`; `<n>` is about 1000.

**Cause:** two calls that are live at the same time presented one AudioSocket UUID, usually a dialplan that takes the UUID from a global variable or a fixed string. A call that comes back to the bot with the UUID it saved (a second `AudioSocket()`, a transfer, a redirect) is not a refusal: the server waits up to 1 second for the previous session with that UUID to end and then serves it.

**Solutions:**
1. Give every concurrent AudioSocket call its own UUID, for example `Set(BOTID=${UUID()})` once per call, and reuse it only when the same call comes back.
2. If the log shows the call that came back was the same call (its previous session ended just after the Warning), look for an `OnHangup` handler that does slow work: the previous session keeps its UUID until every `OnHangup` handler has returned. Hand slow work off from the handler.

The refused connection receives a hangup frame, so on Asterisk 20 and later `AudioSocket()` returns and the dialplan goes on; on Asterisk 18 any end from the server, a hangup frame included, hangs the call up. The call already holding the UUID is untouched.

### `SessionLimitReached`: the server is at `MaxConcurrentSessions`

**Symptoms:** `[AudioSocket] Session limit reached (<limit>), rejecting connection`, at Warning.

**Cause:** the number of live sessions has reached `AudioSocketOptions.MaxConcurrentSessions`. The limit is checked and taken in one atomic step, so a burst of calls arriving together is admitted up to the limit and the rest are refused; a deployment that ran past its limit in bursts on 2.6.1 and earlier now sees this Warning instead. A call that comes back with a UUID a live session holds is not counted against the limit, since it takes that session's place.

**Solutions:** raise `MaxConcurrentSessions` if the host has room, or spread calls over more servers. The refused connection receives a hangup frame, with the same Asterisk 20 and later / Asterisk 18 behaviour as above. Refused connections are not counted in `audiosocket.connections.accepted` and open no `audiosocket.session` activity.

### `SessionStartedSubscriberFailed`: an `OnSessionStarted` subscriber failed

**Symptoms:** `[AudioSocket] An OnSessionStarted subscriber failed for channel <uuid>`, at Warning, with the exception, from `Verbara.Sdk.VoiceAi.AudioSocket.AudioSocketServer`; `audiosocket.subscriber_faults` (meter `Verbara.Sdk.VoiceAi.AudioSocket`) grows by one per failure.

**Cause:** a handler of `AudioSocketServer.OnSessionStarted` threw, or returned a task that faulted. From 2.11.0 the server invokes every subscriber in subscription order, whatever an earlier one threw, and then awaits all of their tasks together; each failure is counted and logged when it happens, not when the other subscribers finish. What happens to the connection then:

- **At least one subscriber completed:** the connection stays open. It belongs to the subscriber that completed (for example the session broker of `AddVoiceAiPipeline` or `AddOpenAiRealtimeBridge`, which returns at once and serves the call in the background), so a side handler's failure no longer ends that call.
- **Every subscriber failed** (with one subscriber, its failure): the server writes a hangup frame and closes the connection, so on Asterisk 20 and later the call goes on in the dialplan after `AudioSocket()`; on Asterisk 18 any end from the server fails the application.

`OutOfMemoryException` is not caught. A logger that throws while writing the Warning is ignored; the fault is already counted. From 2.12.0 a metric listener that throws on the count is ignored too, and the Warning is still written. A failure inside work a subscriber started in the background (the broker's handler) is that subscriber's to report: the broker logs it and hangs the session up itself.

**Up to 2.10.x** only the last subscriber's task was awaited: a synchronous throw skipped every later subscriber and closed the connection with no hangup frame; an earlier subscriber's faulted task was lost without a trace; the last subscriber's failure closed the connection even when another one was serving the call. The failure was logged at Error as `[AudioSocket] Error handling connection` (`HandleConnectionError`), which a subscriber's failure no longer produces.

**Solutions:**
1. Fix what throws (the exception is attached to the Warning).
2. If your code relied on a throw to end the call while another subscriber completed, end it yourself: call `session.HangupAsync()` and return.
3. A subscriber that owns the call and fails next to another one that completes (a passive observer, say) leaves the connection open, and Asterisk keeps the caller until the far end hangs up. Have the owner catch its own failure and call `HangupAsync`, or keep the observer on its own server.

### `StreamLimitReached`: an ARI audio server is at `MaxConcurrentStreams`

**Symptoms:** `[AudioSocket] Stream limit reached (<limit>), rejecting connection` from `Verbara.Sdk.Ari.Audio.AudioSocketServer`, or `[WebSocketAudio] Stream limit reached (<limit>), rejecting connection` from `Verbara.Sdk.Ari.Audio.WebSocketAudioServer`, at Warning. The ExternalMedia call whose connection was refused gets no audio.

**Cause:** the connections held by the ARI audio servers have reached `AudioServerOptions.MaxConcurrentStreams`. The count belongs to the options instance, not to one server: every `AudioSocketServer` and `WebSocketAudioServer` built with the same instance, as `AddVerbara` registers them, draws from it, so connections held by one server can fill the limit for the other. The Warning comes from the server that refused the connection, which is not always the one holding the places. A connection takes a place from the moment it is accepted, before it has identified itself.

**Solutions:** raise `MaxConcurrentStreams` if the host has room, or build the two servers with separate `AudioServerOptions` instances so each has its own count. The refused connection is closed before anything is read from it, and each refusal is counted on `audio.connections.refused` (meter `Verbara.Sdk.Ari.Audio`, tagged `audio.transport` with `audiosocket` or `websocket` for the server that refused it); it opens no stream, so no `audio.streams.*` count moves. A connection whose session had already started (an AudioSocket connection that identified itself, or a WebSocket one past its upgrade) and that the server closes because its stop began before announcing it is neither logged nor counted on `audio.connections.refused`, since the server is stopping, not full; it counts one `audio.streams.opened` and one `audio.streams.closed`.

### An `OnStreamConnected` observer that throws (ARI audio servers)

**Symptoms:** `[AudioSocket] OnStreamConnected observer failed; the connection and the other observers go on: channel_id=<id>` from `Verbara.Sdk.Ari.Audio.AudioSocketServer`, or the same line starting `[WebSocketAudio]` from `Verbara.Sdk.Ari.Audio.WebSocketAudioServer`, at Warning with the exception attached; or `… OnStreamConnected observer failed on the completion; the disposal and the other observers go on` when the server is disposed.

**Cause:** an application observer of `IAudioServer.OnStreamConnected` (on either server, or on the `CompositeAudioServer` that `AddVerbara` registers, which forwards from both) threw on the delivering thread. From 2.11.0 that failure is the observer's own: it is counted on `audio.stream_connected.subscriber_faults` (meter `Verbara.Sdk.Ari.Audio`, tagged `audio.transport` with `audiosocket` or `websocket` for the server that announced the stream) and then logged once at Warning, and nothing else changes: the connection stays open and registered (`GetStream` finds it, `ActiveStreamCount` counts it), every observer subscribed after the one that threw still receives the stream, and a disposal finishes and completes every other observer. The observer that threw stays subscribed and receives later streams; one composed through an Rx operator (`Where`, `Select`, …) is ended by that operator on its first exception. `OutOfMemoryException` is not caught. A logger that throws while writing the Warning is ignored; the fault is already counted.

**Up to 2.10.x** a throwing observer lost that connection: the server logged `[AudioSocket] Connection error` / `[WebSocketAudio] Connection error` at Error, closed and deregistered the connection, and observers subscribed after the throwing one never received that stream; an observer that threw on the completion made the server's `DisposeAsync` throw.

**Solutions:** fix the observer (the exception is attached). If your observer threw on purpose to refuse a stream, refuse it explicitly instead: dispose the `IAudioStream` it was handed, which ends that call's audio and releases its registration.

### `audio.frames.dropped`: an ARI audio stream's consumer fell behind

**Symptoms:** `audio.frames.dropped` (meter `Verbara.Sdk.Ari.Audio`) grows; the audio a consumer reads skips.

**Cause:** each ARI audio stream keeps up to 1000 received frames for its consumer; when the consumer does not call `ReadFrameAsync` fast enough the buffer discards its oldest frame, so the socket is never held up by a slow reader. Each discarded frame is counted once, tagged `audio.transport` with the stream's transport, and is also counted in `audio.frames.received`. From 2.11.0 AudioSocket streams record it too (tag `audiosocket`); up to 2.10.x only WebSocket streams did, and an AudioSocket stream discarded its frames without a trace.

**Solutions:** read each stream on its own loop and keep slow work (recognition, storage) off it, for example behind a channel your own code drains.

### An ARI AudioSocket stream ended as `Disconnected`: a hangup or a failure?

**Symptoms:** an AudioSocket stream's `StateChanges` publishes `Disconnected` with no `Error` before it, and you need to know whether the call ended in order or Asterisk failed under it.

**Cause:** on AudioSocket, `Disconnected` says that the audio stream ended, not why. Asterisk sends no frame when it ends a connection: a hangup, a channel deleted through ARI, the other leg hanging up, `core stop now` and most deaths of the Asterisk process all close the connection the same way, so the stream ends the same way for all of them. `Error` comes only from an error frame the peer sent. A stalled Asterisk (a frozen process) closes nothing: the stream stays open and its audio stops. The `[AudioSocket] Transport failed under a live session` Warning and `audio.transport.failures` (tag `audiosocket`) record the connections that failed with a reset or another transport error while the stream was live; Asterisk produces one only in some of its failures, and a server that writes audio faster than real time can also see a reset on an orderly ending, so read them as a sign to check the control connection, never as a count of failed calls. A WebSocket stream differs because its protocol lets the SDK tell: there a failure publishes `Error` before `Disconnected`.

**Solutions:** learn that Asterisk failed or stopped from the control connection, not from the audio socket: watch the AMI connection's loss (see [Detecting an AMI loss](#detecting-an-ami-loss)) or the ARI connection's own state, and correlate it with the streams that ended at the same time. Treat a `Disconnected` as the end of the audio only, and take the call's outcome from the channel's events (`Hangup` and its cause) on AMI or ARI.
