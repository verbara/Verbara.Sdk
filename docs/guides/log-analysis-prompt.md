# Log Analysis Prompt — Verbara.Sdk

Use this prompt with an LLM to analyze Verbara.Sdk log files.

---

## Prompt

You are a senior SRE specializing in Asterisk PBX systems. Analyze the following log excerpt from a Verbara.Sdk deployment. The logs use structured tags (`[TAG]`) and `key=value` format.

### Phase 1: Extract

List every unique tag found in the logs. For each tag, count occurrences and note the log levels present (INF, WRN, ERR, DBG).

### Phase 2: Classify

For each error or warning, classify using this table:

| Pattern | Type | Action |
|---------|------|--------|
| `NullReferenceException` in `[AGENT]` or `[CHANNEL]` | Bug: missing null-check | File P0 issue |
| `InvalidOperationException` in `[QUEUE]` | Bug: invalid state | File P0 issue |
| `[CONFIG_DB] Operation failed` with DB exception | Infra: DB issue | Check DB connectivity |
| `[AMI] Reader error` with `IOException` | Infra: network | Check network stability |
| `[AMI_EVENT] Dropped` | Infra: buffer full | Increase `EventPumpCapacity` |
| `[AMI_EVENT] Discarded on caller ending` | Expected: the caller ended the connection with events buffered | Ignore; not a capacity problem |
| `[AMI_EVENT] OnEvent handler threw on <EventType>` | Bug: an application `OnEvent` handler failed on that event; delivery went on | Fix the handler (the exception is attached); `ami.events.handler_faults` counts each failure |
| `[AMI_EVENT] Observer threw on <EventType>` | Bug: an application observer (`Subscribe(IObserver<ManagerEvent>)`) failed in `OnNext` on that event; it stays subscribed and delivery went on | Fix the observer (the exception is attached); `ami.events.observer_faults` counts each failure. A session subscriber's failure no longer shows here (up to 2.8.x it surfaced through the live state's AMI observer); see the next row |
| `A subscriber of the session events threw on <EventType> [for session <SessionId>]; …` or `A subscriber of the agent state changes threw on the change of agent <AgentId> …` | Bug: an application subscriber of `ICallSessionManager.Events` or `IAgentSessionTracker.StateChanges` failed; the other subscribers and the engine went on | Fix the subscriber (the exception is attached); `sessions.events.subscriber_faults` counts each failure. One subscribed directly stays subscribed; one composed through an operator (`Where`, `Select`, `OfType`, …) is gone after its first failure, so subscribe directly and filter inside the handler |
| `[ARI] Observer threw on <EventType>` | Bug: an application observer of an ARI client failed on that event, or on `completion` or `error` at the end of the stream; delivery went on | Fix the observer (the exception is attached); `ari.events.subscriber_faults` counts each failure |
| `[AudioSocket] OnStreamConnected observer failed; …` or `[WebSocketAudio] OnStreamConnected observer failed; …` (also `… on the completion; …`) | Bug: an application observer of an ARI audio server's `OnStreamConnected` (or of the composite) threw on a new stream or on the disposal's completion; the connection stayed open, the later observers received the stream and the disposal finished | Fix the observer (the exception is attached); `audio.stream_connected.subscriber_faults` counts each failure, tagged with the transport. Up to 2.10.x the same failure was `[AudioSocket] Connection error` / `[WebSocketAudio] Connection error` at Error and lost that connection |
| `[AriOutbound] OnConnectionAccepted observer threw on <Notification>: remote=<RemoteEndpoint> app=<Application>; …` | Bug: an application observer of the outbound listener's announcements failed; the connection stayed open and the other observers were told | Fix the observer (the exception is attached); `ari.outbound.subscriber_faults` (`surface=connection_accepted`) counts each failure. Up to 2.10.x the failure closed that connection (`[AriOutbound] Connection error`) |
| `[AriOutbound] Events observer threw on <EventType>: remote=<RemoteEndpoint> app=<Application>; …` | Bug: an application observer of an outbound connection's `Events` failed, on that event or on `completion` or `error`; the connection went on reading and delivery went on | Fix the observer (the exception is attached); `ari.outbound.subscriber_faults` (`surface=events`) counts each failure. Up to 2.10.x the failure closed the connection |
| `[CHANNEL] Subscriber failed: event=<Event> unique_id=<UniqueId>; the other subscribers still receive it` | Bug: an application (or SDK) handler of a `ChannelManager` event threw; the later handlers and the table's work went on, and nothing was thrown from the call | Fix the handler (the exception is attached); `live.channels.subscriber_faults` counts each failure. Up to 2.9.x the same failure surfaced as `[AMI_EVENT] Observer threw on <EventType>` |
| `[QUEUE] Subscriber failed: event=<Event> queue=<Queue> subject=<Subject>; the other subscribers still receive it` | Bug: an application (or SDK) handler of a `QueueManager` event threw; the later handlers and the table's work went on, and nothing was thrown from the call | Fix the handler (the exception is attached); `live.queues.subscriber_faults` counts each failure. Up to 2.10.x the first failure was rethrown from the call that made the change (`[AMI_EVENT] Observer threw on <EventType>`, or a failed load or reload) |
| `[CONFERENCE] Subscriber failed: event=<Event> room=<Room> channel=<Channel>; the other subscribers still receive it` | Bug: an application (or SDK) handler of a `ConferenceManager` (formerly `MeetMeManager`) event threw; the later handlers and the table's work went on, and nothing was thrown from the call | Fix the handler (the exception is attached); `live.conferences.subscriber_faults` counts each failure (`live.meetme.subscriber_faults` up to 2.11.x). Up to 2.10.x the first failure was rethrown from the call that made the change |
| `[AGENT] Subscriber failed: event=<Event> subject=<AgentId>; the other subscribers still receive it` | Bug: an application (or SDK) handler of an `AgentManager` event threw; the later handlers, the events after it (an `AgentConnected` after `AgentStateChanged`) and the table's work went on, and nothing was thrown from the call | Fix the handler (the exception is attached); `live.agents.subscriber_faults` counts each failure. Up to 2.10.x the failure skipped what followed and left the call (`[AMI_EVENT] Observer threw on <EventType>`, or a failed load or reload) |
| `[BRIDGE] Subscriber failed: event=<Event> bridge_id=<BridgeId> channel=<Channel>; the other subscribers still receive it` | Bug: an application (or SDK) handler of a `BridgeManager` event threw; the later handlers, the channel link after `ChannelEntered` and a reload's bridge reconciliation went on, and nothing was thrown from the call | Fix the handler (the exception is attached); `live.bridges.subscriber_faults` counts each failure. Up to 2.10.x the failure skipped what followed and left the call |
| `[LIVE] An UnreconciledLossDelivered subscriber threw; the other subscribers were still told` | Bug: an application handler of `VerbaraServer.UnreconciledLossDelivered` failed; the later handlers still ran, and neither the connection nor the server failed | Fix the handler (the exception is attached); `live.server.subscriber_faults` counts each failure. The event exists from 2.11.0 |
| `VoiceAi pipeline event subscriber threw on <EventType>; the other subscribers and the session went on` | Bug: an application subscriber of `VoiceAiPipeline.Events` failed on that event (or on `completion` at the disposal); the other subscribers and the session went on | Fix the subscriber (the exception is attached); `voiceai.pipeline.subscriber_faults` counts each failure. Up to 2.10.x the same failure ended the session as failed, or, on `TranscriptReceivedEvent`, `ResponseGeneratedEvent` and `SynthesisEndedEvent`, showed as `VoiceAi pipeline error [<Stt|Handler|Tts>]` and dropped the turn |
| `[<ChannelId>] A Realtime event subscriber threw on <EventType>; the other subscribers and the session went on` | Bug: an application subscriber of `OpenAiRealtimeBridge.Events` failed on that event (or on `completion` at the disposal, whose line reads the channel id `00000000-0000-0000-0000-000000000000`); the other subscribers and the session went on | Fix the subscriber (the exception is attached); `openai_realtime.subscriber_faults` counts each failure. Up to 2.10.x the same failure ended the session and counted in `openai_realtime.sessions.failed` |
| `[AudioSocket] An OnSessionStarted subscriber failed for channel <uuid>` | Bug: an application (or SDK) handler of the VoiceAi `AudioSocketServer.OnSessionStarted` threw or its task faulted; every other subscriber still ran and was awaited | Fix the handler (the exception is attached); `audiosocket.subscriber_faults` counts each failure. The connection was closed, with a hangup frame, only if every subscriber failed. Up to 2.10.x the failure was `[AudioSocket] Error handling connection` at Error and closed the connection even when another subscriber was serving the call |
| `[AMI] Reconnecting` | Infra: connection loss | Check Asterisk uptime |
| `[AMI] Reconnect gave up after <n> attempts; the connection will not come back` | Infra: the reconnect reached `MaxReconnectAttempts`; the connection reads `Disconnected` and nothing reconnects it | Check the credentials and that Asterisk is up (the last attempt's exception is attached: `AmiAuthenticationException` for rejected credentials); then call `ConnectAsync` again |
| `[AMI] State-change handler error` | Bug: an application `StateChanged` handler threw; the handlers after it still ran | Fix the handler (the exception is attached) |
| `[AMI] A <Event> handler has not returned after <n> s` | Bug: an application `StateChanged`, `ConnectionLost` (`Lost`) or `Reconnected` handler blocks; every later notification, the Live reload after a reconnect included, waits for it | Find the blocking handler; keep handlers short and hand long work off |
| `[LIVE] Status refused` | Config: the AMI user may not run `Status`; the load reconciled no channel | Give the user `system`, `call` or `reporting` in `write` |
| `[CALL_FLOW] Evicted stale` | Infra: zombie call | Investigate missing Hangup events |
| `[AGENT] Unknown agent` | Config: agent not tracked | Check AgentsAction response |
| `[AGI] No script mapped` | Config: missing mapping — a real request named a script no strategy maps (a connection that closes before sending its request, such as a TCP probe or a port scanner, logs only the Debug line `[AGI] Connection closed before a request was read` and is not counted here) | Update `IMappingStrategy` |
| `[CONFIG_DB] No table mapping` | Config: missing Realtime map | Add entry to `RealtimeTableMap` |

### Phase 3: Root Cause

For each classified issue, determine the root cause:
- Is it a code bug (null reference, invalid state)?
- Is it an infrastructure issue (network, DB, Asterisk restart)?
- Is it a configuration issue (missing mapping, wrong options)?
- Is it expected behavior (normal hangup, agent logoff)?

### Phase 4: Call Flow Analysis

Trace complete call flows using `call_id` correlation:
1. Find `[CALL_FLOW] New call` entries
2. Follow state transitions: Dialing → Ringing → Queued → Connected → Completed
3. Flag incomplete flows (missing `[CALL_FLOW] Completed`) as potential zombies
4. Check for unusual patterns:
   - Calls stuck in Queued state (no `[AGENT] Connect`)
   - Rapid hangups (< 5 seconds)
   - Multiple reconnects during a call

### Phase 5: Metrics

Calculate:
- Events per second by tag
- Error rate by component
- Average call duration
- Queue wait time distribution
- Agent utilization (calls_taken, talk_secs)
- Reconnection frequency and duration

### Phase 6: Report

Output a structured report:
1. **Summary**: One-paragraph overview
2. **Critical Issues**: Bugs requiring immediate fix (P0)
3. **Infrastructure Alerts**: Network/DB/capacity issues
4. **Configuration Gaps**: Missing mappings or incorrect settings
5. **Call Flow Health**: Zombie calls, stuck queues, unusual patterns
6. **Recommendations**: Ordered by impact

---

## Example Input

```
09:15:23 [INF] [AMI] Connected: host=pbx1.example.com port=5038 version=20.5.0
09:15:23 [INF] [LIVE] State loaded: channels=42 queues=8 agents=15
09:15:24 [DBG] [CHANNEL] New: unique_id=1709542524.123 name=PJSIP/2001-00000042 state=Ring
09:15:24 [DBG] [QUEUE] Caller joined: queue=support channel=PJSIP/2001-00000042 position=1
09:15:30 [DBG] [AGENT] Connect: agent_id=3001 talking_to=PJSIP/2001-00000042
09:15:31 [WRN] [AMI_EVENT] Dropped: event_type=VarSet
09:15:45 [DBG] [CHANNEL] Hangup: unique_id=1709542524.123 cause=NormalClearing
09:15:45 [DBG] [CALL_FLOW] Completed: call_id=1709542524.123 duration_secs=21.3 cause=NormalClearing
09:16:00 [ERR] [AMI] Reader error
System.IO.IOException: Unable to read data from the transport connection
09:16:00 [WRN] [AMI] Reconnecting: delay_ms=1000 attempt=1
```

## Example Output

**Summary**: PBX1 is operational with 42 active channels and 15 agents. One AMI disconnection occurred at 09:16 with successful reconnection. Event buffer overflow detected (1 VarSet event dropped).

**Infrastructure Alerts**:
- AMI connection instability at 09:16 (IOException). Check network between SDK host and Asterisk.
- Event buffer overflow: VarSet events being dropped. Consider increasing `EventPumpCapacity` or filtering VarSet events.

**Call Flow Health**: Normal call completed in 21.3s through support queue. No zombies detected.

**Recommendations**:
1. Increase `EventPumpCapacity` to handle VarSet event volume
2. Investigate network stability for AMI connection
