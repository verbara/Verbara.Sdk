# Recordings — asterisk-ami

Byte captures of the AMI stream a real Asterisk PBX sent to one manager client, one capture per
Asterisk version for each of nine sets: twelve call shapes (`call-shapes-*`), seventeen queue
shapes (`queue-shapes-*`), four queue calls with the PBX's own state snapshots taken while they
waited (`queue-reload-*`), and, read with the `dialplan` class, one call for each way of leaving a
queue (`queue-exits-*`) and one timeout loop (`queue-loop-*`), the dialplan and parking events of one
workload (`dialplan-and-parking-*`), and transfers and bridges of a waiting caller and of a conference participant
(`renamed-caller-and-participant-*`), one call answered on two queue visits by two members
(`queue-revisit-*`), and queue members that ring out unanswered or answer busy before the next one answers
(`queue-ring-no-answer-*`), and the calls of the connected-signal matrix: a plain dial, a re-queued call, a call
answered by a dial and then queued, a hold, transfers that return to connected, connected calls that hang up
waiting in a later queue, queue visits that end unanswered, and callers who leave a queue by its exit key
(`connected-signal-matrix-*`), and the ways a participant leaves a ConfBridge room, reliefs by `Replaces`
included (`conference-relief-cause-*`, replayed by the Live suite), and connected calls that end while one of their
channels is on hold (`hold-at-hangup-*`). This suite replays them through the SDK's own parsing path, so a
call-session assertion made here is checked against what Asterisk actually sent rather than against
what a test author believed it sends.

| File | Asterisk | AMI banner | Bytes |
|------|----------|------------|-------|
| `call-shapes-asterisk-20.20.1.raw` | 20.20.1 | `Asterisk Call Manager/9.0.0` | 183 623 |
| `call-shapes-asterisk-22.9.0.raw` | 22.9.0 | `Asterisk Call Manager/11.0.0` | 183 621 |
| `call-shapes-asterisk-23.4.1.raw` | 23.4.1 | `Asterisk Call Manager/12.0.0` | 183 623 |
| `queue-shapes-asterisk-20.20.1.raw` | 20.20.1 | `Asterisk Call Manager/9.0.0` | 256 349 |
| `queue-shapes-asterisk-22.9.0.raw` | 22.9.0 | `Asterisk Call Manager/11.0.0` | 256 350 |
| `queue-shapes-asterisk-23.4.1.raw` | 23.4.1 | `Asterisk Call Manager/12.0.0` | 256 350 |
| `queue-reload-asterisk-20.20.1.raw` | 20.20.1 | `Asterisk Call Manager/9.0.0` | 122 799 |
| `queue-reload-asterisk-22.9.0.raw` | 22.9.0 | `Asterisk Call Manager/11.0.0` | 122 800 |
| `queue-reload-asterisk-23.4.1.raw` | 23.4.1 | `Asterisk Call Manager/12.0.0` | 122 800 |
| `queue-exits-asterisk-20.20.1.raw` | 20.20.1 | `Asterisk Call Manager/9.0.0` | 223 345 |
| `queue-exits-asterisk-22.9.0.raw` | 22.9.0 | `Asterisk Call Manager/11.0.0` | 223 347 |
| `queue-exits-asterisk-23.4.1.raw` | 23.4.1 | `Asterisk Call Manager/12.0.0` | 223 351 |
| `queue-loop-asterisk-20.20.1.raw` | 20.20.1 | `Asterisk Call Manager/9.0.0` | 131 612 |
| `queue-loop-asterisk-22.9.0.raw` | 22.9.0 | `Asterisk Call Manager/11.0.0` | 131 612 |
| `queue-loop-asterisk-23.4.1.raw` | 23.4.1 | `Asterisk Call Manager/12.0.0` | 131 610 |
| `dialplan-and-parking-asterisk-20.20.1.raw` | 20.20.1 | `Asterisk Call Manager/9.0.0` | 92 743 |
| `dialplan-and-parking-asterisk-22.11.0.raw` | 22.11.0 | `Asterisk Call Manager/11.0.0` | 92 744 |
| `dialplan-and-parking-asterisk-23.5.0.raw` | 23.5.0 | `Asterisk Call Manager/12.0.0` | 92 742 |
| `dialplan-and-parking-asterisk-24.0.0-rc2.raw` | 24.0.0-rc2 | `Asterisk Call Manager/13.0.0` | 92 742 |
| `renamed-caller-and-participant-asterisk-20.20.1.raw` | 20.20.1 | `Asterisk Call Manager/9.0.0` | 213 287 |
| `renamed-caller-and-participant-asterisk-22.11.0.raw` | 22.11.0 | `Asterisk Call Manager/11.0.0` | 213 288 |
| `renamed-caller-and-participant-asterisk-23.5.0.raw` | 23.5.0 | `Asterisk Call Manager/12.0.0` | 213 464 |
| `renamed-caller-and-participant-asterisk-24.0.0-rc2.raw` | 24.0.0-rc2 | `Asterisk Call Manager/13.0.0` | 213 286 |
| `renamed-caller-and-participant-refer-conference-asterisk-23.5.0.raw` | 23.5.0 | `Asterisk Call Manager/12.0.0` | 19 719 |
| `queue-revisit-asterisk-20.20.1.raw` | 20.20.1 | `Asterisk Call Manager/9.0.0` | 139 962 |
| `queue-revisit-asterisk-22.12.0.raw` | 22.12.0 | `Asterisk Call Manager/11.0.0` | 139 966 |
| `queue-revisit-asterisk-23.6.0.raw` | 23.6.0 | `Asterisk Call Manager/12.0.0` | 140 425 |
| `queue-revisit-asterisk-24.0.0.raw` | 24.0.0 | `Asterisk Call Manager/13.0.0` | 140 419 |
| `queue-ring-no-answer-asterisk-20.20.1.raw` | 20.20.1 | `Asterisk Call Manager/9.0.0` | 178 124 |
| `queue-ring-no-answer-asterisk-22.12.0.raw` | 22.12.0 | `Asterisk Call Manager/11.0.0` | 178 179 |
| `queue-ring-no-answer-asterisk-23.6.0.raw` | 23.6.0 | `Asterisk Call Manager/12.0.0` | 178 185 |
| `queue-ring-no-answer-asterisk-24.0.0.raw` | 24.0.0 | `Asterisk Call Manager/13.0.0` | 178 200 |
| `connected-signal-matrix-asterisk-22.12.0.raw` | 22.12.0 | `Asterisk Call Manager/11.0.0` | 149 116 |
| `connected-signal-matrix-asterisk-23.6.0.raw` | 23.6.0 | `Asterisk Call Manager/12.0.0` | 149 581 |
| `connected-signal-matrix-asterisk-24.0.0.raw` | 24.0.0 | `Asterisk Call Manager/13.0.0` | 149 594 |
| `connected-signal-matrix-repeat-asterisk-22.12.0.raw` | 22.12.0 | `Asterisk Call Manager/11.0.0` | 226 438 |
| `connected-signal-matrix-hangup-asterisk-22.12.0.raw` | 22.12.0 | `Asterisk Call Manager/11.0.0` | 246 674 |
| `connected-signal-matrix-hangup-asterisk-23.6.0.raw` | 23.6.0 | `Asterisk Call Manager/12.0.0` | 246 670 |
| `connected-signal-matrix-hangup-asterisk-24.0.0.raw` | 24.0.0 | `Asterisk Call Manager/13.0.0` | 247 118 |
| `connected-signal-matrix-hangup-reversed-asterisk-22.12.0.raw` | 22.12.0 | `Asterisk Call Manager/11.0.0` | 246 376 |
| `connected-signal-matrix-unanswered-asterisk-22.12.0.raw` | 22.12.0 | `Asterisk Call Manager/11.0.0` | 162 238 |
| `connected-signal-matrix-unanswered-asterisk-23.6.0.raw` | 23.6.0 | `Asterisk Call Manager/12.0.0` | 83 503 |
| `connected-signal-matrix-unanswered-asterisk-24.0.0.raw` | 24.0.0 | `Asterisk Call Manager/13.0.0` | 119 448 |
| `connected-signal-matrix-key-asterisk-22.12.0.raw` | 22.12.0 | `Asterisk Call Manager/11.0.0` | 166 947 |
| `connected-signal-matrix-key-asterisk-23.6.0.raw` | 23.6.0 | `Asterisk Call Manager/12.0.0` | 45 452 |
| `conference-relief-cause-asterisk-22.12.0.raw` | 22.12.0 | `Asterisk Call Manager/11.0.0` | 179 909 |
| `conference-relief-cause-asterisk-23.6.0.raw` | 23.6.0 | `Asterisk Call Manager/12.0.0` | 179 907 |
| `conference-relief-cause-asterisk-24.0.0.raw` | 24.0.0 | `Asterisk Call Manager/13.0.0` | 179 907 |
| `hold-at-hangup-asterisk-22.12.0.raw` | 22.12.0 | `Asterisk Call Manager/11.0.0` | 63 953 |
| `hold-at-hangup-asterisk-23.6.0.raw` | 23.6.0 | `Asterisk Call Manager/12.0.0` | 63 951 |
| `hold-at-hangup-asterisk-24.0.0.raw` | 24.0.0 | `Asterisk Call Manager/13.0.0` | 63 951 |

The call and queue shapes were captured 2026-09-27, the reload, exit and loop captures 2026-09-28. The
`.gitattributes` rule `**/Recordings/**/*.raw binary` keeps the CRLF framing byte-exact; never open
and re-save these files in an editor.

The sections from *Topology* to *What was changed from the raw capture* describe the call-shape
captures. The queue-shape captures were made on a different topology and reduced differently; they
are described in [The queue-shape captures](#the-queue-shape-captures). The reload captures reuse the
queue-shape topology with a few additions; they are described in
[The reload captures](#the-reload-captures). The exit and loop captures are described in
[The queue-exit and queue-loop captures](#the-queue-exit-and-queue-loop-captures). A new capture is
made with one command; see [Capturing on a new Asterisk build](#capturing-on-a-new-asterisk-build).

## Topology

Two containers per version on a private network, with no host ports published:

- **`pbx`** — the Asterisk the capture observes. Its PJSIP endpoint `anonymous` takes anything that
  does not identify (context `from-external`); its endpoint `tocaller` reaches the other container.
- **`caller`** — a second Asterisk acting as the far end. It places inbound calls to the PBX over its
  endpoint `topbx`, and it answers, or leaves ringing, the calls the PBX originates towards it
  (context `from-pbx`).

## How the capture was driven

A raw TCP AMI client, not the SDK, logged in to both containers and recorded every byte the PBX
sent on its own manager connection. Before each scenario it sent the PBX an AMI `UserEvent` action
with `UserEvent: N5Marker` and `Scenario: <id>`, which the PBX echoes back as an `Event: UserEvent`
frame, then ran the scenario and let it settle for a fixed number of seconds. The last marker is
`Scenario: N5Done`, followed by `Logoff`. `N5` is only the name of the measurement that produced the
captures. A replay uses the marker frames to attribute each call to the scenario that was current
when the call started. They carry no other meaning, and they are kept verbatim because rewriting them
would break the byte-exact property the replay relies on.

An SDK host was connected to the PBX as a second manager client during the run. Its own action
responses went to its own connection and do not appear here.

Inbound scenarios are placed by the driver as an `Originate` on the **caller** container
(`PJSIP/<exten>@topbx`), so the PBX sees an ordinary inbound PJSIP call. Originate scenarios are an
`Originate` on the **PBX** itself, so the PBX sees an AMI originate: its `DialBegin` and `DialEnd`
name only the dialed side (`DestChannel`, `DestUniqueid`) and carry no calling channel.

## The twelve scenarios

| Id | Kind | What happens |
|----|------|--------------|
| `S1-ivr-pbx-hangs-up` | inbound to `300` | The PBX answers, waits 2 s and hangs up. No dial, no queue. |
| `S2-ivr-caller-hangs-up` | inbound to `301` | The PBX answers and waits; the caller hangs up 3 s after the answer. |
| `S3-originate-answered-no-dial` | originate `PJSIP/400@tocaller` → `n5-orig,500` | The far end rings 1 s and answers; the PBX waits 2 s and hangs up. No dial onward. |
| `S4-originate-local-answered` | originate `Local/300@from-external/n`, application `Wait(10)` | The local channel runs S1's IVR: answered, 2 s, hung up by the PBX. |
| `S5-originate-never-answered` | originate `PJSIP/401@tocaller`, timeout 4 s | The far end rings and never answers; the originate gives up (`NoAnswer`). |
| `S6-dialer-queued-agent-answers` | originate `PJSIP/400@tocaller` → `n5-orig,510` | Answered, then queued in `n5q`; the member answers, talks 3 s and hangs up. |
| `S7-dialer-queued-abandoned` | originate `PJSIP/400@tocaller` → `n5-orig,520` | Answered, then queued in `n5qempty`, which has no member; the queue gives up after 3 s. |
| `S8-long-ivr` | inbound to `302` | The PBX answers, waits 10 s and hangs up. |
| `S9-control-inbound-dialed` | inbound to `303` | The PBX dials the agent `Local/600@n5-agents/n`, which answers and talks 3 s. |
| `S10-ivr-then-queue-agent-answers` | inbound to `304` | The PBX answers, waits 1 s, then queues in `n5q`; the member answers and talks 3 s. |
| `S11-ivr-then-queue-abandoned` | inbound to `305` | The PBX answers, waits 1 s, then queues in `n5qempty`; the queue gives up after 3 s. |
| `S12-ivr-then-dial-agent` | inbound to `306` | The PBX answers, waits 1 s, then dials the agent, which answers and talks 3 s. |

## Dialplans

PBX, `extensions.conf`:

```ini
[general]
static = yes
writeprotect = no

; Inbound calls from the "caller" container land here (PJSIP anonymous endpoint).
[from-external]
; S1 IVR: the PBX answers, plays for 2 s, and hangs up itself. No Dial, no Queue.
exten => 300,1,Answer()
 same => n,Wait(2)
 same => n,Hangup()
; S2 IVR: the PBX answers and waits; the caller hangs up first.
exten => 301,1,Answer()
 same => n,Wait(60)
 same => n,Hangup()
; S8 long IVR / Voice-AI-shaped: answered, 10 s, PBX hangs up. Longer than the probe's DialingTimeout.
exten => 302,1,Answer()
 same => n,Wait(10)
 same => n,Hangup()
; S9 control: a normal inbound call that is dialed onward to an agent (Local) and answered.
exten => 303,1,Dial(Local/600@n5-agents/n,20)
 same => n,Hangup()
; S10 the usual contact-center inbound: the dialplan answers (welcome prompt), then queues; an agent answers.
exten => 304,1,Answer()
 same => n,Wait(1)
 same => n,Queue(n5q,,,,20)
 same => n,Hangup()
; S11 same, no agent; the queue gives up after 3 s.
exten => 305,1,Answer()
 same => n,Wait(1)
 same => n,Queue(n5qempty,,,,3)
 same => n,Hangup()
; S12 IVR then Dial: the dialplan answers, then dials an agent who answers.
exten => 306,1,Answer()
 same => n,Wait(1)
 same => n,Dial(Local/600@n5-agents/n,20)
 same => n,Hangup()

; Where an AMI Originate lands once the far end answers.
[n5-orig]
; S3 outbound "voice broadcast / outbound Voice AI": answered, no Dial, no Queue, PBX hangs up.
exten => 500,1,Wait(2)
 same => n,Hangup()
; S6 dialer: answered, then queued; an agent answers.
exten => 510,1,Queue(n5q,,,,20)
 same => n,Hangup()
; S7 dialer: answered, then queued; no agent; the queue gives up after 3 s.
exten => 520,1,Queue(n5qempty,,,,3)
 same => n,Hangup()

[n5-agents]
; The queue member / dialed agent: answers and talks for 3 s, then hangs up.
exten => 600,1,Answer()
 same => n,Wait(3)
 same => n,Hangup()
```

PBX, `queues.conf`:

```ini
[general]
persistentmembers = no

[n5q]
strategy = ringall
timeout = 15
joinempty = yes
leavewhenempty = no
member => Local/600@n5-agents/n

[n5qempty]
strategy = ringall
joinempty = yes
leavewhenempty = no
```

Caller, `extensions.conf`:

```ini
[general]
static = yes
writeprotect = no

; Calls the pbx originates to this container (the "customer").
[from-pbx]
; answers after 1 s of ringing and stays up; the pbx side decides when the call ends.
exten => 400,1,Ringing()
 same => n,Wait(1)
 same => n,Answer()
 same => n,Wait(60)
 same => n,Hangup()
; rings and never answers.
exten => 401,1,Ringing()
 same => n,Wait(60)
 same => n,Hangup()

; The far end of calls this container places to the pbx (the originated local leg runs this).
[caller-side]
exten => 900,1,Wait(60)
 same => n,Hangup()
; hangs up 3 s after the pbx answers (S2: the caller ends the IVR call).
exten => 903,1,Wait(3)
 same => n,Hangup()
```

The S2 call is placed with the caller's local leg in `caller-side,903`; every other inbound scenario
uses `caller-side,900`.

## What was changed from the raw capture

Everything not listed here is the byte stream exactly as the PBX sent it.

- **Removed:** the login `Response` (`ActionID: n5-1`, "Authentication accepted") and the
  `Event: SuccessfulAuth` frame. The latter carries a container address, the manager account name
  and a manager session id. Each removal takes the whole frame, including its terminating blank line,
  so the framing of what remains is unchanged.
- **Replaced:** each distinct UUID Asterisk generated during the run (the `BridgeUniqueid` of every
  bridge, and the `Value` of each `BRIDGEPVTCALLID` variable Asterisk set on a bridged PJSIP leg) is
  replaced by a single-digit fill of the same length, in order of first appearance:
  `11111111-1111-1111-1111-111111111111`, then `22222222-…`, up to `88888888-…` (8 per capture). The replacement is consistent within a file,
  so every frame that named the same bridge still names the same one. It exists because the
  repository's recording redaction check rejects any UUID-shaped value that is not a placeholder.
  The replay was compared with and without the fill and reports the same calls.

## The queue-shape captures

Fifteen queue shapes and two calls that never join a queue, run one after another against Asterisk
20.20.1, 22.9.0 and 23.4.1. Each file holds 711 frames after the banner line. They are replayed by
`AmiCaptureReplay.ReplayQueueShapesAsync`, which scores every shape against Asterisk's own verdict in
the same file: app_queue's `AgentConnect` on the caller's channel is an answered visit, and its
`QueueCallerAbandon` an abandoned one.

### Topology

Two containers per version on a private Docker network, with no host ports published:

- **`dut`** — the Asterisk the capture observes. Its PJSIP endpoint `pstn` is the trunk to the other
  container and takes every inbound call (context `from-pstn`). Its endpoints `agent1`, `agent2`,
  `agent3`, `agentphone` and `agentphone2` (context `from-agents`) each have their contact on the
  other container, where a dialplan extension plays the phone.
- **`far`** — a second Asterisk acting as the public network: it places the inbound calls over its
  endpoint `dut`, answers the dialer's customer leg, and plays the phones behind the agent endpoints
  (context `from-dut`).

### How the capture was driven

A raw TCP tap, not the SDK, logged in to the PBX's manager interface (a `read = all` account) one
second before the run started, and wrote every byte the PBX sent on that connection to a file until
45 s passed without a `Newchannel` or a `Hangup`. `timestampevents` was off, so no frame carries an
event time. The run itself was driven by an SDK host connected as a second manager client; its own
action responses went to its own connection and do not appear here.

1. **Agents.** Two AMI `Originate`s on the PBX log in the `app_agent_pool` agents from their phones:
   `PJSIP/agentphone` → `agent-login,1001` and `PJSIP/agentphone2` → `agent-login,1002`.
2. **Shapes.** Each inbound shape is an AMI `Originate` on the far end, `PJSIP/<exten>@dut` with the
   application `Wait` and the caller id `<id> <number>`, so the PBX sees an ordinary inbound call on
   `pstn`. The dialer shape `PD` is instead an `Originate` on the PBX itself: `PJSIP/1001@pstn` into
   `dialer,qp,1`, caller id `Dialer <7000>`.
3. **The transfer.** For `T`, once the receptionist's `PJSIP/agent1` channel is up the driver waits
   1.5 s and sends AMI `BlindTransfer` for that channel to `4015@from-pstn`.
4. **Pacing.** The next shape starts once every call of the current one has ended and 1.5 s passed
   with no AMI traffic, so no two shapes' calls overlap.

### The seventeen shapes

A replay keys each shape by the caller number its caller's channel reports in `Newchannel`. The
dialer's customer leg is created by the PBX before any caller id is set on it, so its `Newchannel`
reports `CallerIDNum: <unknown>` on a `PJSIP/pstn-` channel; a replay reads that pair as `7000`.

| Id | Caller | Extension | What happens | Asterisk: connect / abandon |
|----|--------|-----------|--------------|-----------------------------|
| `L` | 5550001 | 4001 | `Queue(q-local)`; the `Local/agent@agents/n` member rings 2 s and answers. | 1 / 0 |
| `P` | 5550002 | 4002 | `Queue(q-pjsip)`; the `PJSIP/agent1` phone rings 2 s and answers. | 1 / 0 |
| `P2` | 5550003 | 4003 | `Queue(q-ringall)` over `agent1`, which answers, and `agent2`, which never does. | 1 / 0 |
| `PI` | 5550004 | 4004 | The PBX answers, plays 3 s, then `Queue(q-pjsip)`. | 1 / 0 |
| `PD` | 7000 | `dialer,qp` | Dialer: the customer rings 1 s and answers, then `Queue(q-pjsip)`. | 1 / 0 |
| `A` | 5550005 | 4005 | `Queue(q-agent)`; the member `Local/1001@agent-request/n` runs `AgentRequest(1001)`. | 1 / 0 |
| `AO` | 5550006 | 4006 | The same agent through a `Local` member without `/n`, which optimizes away. | 1 / 0 |
| `F` | 5550007 | 4007 | `Queue(q-freepbx)`; a FreePBX-style member `Local/agent1@from-queue/n` that dials `PJSIP/agent1`. | 1 / 0 |
| `XC` | 5550013 | 4013 | `Queue(q-confirm)`; the member's phone answers but a `U()` gosub rejects the call, so the caller is never connected and gives up at 8 s. | 0 / 1 |
| `AX` | 5550014 | 4014 | `Queue(q-agent-ack)`; agent 1002 must acknowledge (`ackcall = yes`) and never does; the caller gives up at 8 s. | 0 / 1 |
| `X1` | 5550008 | 4008 | `Queue(q-noans)`; nobody answers and the caller gives up at 5 s. | 0 / 1 |
| `X2` | 5550009 | 4009 | The PBX answers, then `Queue(q-noans)`; the caller hangs up 5 s after the answer. | 0 / 1 |
| `X3` | 5550010 | 4010 | `Queue(q-noans,,,,4)` times out after 4 s; the dialplan waits 1 s and hangs up. | 0 / 1 |
| `T` | 5550015 | 4011 → 4015 | A direct dial to `agent1`, the receptionist, who blind-transfers the caller to `Queue(q-pjsip3)`; `agent3` answers. | 1 / 0 |
| `O` | 5550016 | 4016 | `Queue(q-noans,,,,4)` times out after 4 s, then `Queue(q-pjsip3)`; `agent3` answers. | 1 / 1 |
| `D` | 5550011 | 4011 | Control, no queue: a direct `Dial(PJSIP/agent1)`, answered. | 0 / 0 |
| `I` | 5550012 | 4012 | Control, no queue: the PBX answers, plays 4 s and hangs up. | 0 / 0 |

### Dialplans, queues and agents

`dut`, `extensions.conf`:

```ini
[general]
static = yes
writeprotect = no

[from-pstn]
exten => 4001,1,Queue(q-local)
 same => n,Hangup()
exten => 4002,1,Queue(q-pjsip)
 same => n,Hangup()
exten => 4003,1,Queue(q-ringall)
 same => n,Hangup()
exten => 4004,1,Answer()
 same => n,Wait(3)
 same => n,Queue(q-pjsip)
 same => n,Hangup()
exten => 4005,1,Queue(q-agent)
 same => n,Hangup()
exten => 4006,1,Queue(q-agent-opt)
 same => n,Hangup()
exten => 4007,1,Queue(q-freepbx)
 same => n,Hangup()
exten => 4013,1,Queue(q-confirm)
 same => n,Hangup()
exten => 4014,1,Queue(q-agent-ack)
 same => n,Hangup()
exten => 4008,1,Queue(q-noans)
 same => n,Hangup()
exten => 4009,1,Answer()
 same => n,Queue(q-noans)
 same => n,Hangup()
exten => 4010,1,Queue(q-noans,,,,4)
 same => n,Wait(1)
 same => n,Hangup()
exten => 4011,1,Dial(PJSIP/agent1,30)
 same => n,Hangup()
exten => 4012,1,Answer()
 same => n,Wait(4)
 same => n,Hangup()
exten => 4015,1,Queue(q-pjsip3)
 same => n,Hangup()
exten => 4016,1,Queue(q-noans,,,,4)
 same => n,Queue(q-pjsip3)
 same => n,Hangup()

[dialer]
exten => qp,1,Queue(q-pjsip)
 same => n,Hangup()

[agents]
exten => agent,1,Ringing()
 same => n,Wait(2)
 same => n,Answer()
 same => n,Wait(60)
 same => n,Hangup()

[from-queue]
exten => agent1,1,Dial(PJSIP/agent1,30)
 same => n,Hangup()

[from-queue-confirm]
exten => agent1,1,Dial(PJSIP/agent1,30,U(sub-reject))
 same => n,Hangup()

[sub-reject]
exten => s,1,Wait(1)
 same => n,Set(GOSUB_RESULT=ABORT)
 same => n,Return()

[agent-request]
exten => _X.,1,AgentRequest(${EXTEN})
 same => n,Hangup()

[agent-login]
exten => _X.,1,AgentLogin(${EXTEN},s)
 same => n,Hangup()

[from-agents]
exten => _X.,1,Hangup()
```

`dut`, `queues.conf`:

```ini
[general]
persistentmembers = no

[qdefaults](!)
strategy = ringall
timeout = 30
retry = 1
wrapuptime = 0
joinempty = yes
leavewhenempty = no
ringinuse = yes
announce-frequency = 0
periodic-announce-frequency = 0

[q-local](qdefaults)
member => Local/agent@agents/n

[q-pjsip](qdefaults)
member => PJSIP/agent1

[q-ringall](qdefaults)
member => PJSIP/agent1
member => PJSIP/agent2

[q-agent](qdefaults)
member => Local/1001@agent-request/n,0,Agent One,Agent:1001

[q-agent-opt](qdefaults)
member => Local/1001@agent-request,0,Agent One,Agent:1001

[q-freepbx](qdefaults)
member => Local/agent1@from-queue/n,0,Agent1 FreePBX,PJSIP/agent1

[q-confirm](qdefaults)
member => Local/agent1@from-queue-confirm/n,0,Agent1 Confirm,PJSIP/agent1

[q-noans](qdefaults)
member => PJSIP/agent2

[q-agent-ack](qdefaults)
member => Local/1002@agent-request/n,0,Agent Two,Agent:1002

[q-pjsip3](qdefaults)
member => PJSIP/agent3
```

`dut`, `agents.conf`:

```ini
[general]

[agent-defaults](!)
ackcall = no
autologoff = 0
wrapuptime = 0

[1001](agent-defaults)
fullname = Agent One

[1002](agent-defaults)
fullname = Agent Two
ackcall = yes
```

`far`, `extensions.conf`:

```ini
[general]
static = yes
writeprotect = no

[from-dut]
; the dialer's customer: rings 1 s, answers, stays 8 s
exten => 1001,1,Ringing()
 same => n,Wait(1)
 same => n,Answer()
 same => n,Wait(8)
 same => n,Hangup()
; the phone behind PJSIP/agent1: rings 2 s, answers, stays until the caller hangs up
exten => agent1,1,Ringing()
 same => n,Wait(2)
 same => n,Answer()
 same => n,Wait(60)
 same => n,Hangup()
; the phone behind PJSIP/agent2: rings and never answers
exten => agent2,1,Ringing()
 same => n,Wait(120)
 same => n,Hangup()
; agent 1001's phone: answers the login call at once and stays
exten => agentphone,1,Answer()
 same => n,Wait(3600)
 same => n,Hangup()
; agent 1002's phone: answers the login call and never sends the acknowledging DTMF
exten => agentphone2,1,Answer()
 same => n,Wait(3600)
 same => n,Hangup()
; the phone behind PJSIP/agent3: rings 2 s, answers
exten => agent3,1,Ringing()
 same => n,Wait(2)
 same => n,Answer()
 same => n,Wait(60)
 same => n,Hangup()
```

`manager.conf` and `pjsip.conf` are not reproduced: they hold the containers' credentials. The
endpoint layout they define is the one under *Topology*.

### What was changed from the raw capture

Each raw capture held 1,863 frames after the banner, about 764 KB, over the 256 KiB per-file cap. It
was reduced by removing **whole frames** of the types the SDK does not read, so every frame that is
left is byte-exact, CRLF framing included, apart from the bridge ids below.

- **Kept** (the same counts in each version): the banner line; every frame of a type
  `VerbaraServer`'s event observer dispatches — `Newchannel` 49, `Newstate` 58, `Hangup` 49,
  `DialBegin` 26, `DialEnd` 32, `BridgeCreate` 17, `BridgeEnter` 35, `BridgeLeave` 35,
  `BridgeDestroy` 16, `QueueCallerJoin` 16, `QueueCallerLeave` 16, `QueueMemberStatus` 151,
  `DeviceStateChange` 157, `AgentLogin` 2, `AgentLogoff` 2, `AgentConnect` 10, `AgentComplete` 10,
  `BlindTransfer` 1, `Unhold` 1; and app_queue's verdict and member frames, which the observer does
  not dispatch — `QueueCallerAbandon` 6, `AgentCalled` 18, `AgentRingNoAnswer` 4 (no `AgentDump` was
  sent). The dispatched set was read from the observer's `switch` when the files were reduced; a type
  it starts dispatching later is not in these files.
- **Removed** (the same counts in each version, 1,152 frames): `VarSet` 737, `Newexten` 93,
  `RTCPSent` 72, `RTCPReceived` 72, `NewConnectedLine` 52, `NewCallerid` 38, `SoftHangupRequest` 28,
  `DialState` 24, `HangupRequest` 22, `LocalBridge` 7, `OriginateResponse` 3, `SuccessfulAuth` 2,
  `FullyBooted` 1, and the login `Response` 1. Every frame that carried a container address
  (`RTCPSent`, `RTCPReceived`, `SuccessfulAuth`) is among them, as are the manager account name and
  session ids `SuccessfulAuth` carries.
- **Replaced:** each of the 17 distinct `BridgeUniqueid` values is replaced by a single-character
  fill of the same length, in order of first appearance: `11111111-1111-1111-1111-111111111111`
  through `99999999-…`, then `aaaaaaaa-…` through `hhhhhhhh-…`. There are more bridges than
  single-character hexadecimal fills, so the last two are not hexadecimal; the SDK treats a bridge
  id as an opaque string. The fill exists for the same reason as in the call-shape captures, the
  recording redaction check.

The reduction was checked by replaying the full capture, the reduced capture before the fill and
the reduced capture after it: every shape scored the same in each (its `CallConnectedEvent`s,
answered, abandoned, left waiting, and the exceptions the observer threw).

## The reload captures

Four queue calls, run one after another against Asterisk 20.20.1, 22.9.0 and 23.4.1, each with its
own caller number. While a caller waited, the tap asked the PBX for the two snapshots
`VerbaraServer.RequestInitialStateAsync` reads on a reload, `Status` and `QueueStatus`, so each file
holds Asterisk's own answers beside the live events around them. A replay can then run the SDK's
reload at the point where Asterisk returned a snapshot, answered by that snapshot, with the live
frames of an outage withheld. Each file holds 360 frames after the banner line. They are replayed one
call at a time by `AmiCaptureReplay.ReplayQueueReloadAsync`, which sets the session manager's clock
from each frame's `Timestamp` and delivers only live frames: a frame that carries an `ActionID` is the
tap's own marker or an answer to the tap's own action.

### Topology and additions

The topology, the dialplans, the queues and the agents are those of
[The queue-shape captures](#the-queue-shape-captures), with these additions and nothing else:

- `manager.conf`, `[general]`: `timestampevents = yes`. Every live event therefore carries a
  `Timestamp` header, Asterisk's own time of the event in seconds with microseconds. The snapshot
  answers (`Status`, `StatusComplete`, `QueueParams`, `QueueMember`, `QueueEntry`,
  `QueueStatusComplete`) carry none.
- `queues.conf`:

  ```ini
  [q-late](qdefaults)
  member => Local/late@agents-late/n
  ```

- `extensions.conf`, in `[from-pstn]`:

  ```ini
  exten => 4021,1,Queue(q-late)
   same => n,Hangup()
  exten => 4022,1,Queue(q-late,,,,4)
   same => n,Wait(3)
   same => n,Queue(q-late)
   same => n,Hangup()
  exten => 4023,1,Queue(q-noans,,,,4)
   same => n,Queue(q-late)
   same => n,Hangup()
  exten => 4024,1,Queue(q-late,,,,1)
   same => n,Queue(q-late)
   same => n,Hangup()
  ```

  and a new context for the member of `q-late`, which rings 10 s and answers:

  ```ini
  [agents-late]
  exten => late,1,Ringing()
   same => n,Wait(10)
   same => n,Answer()
   same => n,Wait(60)
   same => n,Hangup()
  ```

### How the capture was driven

A raw TCP tap, not the SDK, logged in to the PBX's manager interface (a `read = all` account) with
`Events: on` and wrote every byte the PBX sent on that connection to a file. No SDK host was
connected. Each call is an AMI `Originate` on the far end, `PJSIP/<exten>@dut` with the application
`Wait(4)` and the caller id `<id> <number>`: the PBX answers the caller only when the queue connects
it, so the far end hangs up 4 s after the connect. The next call starts once every channel of the
current one has gone and 2 s passed with no `Newchannel` or `Hangup`.

A snapshot is three actions the tap sends on its own connection, in this order, each with its own
`ActionID`:

1. `UserEvent` with `UserEvent: W2qrSnapshot` and `Snapshot: <id>`, `ActionID: w2qr-<id>-mark`.
   Asterisk echoes it as an `Event: UserEvent` frame with its own `Timestamp`, and copies the
   `ActionID` and `Snapshot` headers into it. That `Timestamp` is the instant of the snapshot: the last
   live event before it can be seconds older, because a caller waiting in a queue emits nothing.
2. `Status`, `ActionID: w2qr-<id>-st`.
3. `QueueStatus` with no `Queue` header, so every queue is listed, as the SDK asks on a reload;
   `ActionID: w2qr-<id>-qs`.

Each snapshot is triggered by an event of the call as the tap received it, never by the time since
the originate. In every file each snapshot's answer frames are contiguous: no live event falls
between its first and its last frame. `w2qr` is only the name of the measurement.

### The four calls

| Id | Caller | Extension | Asterisk, in wire order | Snapshots |
|----|--------|-----------|-------------------------|-----------|
| `a` | 5552101 | 4021 | `QueueCallerJoin(q-late)` → `QueueCallerLeave(q-late)` → `AgentConnect(q-late)`, `HoldTime: 10` | `a1`, 3 s after the join: the caller's `QueueEntry` in `q-late`, `Wait: 3` |
| `b` | 5552102 | 4022 | `QueueCallerJoin(q-late)` → `QueueCallerAbandon(q-late)`, `HoldTime: 4` → `QueueCallerLeave(q-late)` → `QueueCallerJoin(q-late)` → `QueueCallerLeave(q-late)` → `AgentConnect(q-late)`, `HoldTime: 10` | `b1`, 1 s after the first `QueueCallerLeave`: no `QueueEntry` for the caller (its `Status` shows `Application: Wait`); `b2`, 2 s after the second join: `q-late`, `Wait: 2` |
| `c` | 5552103 | 4023 | `QueueCallerJoin(q-noans)` → `QueueCallerAbandon(q-noans)`, `HoldTime: 4` → `QueueCallerLeave(q-noans)` → `QueueCallerJoin(q-late)` → `QueueCallerLeave(q-late)` → `AgentConnect(q-late)`, `HoldTime: 10` | `c1`, 2 s after the join to `q-late`: `q-late`, `Wait: 2` |
| `d` | 5552104 | 4024 | `QueueCallerJoin(q-late)` → `QueueCallerAbandon(q-late)`, `HoldTime: 1` → `QueueCallerLeave(q-late)` → `QueueCallerJoin(q-late)` → `QueueCallerLeave(q-late)` → `AgentConnect(q-late)`, `HoldTime: 10` | `d1`, 1 s after the second join: `q-late`, `Wait: 1` |

The order and every value in the table are the same in the three files. Asterisk's verdicts, one
`AgentConnect` or `QueueCallerAbandon` per visit: `a` 1 connect and 0 abandons, `b` 1 and 1, `c` 1
and 1 (the abandon in `q-noans`), `d` 1 and 1. Every `QueueEntry` in every snapshot carries `Wait`.

The snapshot's reported start of the caller's current visit, the marker's `Timestamp` minus `Wait`,
falls between 0.0004 s and 0.0014 s after that visit's `QueueCallerJoin` in every snapshot of every
file. For `d`, the shortest loop (a 1 s timeout straight back into the same queue), that start is
1.0018 s (20.20.1), 1.0022 s (22.9.0) and 1.0018 s (23.4.1) after the call's first
`QueueCallerJoin`; for `b` it is 7.007 s, 7.006 s and 7.008 s.

### What was changed from the raw capture

Each raw capture held 645 frames after the banner, about 251 KB. It was reduced by removing whole
frames, so every frame that is left is byte-exact, CRLF framing included, apart from the bridge ids
below.

- **Kept** (the same counts in each version): the banner line; every frame of a type
  `VerbaraServer`'s event observer dispatches — `Newchannel` 17, `Newstate` 19, `Hangup` 17,
  `DialBegin` 7, `DialEnd` 10, `BridgeCreate` 4, `BridgeEnter` 8, `BridgeLeave` 8, `BridgeDestroy` 4,
  `QueueCallerJoin` 7, `QueueCallerLeave` 7, `QueueMemberStatus` 16, `DeviceStateChange` 53,
  `AgentConnect` 4, `AgentComplete` 4; app_queue's verdict and member frames, which the observer does
  not dispatch — `QueueCallerAbandon` 3, `AgentCalled` 7, `AgentRingNoAnswer` 3; the five snapshot
  markers (`UserEvent` 5); and every frame of the five snapshot answers — the three `Response`
  frames of each snapshot (15), `Status` 13, `StatusComplete` 5, `QueueParams` 55, `QueueMember` 60,
  `QueueEntry` 4, `QueueStatusComplete` 5. The dispatched set was read from the observer's `switch`
  when the files were reduced.
- **Removed** (the same counts in each version, 285 frames): `VarSet` 181, `Newexten` 42,
  `NewCallerid` 13, `NewConnectedLine` 13, `HangupRequest` 10, `SoftHangupRequest` 10, `DialState` 7,
  `LocalBridge` 6, `FullyBooted` 1, `SuccessfulAuth` 1, and the login `Response` 1. `SuccessfulAuth`
  carries a container address, the manager account name and a manager session id.
- **Replaced:** each of the 4 distinct `BridgeUniqueid` values is replaced by a single-character fill
  of the same length, in order of first appearance: `11111111-1111-1111-1111-111111111111` through
  `44444444-…`, for the recording redaction check. 24 frames carry one.

The reduction was checked by reading the raw and the reduced capture with the same script: for every
call, the lifecycle frames in order with their `Timestamp`, `HoldTime` and verdicts, and for every
snapshot its marker, the caller's `Status` and `QueueEntry`, and the reported start, are identical.

## The queue-exit and queue-loop captures

Every way a caller leaves a queue, as Asterisk 20.20.1, 22.9.0 and 23.4.1 report it to a manager user that reads
every event class, `dialplan` included: one call per exit in `queue-exits-*`, each in a queue of its own, and one
caller that a queue times out three times before a member answers in `queue-loop-*`. They are replayed by
`AmiCaptureReplay.ReplayQueueExitsAsync`, which holds each queue to Asterisk's own reports in the same file: its
`QueueCallerAbandon` frames, and its `VarSet` of `QUEUESTATUS` to `TIMEOUT`, attributed to the queue the caller's
channel last left.

### Topology

Two containers per version on a private Docker network, with no host ports published:

- **`dut`** — the Asterisk the capture observes. Its PJSIP endpoint `far` is the trunk to the other container and
  takes every inbound call (context `from-pstn`). Its endpoints `agent1`, `agent2` and `agent3` (context
  `from-agents`) have their contact on the other container, where a dialplan extension plays the phone.
- **`far`** — a second Asterisk: it places the inbound calls over its endpoint `dut` and plays the phones behind the
  member endpoints (context `from-dut`).

### How the capture was driven

A raw TCP tap, not the SDK, logged in to the PBX's manager interface (a `read = all` account; `timestampevents = yes`)
and wrote every frame the PBX sent on that connection. An SDK host was connected as a second manager client, and a
third connection sent the driver's own actions; their action responses went to their own connections and do not
appear here. Each call is an AMI `Originate` on the far end, `PJSIP/<exten>@dut` with the application `Wait`, or, for
the key exit, into the far end's context `caller-key`, which waits 2 s after the PBX answers, sends the DTMF digit
`1` and stays on the line. The calls of one exit ran one after another, each starting at least 1.8 s after the
previous caller's channel hung up.

- **Leave-empty.** Before the call the driver adds `PJSIP/agent2` to `q-lwe` (AMI `QueueAdd`) and removes it
  (`QueueRemove`) 2 s after the caller joined.
- **Redirect.** 2 s after the caller joined, an AMI `Redirect` of the caller's channel to `after-redirect,s,1`.
- **Withdraw.** 2 s after the caller joined, an AMI `QueueWithdrawCaller` for the caller in `q-wd`.
- **Loop.** The far end's `agent3` answers only once the driver has set its database key `h22/answer` to `1`, which
  it does after the caller's third leave.

The run that produced these files placed other calls on the same PBX at the same time (further calls of each exit,
and bursts of ten concurrent callers), so calls of different exits overlap in time. The files keep one call of each.

### The calls

| File | Caller | Extension | Queue | What happens | Asterisk, on the caller's channel |
|------|--------|-----------|-------|--------------|------------------------------------|
| `queue-exits-*` | 50100 | 5001 | `q-ans` | `agent1` rings 1 s and answers. | join, leave, `AgentConnect` |
| `queue-exits-*` | 50200 | 5002 | `q-abn` | The caller hangs up while `agent2` rings. | join, `ABANDONED`, abandon, leave |
| `queue-exits-*` | 50300 | 5003 | `q-tmo` | `Queue(q-tmo,,,,4)` times out; the dialplan waits 1 s. | join, `ABANDONED`, abandon, leave, `QUEUESTATUS=TIMEOUT` |
| `queue-exits-*` | 50600 | 5006 | `q-lwe` | The queue's only member is removed while the caller waits. | join, `ABANDONED`, abandon, leave, `QUEUESTATUS=LEAVEEMPTY` |
| `queue-exits-*` | 50700 | 5007 | `q-key` | The caller presses `1`, a digit of the queue's exit context. | join, leave; no abandon, no `QUEUESTATUS` |
| `queue-exits-*` | 50800 | 5008 | `q-redir` | An AMI `Redirect` moves the caller out of the queue. | join, `ABANDONED`, abandon, leave; no `QUEUESTATUS` |
| `queue-exits-*` | 50900 | 5009 | `q-wd` | An AMI `QueueWithdrawCaller` withdraws the caller. | join, `ABANDONED`, abandon, leave, `QUEUESTATUS=WITHDRAW` |
| `queue-loop-*` | 52100 | 5010 | `q-loop` | Three 4 s visits, each timed out and followed by a 2 s announcement, then a fourth that `agent3` answers. | three times join, `ABANDONED`, abandon, leave, `QUEUESTATUS=TIMEOUT`; then join, leave, `AgentConnect` |

The sequence of each call is the same in the three versions. Asterisk counts every exit above abandoned except the
answered one and the key exit, which it counts neither answered nor abandoned.

### Dialplans and queues

`dut`, `queues.conf` (the queues these files use):

```ini
[general]
persistentmembers = no
shared_lastcall = no

[qdefaults](!)
strategy = ringall
timeout = 15
retry = 1
wrapuptime = 0
servicelevel = 20
joinempty = no
leavewhenempty = no
ringinuse = yes
announce-frequency = 0
periodic-announce-frequency = 0
announce-holdtime = no
announce-position = no
setqueuevar = yes
setqueueentryvar = yes

[q-ans](qdefaults)
member => PJSIP/agent1

[q-abn](qdefaults)
member => PJSIP/agent2

[q-tmo](qdefaults)
member => PJSIP/agent2

[q-lwe](qdefaults)
leavewhenempty = yes
timeout = 2

[q-key](qdefaults)
context = queue-exit
member => PJSIP/agent2

[q-redir](qdefaults)
member => PJSIP/agent2

[q-wd](qdefaults)
timeout = 2
member => PJSIP/agent2

[q-loop](qdefaults)
member => PJSIP/agent3
```

`dut`, `extensions.conf` (the extensions these files use). After each `Queue()` the dialplan reports what app_queue
left on the channel in a `UserEvent` named `H22Exit`; `H22` is only the name of the measurement.

```ini
[from-pstn]
exten => 5001,1,Answer()
 same => n,Queue(q-ans)
 same => n,UserEvent(H22Exit,Queue: q-ans,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: after-queue)
 same => n,Hangup()
exten => 5002,1,Answer()
 same => n,Queue(q-abn)
 same => n,UserEvent(H22Exit,Queue: q-abn,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: after-queue)
 same => n,Hangup()
exten => 5003,1,Answer()
 same => n,Queue(q-tmo,,,,4)
 same => n,UserEvent(H22Exit,Queue: q-tmo,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: after-queue)
 same => n,Wait(1)
 same => n,Hangup()
exten => 5006,1,Answer()
 same => n,Queue(q-lwe)
 same => n,UserEvent(H22Exit,Queue: q-lwe,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: after-queue)
 same => n,Wait(1)
 same => n,Hangup()
exten => 5007,1,Answer()
 same => n,Queue(q-key)
 same => n,UserEvent(H22Exit,Queue: q-key,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: after-queue)
 same => n,Wait(1)
 same => n,Hangup()
exten => 5008,1,Answer()
 same => n,Queue(q-redir)
 same => n,UserEvent(H22Exit,Queue: q-redir,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: after-queue)
 same => n,Hangup()
exten => 5009,1,Answer()
 same => n,Queue(q-wd)
 same => n,UserEvent(H22Exit,Queue: q-wd,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: after-queue)
 same => n,Wait(1)
 same => n,Hangup()
exten => 5010,1,Answer()
 same => n,Set(LOOPN=0)
 same => n(again),Queue(q-loop,,,,4)
 same => n,UserEvent(H22Exit,Queue: q-loop,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: loop-${LOOPN})
 same => n,Wait(2)
 same => n,Set(LOOPN=$[${LOOPN}+1])
 same => n,GotoIf($[${LOOPN}<3]?again)
 same => n,Queue(q-loop)
 same => n,UserEvent(H22Exit,Queue: q-loop,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: loop-final)
 same => n,Hangup()

[queue-exit]
exten => 1,1,UserEvent(H22Exit,Queue: q-key,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: queue-exit)
 same => n,Wait(1)
 same => n,Hangup()

[after-redirect]
exten => s,1,UserEvent(H22Exit,Queue: q-redir,QS: ${QUEUESTATUS},Abandoned: ${ABANDONED},Where: after-redirect)
 same => n,Wait(1)
 same => n,Hangup()

[from-agents]
exten => _X.,1,Hangup()
```

`far`, `extensions.conf`:

```ini
[from-dut]
; the phone behind PJSIP/agent1: rings 1 s, answers, stays until the caller hangs up
exten => agent1,1,Ringing()
 same => n,Wait(1)
 same => n,Answer()
 same => n,Wait(120)
 same => n,Hangup()
; the phone behind PJSIP/agent2: rings and never answers
exten => agent2,1,Ringing()
 same => n,Wait(300)
 same => n,Hangup()
; the phone behind PJSIP/agent3: never answers unless DB(h22/answer) is 1
exten => agent3,1,GotoIf($["${DB(h22/answer)}" = "1"]?ans)
 same => n,Ringing()
 same => n,Wait(300)
 same => n,Hangup()
 same => n(ans),Ringing()
 same => n,Wait(${DB(h22/ring)})
 same => n,Answer()
 same => n,Wait(120)
 same => n,Hangup()

; the caller of the key exit: once the PBX answers, wait 2 s, press 1, and stay
[caller-key]
exten => s,1,Wait(2)
 same => n,SendDTMF(1,250)
 same => n,Wait(30)
 same => n,Hangup()
```

`manager.conf` and `pjsip.conf` are not reproduced: they hold the containers' credentials and addresses.

### What was changed from the raw capture

Each raw capture held about 29 600 frames and 12.4 MB: every call of the run, the concurrent ones included. The tap
read the stream line by line and wrote each frame as its header lines joined by CRLF, followed by the blank line;
the banner line, which the tap read before the first frame, is put back as the file's first line. The files were
reduced by keeping **whole frames**, so every frame that is left is the tap's, CRLF framing included, apart from the
ids below.

- **The channel rule.** A frame is kept when its `Uniqueid` is a kept call's caller channel, or a channel whose
  `Linkedid` is that caller's `Uniqueid` (the member legs the queue dialed for it). A `BridgeCreate` or
  `BridgeDestroy`, which carries no `Uniqueid`, is kept when a kept channel entered that bridge. Every other frame
  is removed: the frames of channels that belong to no kept call (the run's other calls), and every frame that
  names no channel (`QueueMemberStatus`, `DeviceStateChange`, `QueueMemberAdded`, `QueueMemberRemoved`).
- **Removed besides:** `SuccessfulAuth` and `FullyBooted`, and the `VarSet` of `SIPDOMAIN` on a kept channel, which
  carries the PBX container's address (7 in each `queue-exits-*` file, 1 in each `queue-loop-*` file).
  `SuccessfulAuth` carries a container address, the manager account name and a manager session id.
- **Kept** (each `queue-exits-*` file, the same counts in the three versions; 504 frames): `VarSet` 322, `Newexten`
  44, `Newstate` 15, `Newchannel` 14, `Hangup` 14, `DialEnd` 13, `NewConnectedLine` 8, `QueueCallerJoin` 7,
  `QueueCallerLeave` 7, `AgentCalled` 7, `DialBegin` 7, `DialState` 7, `NewCallerid` 7, `SoftHangupRequest` 7,
  `QueueCallerAbandon` 5, `UserEvent` 5, `AgentRingNoAnswer` 3, `BridgeEnter` 2, `BridgeLeave` 2, `HangupRequest` 2,
  and one each of `AgentConnect`, `AgentComplete`, `BridgeCreate`, `BridgeDestroy`, `DTMFBegin` and `DTMFEnd`.
  Each `queue-loop-*` file keeps 301 frames: `VarSet` 204, `Newexten` 26, `DialEnd` 7, `Newstate` 6, `Newchannel` 5,
  `Hangup` 5, `NewConnectedLine` 5, `QueueCallerJoin` 4, `QueueCallerLeave` 4, `AgentCalled` 4, `DialBegin` 4,
  `DialState` 4, `NewCallerid` 4, `QueueCallerAbandon` 3, `AgentRingNoAnswer` 3, `UserEvent` 3, `BridgeEnter` 2,
  `BridgeLeave` 2, and one each of `AgentConnect`, `AgentComplete`, `BridgeCreate`, `BridgeDestroy`, `HangupRequest`
  and `SoftHangupRequest`. Every `VarSet` but `SIPDOMAIN` is kept, so a replay also sees the variables the SDK does
  not read.
- **Replaced:** each distinct UUID-shaped value (the `BridgeUniqueid` and the `BRIDGEPVTCALLID` values) is replaced
  by a single-character fill of the same length, in order of first appearance: `11111111-1111-1111-1111-111111111111`,
  then `22222222-…` and `33333333-…` (3 per file), for the recording redaction check.

## The dialplan-and-parking captures

One run of the `dialplan-and-parking` workload of `scripts/capture-ami-recording.py` (see
[Capturing on a new Asterisk build](#capturing-on-a-new-asterisk-build)) on each of four images, pinned by digest,
captured 2026-10-31. Each file is the first of three takes on its image, copied byte for byte; the three takes of an
image carry the same frame counts.

| Asterisk | Image digest |
|----------|--------------|
| 20.20.1 | `sha256:c202cdf0f0348ab75e6dee49967418ce8c08853644b8a5c00de91f6b4aca4dd1` |
| 22.11.0 | `sha256:d6333b8b331563c5887b98b12da9371ef48317e657d17d81770fe085f335041d` |
| 23.5.0 | `sha256:532e68e4194e968e866a27f321ccce03fdd66bd7e369ffa17c07e7210da0fde1` |
| 24.0.0-rc2 | `sha256:67c68ac8d429defcb12a5608bc76826dd1faa688bfc318db9344d21ce97a8d29` |

The workload runs on one container with Local channels and one PJSIP loopback call. The steps, each behind a
`CaptureMarker`: a call that changes its caller ID in mid-call and jumps to another context (`NewCallerid`,
`Newexten`); a call the tap moves with an AMI `Redirect`; a call that parks itself in space 701 and is picked up by
dialing the space (`ParkedCall`, `UnParkedCall`); one parked and hung up by its caller (`ParkedCallGiveUp`); one parked
with a 3 s timeout (`ParkedCallTimeOut`); `ParkedCalls` and `Parkinglots` listings; and `SendFlash`. Its dialplan,
`res_parking.conf` and `pjsip.conf` are in the script. The manager account reads every class, `dialplan` included.

What these files pin about the wire:

- A parking event names the parked channel only under `Parkee`-prefixed headers (`ParkeeChannel`, `ParkeeUniqueid`,
  `ParkeeExten`, …) and carries no `Channel` or `Uniqueid`. The space is `ParkingSpace`; `ParkeeExten` is the parked
  channel's own extension (`park`), and no `Exten` header exists.
- The lot header is spelled `Parkinglot`. Headers are matched case-insensitively.
- `Newexten` carries `Context`, `Exten`, `Priority` and `Extension`, with `Exten` equal to `Extension`.
- `NewCallerid` carries `CID-CallingPres` as text, `0 (Presentation Allowed, Not Screened)` on every frame here.

Each file keeps 267 frames: `Newexten` 31, `NewCallerid` 17, `NewConnectedLine` 15, `Newchannel` 14, `Hangup` 14,
`Newstate` 14, `ParkedCall` 4 (two of them the answer to the tap's `ParkedCalls`), and one each of `UnParkedCall`,
`ParkedCallTimeOut` and `ParkedCallGiveUp`, among others. The reduction is the script's (below); it replaced 2 UUIDs per
file and no address.

## The transfer and bridge captures

One run of the `renamed-caller-and-participant` workload of `scripts/capture-ami-recording.py` on each of the four
images of [The dialplan-and-parking captures](#the-dialplan-and-parking-captures), by the same digests, captured
2026-11-12. The workload ran ten takes per image; each `renamed-caller-and-participant-asterisk-<version>.raw` is the
first take, reduced with `--keep-steps` to the steps of its closed list (every step but the sequential calls), because
the whole take reduces to about 300 KB, over the 256 KiB cap. The reduction also dropped `ChannelHungup`,
`CoreShowChannel`, `DeviceStateChange`, `DialBegin`, `DialEnd`, `DialState`, `HangupRequest`, `LocalBridge`,
`NewCallerid`, `NewConnectedLine`, `Newexten`, `Newstate`, `SoftHangupRequest` and `VarSet`, and replaced 33 UUIDs per
file and no address. `renamed-caller-and-participant-refer-conference-asterisk-23.5.0.raw` is the `refer-conference`
step of the ninth take on 23.5.0, reduced the same way to that step alone (5 UUIDs replaced): it is kept on purpose, as
the one conference leave of the forty takes that Asterisk sent after its participant's `Hangup`.

Each step runs behind its own `CaptureMarker`; a test replays one step through the server
(`AmiCaptureReplay.ReplayStepsAsync`). What these files pin about the wire, on all four versions:

- **No rename.** No frame renames a channel that joined the queue or the conference.
- **A caller relieved in the queue gets no `QueueCallerLeave`.** In `replaces-queue` (an `INVITE` with `Replaces`) and
  `refer-queue` (an attended transfer by `REFER`), another channel, which never sent a `QueueCallerJoin`, takes the
  caller's place and later leaves; the caller that joined only hangs up, and its `Hangup` comes first. `REFER` links the
  two in one `AttendedTransfer` frame; `Replaces` links nothing.
- **`Action: Bridge` takes a waiting caller out of the queue with no `QueueCallerLeave`** (`bridge-queue`); the caller
  hangs up when the bridged call ends.
- **A normal queue leave arrives before the caller's `Hangup`** (`negative-queue` and the other steps).
- **In the conference that order is not guaranteed.** In the `refer-conference` file the participant
  `Local/peer@capture-00000024;1` hangs up 1.1 ms before its `ConfbridgeLeave`.

## The queue-revisit captures

One run of the `queue-revisit` workload of `scripts/capture-ami-recording.py` with `--sequential-calls 10` on each
image of `docker/asterisk-base-images.txt`, by digest, captured 2026-11-19. Each file is that run's tap reduced with
`--keep-steps revisit-01,once-01`: the first call of each kind.

| Asterisk | Image digest |
|----------|--------------|
| 20.20.1 | `sha256:c202cdf0f0348ab75e6dee49967418ce8c08853644b8a5c00de91f6b4aca4dd1` |
| 22.12.0 | `sha256:470d10b0382e9c822c7b334780f0795e1d09f61e111d798a43b959ba7e959df7` |
| 23.6.0 | `sha256:bed956493e84e22841013d7ba356ce68be529bf11fcf65ef95b59cfd0b4eb1b5` |
| 24.0.0 | `sha256:09d05c27812adc0ab863be12f325acd71bbba040a3d71c639f07dbdc00a7cd7f` |

The workload runs on one container with a PJSIP loopback: the caller is an `Originate` of `PJSIP/revisit-in@loop`,
whose answering leg joins `q-first`; the members `PJSIP/agent1` (`q-first`) and `PJSIP/agent2` (`q-second`) are
endpoints whose contact is the PBX itself, answered in the dialplan after 1 s of ringing. In `revisit-01` (caller
`9101`), once `agent1` answers, an AMI `BlindTransfer` of that member's leg sends the caller to `capture,second`,
`Queue(q-second)`, where `agent2` answers; in `once-01` (caller `9201`) `agent1` answers and the call is hung up.
Each step ends with `UserEvent: CaptureOutcome` (the caller, the members connected, any error).

What these files pin about the wire, on all four versions: the revisit caller gets two `AgentConnect` frames on the
same caller channel, the first `Queue: q-first`, `Interface: PJSIP/agent1`, the second `Queue: q-second`,
`Interface: PJSIP/agent2`, with an `AgentComplete` (`Reason: transfer`) for the first member and a second
`QueueCallerJoin` in between; the control gets one. No `AgentConnect` carries an `Agent` header. In the measured run
every one of the 10 calls of each kind matched this, on every version. They are replayed by
`QueueRevisitCaptureReplayTests`.

Each file keeps 341 or 342 of about 3 445 frames (the other eighteen calls are outside the kept steps) and replaced
8 UUIDs and no address.

## The queue-ring-no-answer captures

One run of the `queue-ring-no-answer` workload of `scripts/capture-ami-recording.py` with `--sequential-calls 3` on
each image of `docker/asterisk-base-images.txt`, by digest (the same four digests as the queue-revisit captures),
captured 2026-11-22. Each file is that run's tap reduced with `--keep-steps rna-01,busy-01,answer-01`: the first call
of each kind.

The workload reuses the queue-revisit loopback. The caller is an `Originate` of `PJSIP/<kind>-in@loop`, whose
answering leg joins one queue per kind; the queues are `linear` with a member timeout of 2 s and `retry = 1`. In
`rna-01` (caller `9301`, `q-rna`) `PJSIP/agent1` rings and never answers, then `PJSIP/agent2` answers after 1 s; in
`busy-01` (caller `9401`, `q-busy`) `PJSIP/agent3` answers `Busy()`, then `agent2` answers; in `answer-01` (caller
`9501`, `q-answer`) `agent2` is the only member and answers. Each step ends with `UserEvent: CaptureOutcome` (the
caller, the members reported not answering and connected, any error).

What these files pin about the wire, on all four versions: the ring-out caller gets exactly one `AgentRingNoAnswer`
with `Queue: q-rna`, `Interface` and `MemberName` `PJSIP/agent1` and `RingTime: 2000`, on the caller's own
`Uniqueid` (the one its `AgentConnect` carries), before one `AgentConnect` of `PJSIP/agent2`; the busy caller gets
exactly one with `Interface: PJSIP/agent3` and `RingTime: 0`; the control gets none. No `AgentRingNoAnswer` carries
an `Agent` header. In the measured run every one of the 3 calls of each kind matched this, on every version. They are
replayed by `QueueRingNoAnswerCaptureReplayTests`.

Each file keeps 444 of about 1 355 frames (the other six calls are outside the kept steps).

## The connected-signal-matrix captures

Four runs of the `connected-signal-matrix` workload, a plug-in to `scripts/capture-ami-recording.py` kept outside this
repository, on the images of `docker/asterisk-base-images.txt` for 22.12.0, 23.6.0 and 24.0.0, by digest (the
queue-revisit digests). Each file is a tap reduced by the script with the same `--drop-events` as every other
capture (the challenge and authentication events, `FullyBooted`, `RTCPReceived`, `RTCPSent`) and the `--keep-steps`
below; the reduction replaced UUIDs (8 to 12 per file) and no address.

| Files | Captured | Kept steps | Frames kept |
|-------|----------|------------|-------------|
| `connected-signal-matrix-asterisk-*` (22.12.0, 23.6.0, 24.0.0) | 2026-11-23 | `plain-01`, `requeue-01` | 379 or 380 of about 8 035 |
| `connected-signal-matrix-repeat-asterisk-22.12.0.raw` | 2026-11-23 | `txbridge-01`, `aq-01`, `hold-01` | 589 of 3 945 |
| `connected-signal-matrix-hangup-asterisk-*` (22.12.0, 23.6.0, 24.0.0) | 2026-11-24 | `requeue-hangup-01`, `aq-hangup-01`, `queue-txdial-01` | 615 or 616 of about 9 300 |
| `connected-signal-matrix-hangup-reversed-asterisk-22.12.0.raw` | 2026-11-24 | `requeue-hangup-01`, `aq-hangup-01`, `queue-txdial-01` | 615 of 1 869 |
| `connected-signal-matrix-unanswered-asterisk-22.12.0.raw` | 2026-11-25 | `aq-timeout-hold-01`, `q-timeout-dial-01` | 413 of 413 |
| `connected-signal-matrix-unanswered-asterisk-23.6.0.raw` | 2026-11-25 | `requeue-timeout-01` | 210 of 414 |
| `connected-signal-matrix-unanswered-asterisk-24.0.0.raw` | 2026-11-25 | `aq-timeout-dial-01` | 293 of 506 |
| `connected-signal-matrix-key-asterisk-22.12.0.raw` | 2026-11-25 | `aq-key-01`, `q-key-dial-01` | 452 of 452 |
| `connected-signal-matrix-key-asterisk-23.6.0.raw` | 2026-11-25 | `q-key-samectx-01` | 132 of 357 |

The workload runs on one container with the queue-revisit PJSIP loopback. Each call is an `Originate` of
`PJSIP/<row>-in@loop`, whose answering leg runs the row's dialplan; the members `PJSIP/agent1` (`q-first`),
`PJSIP/agent2` (`q-second`) and `PJSIP/agent3` are endpoints whose contact is the PBX itself, answered in the dialplan
after 1 s of ringing. The rows kept here:

- `plain-01`: `Dial(PJSIP/agent1,15)`, answered, then hung up.
- `requeue-01`: `Queue(q-first)`, answered by `agent1`, whose leg an AMI `BlindTransfer` sends to `Queue(q-second)`,
  where `agent2` answers.
- `aq-01`: `Dial(PJSIP/agent3,15)`, answered; `agent3` then hangs up and the dialplan runs `Queue(q-second)`, where
  `agent2` answers.
- `hold-01`: `Dial(PJSIP/agent1,15)`, answered; the caller's channel is put on hold and taken off hold.
- `txbridge-01`: `Dial(PJSIP/agent1,15)`, answered; a `BlindTransfer` of `agent1`'s leg sends the caller to an
  extension whose `Local` helper answers, so the caller returns to connected by entering the helper's bridge.
- `queue-txdial-01`: `Queue(q-first)`, answered by `agent1`; a `BlindTransfer` sends the caller to an extension that
  runs `Dial(PJSIP/agent2)`, so the caller returns to connected by that dial's outcome.
- `requeue-hangup-01`: as `requeue-01`, but the caller hangs up while `agent2`'s leg is still ringing in `q-second`.
- `aq-hangup-01`: as `aq-01`, but the caller hangs up while `agent2`'s leg is still ringing in `q-second`.
- `aq-timeout-hold-01`: as `aq-01`, but the dialplan runs `Queue(q-tmo)`, whose only member, `PJSIP/agent4`, rings
  and never answers; the queue's timeout releases the caller to the dialplan, which waits; the caller's channel is put
  on hold, then hangs up.
- `aq-timeout-dial-01`: as `aq-timeout-hold-01`, but after the timeout the dialplan runs `Dial(PJSIP/agent1)`, which
  answers.
- `requeue-timeout-01`: as `requeue-01`, but `agent1`'s `BlindTransfer` sends the caller to `Queue(q-tmo)`, which times
  out; the caller's channel is put on hold, then hangs up.
- `q-timeout-dial-01`: the answering leg runs `Queue(q-tmo)` first, which times out; the dialplan then runs
  `Dial(PJSIP/agent1)`, which answers.
- `aq-key-01`: as `aq-01`, but the dialplan runs `Queue(q-key)`, whose only member, `PJSIP/agent4`, rings and never
  answers; the caller presses `1`, the queue's exit key, which sends it to the exit context `aq-exit`; the caller's
  channel is put on hold there, then hangs up.
- `q-key-dial-01`: the answering leg runs `Answer()` and `Queue(q-keyd)`; the caller presses `1`, which sends it to the
  exit context `qkey-exit-dial`, whose `Dial(PJSIP/agent1)` answers.
- `q-key-samectx-01`: the answering leg runs `Answer()` and `Queue(q-keysame)`, whose exit context is the caller's own;
  the caller presses `1`, its channel is put on hold, then hangs up.

Each step carries `UserEvent: CaptureCheckpoint` frames named for where the call stands (`answered`, `held`,
`transferring`, `wait`, `wait2`, `up`, `end`); a checkpoint that names a `StatusId` and a `QueueStatusId` is followed
by the tap's `Status` and `QueueStatus` answers taken there, which a replay uses as a reconnect reload's snapshots. Each
step ends with `UserEvent: CaptureOutcome` (the row, the caller's number and its `Uniqueid`).

What these files pin about the wire: no `AgentConnect` carries an `Agent` header; `requeue-01` and the hang-up rows
carry a second `QueueCallerJoin` on the same caller channel after the transfer; in `hold-01` the caller's channel
reports one `Hold` and one `Unhold`. In the `-reversed` file the caller's `Hangup` (`Cause: 16`) of
`requeue-hangup-01` precedes app_queue's `Hangup` of `agent2`'s ringing leg (`Cause: 0`); in the three other hang-up
files that member leg's `Hangup` comes first. They are replayed by `ConnectedSignalMatrixReplayTests`.

The `-unanswered` files are a capture of the same workload on the same three digests, captured 2026-11-25, its
recordings reduced again here to the steps above with the same script and options (the 22.12.0 file is the capture's
own reduction, byte for byte). In every timeout row app_queue reports, on the caller's channel and in this order, the
member's `DialEnd` (`NOANSWER`, then `CANCEL`), `QueueCallerAbandon` and `QueueCallerLeave`, and then hangs up the
member's ringing leg (`Cause: 0`); the caller's next report of its own (`Hold`, or the `DialBegin` of the dialplan's
`Dial`) comes 1 or 2 seconds later. They are replayed by `UnansweredQueueVisitReplayTests`.

The `-key` files are a capture of the same workload on the 22.12.0 and 23.6.0 digests, captured 2026-11-25, with five
calls per row; the 22.12.0 file is the capture's own reduction, byte for byte, and the 23.6.0 file its recording
reduced again here to the step above with the same script and options. In every exit-key step app_queue reports no
`QueueCallerAbandon`: after the caller's `DTMFEnd` (`Digit: 1`) the member's `DialEnd` (`CANCEL`) and the
`QueueCallerLeave` carry the exit's `Context`, `Exten: 1` and `Priority: 0`, while the caller's `QueueCallerJoin`
carried its own (`capture-sip`, the row's extension, `Priority: 2`); in `q-key-samectx-01` only `Exten` and `Priority`
differ. No `AgentConnect` follows a key exit. They are replayed by `QueueExitKeyReplayTests`, beside the answered
calls of the files above, whose every leave carries its join's values.

## The conference relief captures

One take of the `cause-signature` workload of `scripts/capture-ami-recording.py` (driver sha256
`17cffbb75382bd3c56b59b44dd83ff3d4acfd86a24250e9255373e8366d22db4`) on each CI image, captured 2026-12-05. The images
are the CI cache images built from `docker/Dockerfile.asterisk` on the pinned bases of `docker/asterisk-base-images.txt`:

| File | Base image digest | CI image id | Source tap sha256 |
|------|-------------------|-------------|-------------------|
| `conference-relief-cause-asterisk-22.12.0.raw` | `sha256:470d10b0382e9c822c7b334780f0795e1d09f61e111d798a43b959ba7e959df7` | `sha256:5bc7abc363980eb4806f09e0a5482bb4018cf1bcab46f3bb18632ad184bb1ed4` | `552eb2b8099c0516e3cf284664d7e67d62aacb3b3dbcf79a937631b83cbbd1c0` |
| `conference-relief-cause-asterisk-23.6.0.raw` | `sha256:bed956493e84e22841013d7ba356ce68be529bf11fcf65ef95b59cfd0b4eb1b5` | `sha256:be9d4303945c10aa2e9750c62659c5ecb9e16753ec9c6717b4e74d9788a1edf9` | `c2467c41668507fa594e3e4cbd963b311172d51e83b01e5706fd5351b904e899` |
| `conference-relief-cause-asterisk-24.0.0.raw` | `sha256:09d05c27812adc0ab863be12f325acd71bbba040a3d71c639f07dbdc00a7cd7f` | `sha256:d124df51e57ae6aa5f83e21f99c6d919cb334bc47818fb60a8c53077cc8ae5f4` | `672de12dd7c8b670ba837163cf9228305631ff1c4a97eb894d25deaf5bc5759e` |

The workload holds an anchor participant (`Local/anchor@capture-…;2`) in the ConfBridge room `capture-room` and then
drives one participant at a time out of the room, in 22 ways, over a PJSIP loopback; after every step the tap lists the
room with `ConfbridgeList`, 1.0 s after the step's exit, and that answer stays in the file with the tap's `ActionID`.
Each file is the first take reduced with `--keep-steps` to `anchor-join` and the first iteration of eight steps, and
`--drop-events VarSet,Newexten` (17 UUIDs replaced, no address):

| Step | What happens |
|------|--------------|
| `R1-replaces-invite-inbound-1` | The participant is relieved by an inbound `INVITE` with `Replaces`. |
| `R2-replaces-invite-outbound-1` | The participant is relieved by an outbound `INVITE` with `Replaces`. |
| `R3-refer-replaces-names-participant-1` | An attended transfer by `REFER` whose `Replaces` names the participant. |
| `R4-refer-replaces-from-participant-1` | An attended transfer by `REFER` sent from the participant's dialog. |
| `N1-bye-inbound-1` | The participant's far end sends a `BYE`. |
| `N4-ami-hangup-cause0-1` | An AMI `Hangup` of the participant, requested with `Cause: 0`. |
| `N5-ami-hangup-cause17-1` | An AMI `Hangup` of the participant, requested with `Cause: 17`. |
| `N9-rtp-timeout-1` | The participant's media stops and `rtp_timeout` hangs it up. |

What these files pin about the wire, on all three versions (`ConferenceReliefCaptureReplayTests` asserts each one):

- **A relieved participant's `Hangup` carries `Cause: 0`, and no leave is sent for it** (`R1`, `R2`). Its successor
  sends no `ConfbridgeJoin`, and the room's listing after the relief shows exactly one new channel. No field of that row
  names the relieved channel. In the measured run this held for every one of the 120 reliefs.
- **An attended transfer by `REFER` comes with the participant's leave, before a `Cause: 16` `Hangup`, and with the
  successor's own join** (`R3`, `R4`).
- **Every normal exit sends the leave before the `Hangup`**, whose cause is `16` (`N1`, and `N4`: Asterisk turns a
  requested `Cause: 0` into `16`), `17` (`N5`) or `44` (`N9`). In the measured run no other way of leaving the room
  gave a participant's `Hangup` `Cause: 0` (0 of 1,080 valid exits over 18 kinds).
- Other legs of a step (the far side of a dialog, a `Local` half that is not the participant) do hang up with
  `Cause: 0`; they never joined the room.

They are replayed into a live server over a real AMI connection by the Live suite (`ConferenceCaptureReplay`), which
answers the SDK's own `ConfbridgeList` with the step's captured answer, its `ActionID` set to the request's.

## The hold-at-hangup captures

One take of the `hold-at-hangup` workload, a plug-in to `scripts/capture-ami-recording.py` (driver sha256
`17cffbb75382bd3c56b59b44dd83ff3d4acfd86a24250e9255373e8366d22db4`) kept outside this repository, on each CI image,
captured 2026-12-07. The images are the CI cache images built from `docker/Dockerfile.asterisk` on the pinned bases of
`docker/asterisk-base-images.txt`:

| File | Base image digest | CI image id | Source tap sha256 |
|------|-------------------|-------------|-------------------|
| `hold-at-hangup-asterisk-22.12.0.raw` | `sha256:470d10b0382e9c822c7b334780f0795e1d09f61e111d798a43b959ba7e959df7` | `sha256:5bc7abc363980eb4806f09e0a5482bb4018cf1bcab46f3bb18632ad184bb1ed4` | `d2c2ee7e889ac4d57a70fd1d809c4611d47b545cda20984c4f8b741ccd6e32d7` |
| `hold-at-hangup-asterisk-23.6.0.raw` | `sha256:bed956493e84e22841013d7ba356ce68be529bf11fcf65ef95b59cfd0b4eb1b5` | `sha256:be9d4303945c10aa2e9750c62659c5ecb9e16753ec9c6717b4e74d9788a1edf9` | `06436f54504a999a83ec251c62277db471ef46254e63d9d338b99bdeeba9e686` |
| `hold-at-hangup-asterisk-24.0.0.raw` | `sha256:09d05c27812adc0ab863be12f325acd71bbba040a3d71c639f07dbdc00a7cd7f` | `sha256:d124df51e57ae6aa5f83e21f99c6d919cb334bc47818fb60a8c53077cc8ae5f4` | `7c52b7f9ff85c90997c4d762201524cb28ba6f2b1d40f6f1dc546335db50eccc` |

Each iteration has four channels on a PJSIP loopback: the caller's phone (`PJSIP/holdloop-…`, an originated
channel that is its own call), the PBX's inbound leg from it (`PJSIP/loop-…`, the call the replay follows), which runs
`Dial(PJSIP/agent1)`, the PBX's outbound leg to `agent1`, and the agent's phone (another `PJSIP/loop-…`, its own call),
which answers at once. Once the inbound leg and `agent1`'s leg are bridged, an ARI hold on the caller's phone reaches
the PBX as a `sendonly` re-INVITE (the endpoint has `moh_passthrough`), so Asterisk puts the inbound leg on hold. The
call then ends while that leg is held, or, in the control, after it is taken off hold. Each take ran ten iterations of
each kind; each file is the take reduced with `--keep-steps` to the first iteration of each kind and
`--drop-events VarSet,Newexten` (202 of 5 012 frames kept, 4 UUIDs replaced, no address):

| Step | What happens |
|------|--------------|
| `X1-holding-phone-bye-1` | The caller's phone hangs up (an AMI `Hangup` of it: a `BYE` reaches the held leg). |
| `X2-far-party-bye-1` | The agent's phone hangs up (a `BYE` reaches `agent1`'s leg; the held leg's `Dial` returns). |
| `X3-ami-hangup-onhold-1` | An AMI `Hangup` of the held leg itself. |
| `U0-unhold-then-bye-1` | Control: an ARI unhold on the caller's phone, then the caller's phone hangs up as in `X1`. |

What these files pin about the wire, on all three versions: within its step, the held leg reports one `Hold` and no
`Unhold`, before or after its `Hangup`, when the call ends while it is held (`X1`, `X2`, `X3`); in the control it
reports one `Unhold` before its `Hangup` and none after it; no other channel of the step reports a hold. The replay
checks each of these on every file. In the measured run, ten iterations of each kind on
each image, this held in 90 of 90 exits on hold and 30 of 30 controls. They are replayed by `HoldAtHangupReplayTests`.

## The left-alone hang-up signal captures

One take of the `left-alone-hangup-signals` workload, a plug-in to `scripts/capture-ami-recording.py` (driver sha256
`17cffbb75382bd3c56b59b44dd83ff3d4acfd86a24250e9255373e8366d22db4`) kept outside this repository, on each CI image,
captured 2026-12-24:

| Files | CI image id | Source tap sha256 |
|-------|-------------|-------------------|
| `left-alone-hangup-signals-*-asterisk-22.12.0.raw` | `sha256:5bc7abc363980eb4806f09e0a5482bb4018cf1bcab46f3bb18632ad184bb1ed4` | `3c1c90c651e1d0daf13c373364af9e5de7d8fa0798c00a04a6b7cfeffb3f4390` |
| `left-alone-hangup-signals-*-asterisk-23.6.0.raw` | `sha256:be9d4303945c10aa2e9750c62659c5ecb9e16753ec9c6717b4e74d9788a1edf9` | `5b8eb708ed63b11a65cf22e8d7c82ae67de254335b08aca2264cf03225e859f3` |
| `left-alone-hangup-signals-*-asterisk-24.0.0.raw` | `sha256:d124df51e57ae6aa5f83e21f99c6d919cb334bc47818fb60a8c53077cc8ae5f4` | `a17bf39b77b1616c272a0933dee9edfbcf1f86eaf515b88b4be0f51e7d70593d` |

In every call an originated channel arrives as the inbound call, an agent answers it and hangs up first, and the
inbound call leaves its bridge empty. Each take ran ten calls per row; each row is reduced into two files, steps
`<row>-1` to `<row>-5` (`…-<row>-1to5-asterisk-<version>.raw`) and `<row>-6` to `<row>-10` (`…-<row>-6to10-…`), with
`--drop-events VarSet,DeviceStateChange,ExtensionStatus`, so each fits the driver's 256 KiB cap:

| Row | Dialplan of the inbound call | What the wire shows after its empty leave |
|-----|------------------------------|-------------------------------------------|
| `hh` | a hang-up handler pushed, then `Dial(PJSIP/agent1,15)` | its `SoftHangupRequest`, its `HangupHandlerRun`, the handler's steps, its `Hangup` |
| `q-hh` | the same handler, then `Queue()` with one static member | as `hh`; the queue does not continue |
| `hh-l` | the same handler, then `Dial()` of a `Local/…/n` member | as `hh`; a `Local` half also leaves a bridge empty |
| `hx-l` | a context with an `h` extension, `Dial()` of a `Local/…/n` member | its `SoftHangupRequest`, then the `h` steps |
| `hh-g` | the same handler, then `Dial(PJSIP/agent1,15,g)`, `NoOp`, `Wait(2)`, `Hangup()` | the `NoOp` step first, with no hang-up request before it; later the request, the handler's run and its steps |

They are replayed by the Live suite's `LeftAloneHangupSignalReplayTests`.

## Capturing on a new Asterisk build

The fifteen call and queue files above were captured by hand-run probes; the `dialplan-and-parking-*` files by the
script below. New captures are made by
`scripts/capture-ami-recording.py`, which starts one throwaway Asterisk from an image pinned by digest,
drives a fixed workload through a raw TCP tap, and writes the reduced recording here with a
`<name>.provenance.json` sidecar:

```sh
python3 scripts/capture-ami-recording.py workloads
python3 scripts/capture-ami-recording.py capture --workload bridges-and-conference \
    --image <repo>:<tag>@sha256:<digest> [--image ...]
python3 scripts/capture-ami-recording.py reduce <name>.tap.raw --out <dir> [--drop-events A,B] [--keep-steps s1,s2]
```

- **The build is in the bytes.** The first frame after the login is an `Event: UserEvent` with
  `UserEvent: CaptureProvenance` and the headers `AsteriskVersion` (the container's `asterisk -V`),
  `Image` (the reference the capture ran, digest included) and `Workload`. The sidecar repeats them with
  the image id Docker resolved, the AMI banner, the steps, and the sha256 of the unreduced tap and of
  the recording. The driver refuses an image whose id is not the digest it was given, and a tag that
  names another version than `asterisk -V`. The file is named `<workload>-asterisk-<version>.raw`.
- **Markers.** Before each step the tap sends `UserEvent: CaptureMarker` with `Step: <id>`; Asterisk
  echoes it into the stream, so a replay can attribute every frame to its step. The tap's own action
  answers stay in the file (they carry its `ActionID`s, `cap-<n>`); a replay that wants only live
  events skips frames with an `ActionID`.
- **What the reduction changes.** It keeps the banner and whole frames, byte-exact. It removes the login
  answer, `SuccessfulAuth`, `FullyBooted`, `RTCPSent`, `RTCPReceived`, the challenge and failed-login
  frames, a `VarSet` of `SIPDOMAIN`, and any type passed in `--drop-events`. It replaces each distinct
  UUID and each bare 32-hex run by a single-character fill of the same length, in order of first
  appearance, and each IPv4 address other than `0.0.0.0` and `127.0.0.1` by `192.0.2.<n>`. It is a pure
  function of the tap and the options: re-reducing a kept tap gives the same bytes. It refuses a result
  over 256 KiB (printing the bytes per frame type), one that still holds the run's manager secret, and
  one that `scripts/check-recording-redaction.py` would reject.
- **The tap is not committed.** It keeps the container's addresses and the manager account name, and
  is written to `--raw-dir` (a temporary directory by default) with a `<name>.tap.json` beside it, which
  is what `reduce` reads.

The `bridges-and-conference` workload runs on one container, with Local channels only: an answered
Local call; a two-party bridge (`Dial` between two Local channels) with `BridgeList`, `BridgeInfo` and
`Status` sent while it is up; a ConfBridge room that two Local participants join and leave, with
`ConfbridgeListRooms`, `ConfbridgeList` and `BridgeList` sent while both are in; and the two listings
again once everything has ended (`ConfbridgeListRooms` then answers `Response: Error`,
`Message: No active conferences.`). Its dialplan and ConfBridge profile are in the script.
