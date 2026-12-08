# Recordings — agi-exec-reply

The bytes a real Asterisk PBX sent to a FastAGI server over one AGI session, for each way an `EXEC` can end. The
server recorded every byte it received before interpreting any of it, so the reply lines here are Asterisk's, not
the output of an SDK encoder. Each file is the whole session as received: the `agi_*` request header up to its blank
line, the reply to `EXEC`, and whatever followed it before the server closed the connection.

The tests replay them through the SDK's own reader and `AgiChannel` (`AgiChannelExecReplyTests`, and the activity
tests in `Verbara.Sdk.Activities.Tests`, which link these files), so what `ExecAsync` returns or throws is checked
against what Asterisk actually sends.

The captures hold only what Asterisk sent, so the command column describes what the server sent rather than
quoting it; the names the tests pass for the missing application and the missing endpoint are their own.

| Case | Command sent | Reply | Then |
|---|---|---|---|
| `missing-app` | `EXEC` of an application name Asterisk does not have, with one argument `x` | `200 result=-2` | nothing |
| `returns-zero` | `EXEC Wait 0.2` | `200 result=0` | nothing |
| `app-hangs-up` | `EXEC Hangup` | `200 result=-1` | `HANGUP` |
| `bye-inside-app` | `EXEC Wait 10`, the far phone hangs up 1 s into it | `200 result=-1` | `HANGUP` |
| `ami-hangup-inside-app` | `EXEC Wait 10`, an AMI `Hangup` of the channel 1 s into it | `200 result=-1` | `HANGUP` |
| `dial-fails` | `EXEC Dial` to a `PJSIP/` endpoint that does not exist, then `GET VARIABLE DIALSTATUS` | `200 result=0` | `200 result=1 (CHANUNAVAIL)` (the reply to the `GET VARIABLE`) |
| `dial-called-party-hangs-up` | `EXEC Dial PJSIP/agent@loop,30` (no `g` option); the agent answers and hangs up first; then `GET VARIABLE DIALSTATUS` and `CHANNEL STATUS` | `200 result=-1` | `200 result=1 (ANSWER)`, `200 result=6` (no `HANGUP`: the caller is still up) |
| `queue-member-hangs-up` | `EXEC Queue cellq`; the member answers and hangs up first; then `GET VARIABLE QUEUESTATUS` and `CHANNEL STATUS` | `200 result=-1` | `200 result=0` (`QUEUESTATUS` unset), `200 result=6` (no `HANGUP`) |
| `app-hangs-up-then-commands` | `EXEC Hangup`; then, 1 s later, `GET VARIABLE CELLMARK`, `CHANNEL STATUS`, `STREAM FILE beep ""` and `EXEC Playback beep` | `200 result=-1` | `HANGUP`, then `200 result=1 (alive)`, `511 …`, `511 …`, `200 result=0` (the replies to those four) |
| `bye-inside-app-then-commands` | `EXEC Wait 10`, the far phone hangs up 1 s into it; then the same four commands | `200 result=-1` | the same as `app-hangs-up-then-commands` |

Each file is one session; it was taken from ten sessions of the same case per version, all ten of which carried the
same reply and the same lines after it, on every version. The `HANGUP` line arrived after the reply in every hangup
session, 40 to 48 ms later. The first six cases are from one capture run (2026-12-07); the last four are from a second
capture run of the same harness (2026-12-08), on images with the same base digests, whose server sent its commands 1 s
after the reply, well after the notice.

| Asterisk | Base image (`docker/asterisk-base-images.txt`) |
|---|---|
| 22.12.0 | `sha256:470d10b0382e9c822c7b334780f0795e1d09f61e111d798a43b959ba7e959df7` |
| 23.6.0 | `sha256:bed956493e84e22841013d7ba356ce68be529bf11fcf65ef95b59cfd0b4eb1b5` |
| 24.0.0 | `sha256:09d05c27812adc0ab863be12f325acd71bbba040a3d71c639f07dbdc00a7cd7f` |

| File | Bytes | sha256 |
|---|---|---|
| `exec-missing-app-asterisk-22.12.0.raw` | 493 | `a244586e9857c99005900d7327589dc2c57c68a6f4e1976ef2cb3de9ce7cee17` |
| `exec-missing-app-asterisk-23.6.0.raw` | 492 | `982d3180ded3b174e2ea29668c60b3ab40e21735271d0d703baa0b8e99d93f80` |
| `exec-missing-app-asterisk-24.0.0.raw` | 492 | `e74373db17d2962e2f9de34dfb3157b96c14278cb9842146864da266ce022daf` |
| `exec-returns-zero-asterisk-22.12.0.raw` | 493 | `0f3d0414526b7bf30e3c768fb5828bac1570426930e6cd5a18113c25de960c1f` |
| `exec-returns-zero-asterisk-23.6.0.raw` | 492 | `a07aa640927d58a36fb56b6ab49bd0a7cffa05de7a7ebd8341a8f1bcd79118b8` |
| `exec-returns-zero-asterisk-24.0.0.raw` | 492 | `5583accd63b45ec0adb9266c8da6946ebdfb2c2d55ea1167a54498bb082f15b6` |
| `exec-app-hangs-up-asterisk-22.12.0.raw` | 500 | `eed6ecf389944db35701fc04419857cbe1565112609a3d368c6c93bf50885af6` |
| `exec-app-hangs-up-asterisk-23.6.0.raw` | 499 | `30afa31333bbaaf75e9816261c03e3bfe5e27d4969acec5332e6bfa8ff38b229` |
| `exec-app-hangs-up-asterisk-24.0.0.raw` | 499 | `dc892126d492df21a0391e7bd86f1a10d0fd28de54bf2a4b64378c43ec01f5d7` |
| `exec-bye-inside-app-asterisk-22.12.0.raw` | 500 | `ca8ffbcad5c1891bf1e2ee3330ad88c9c37b8dd02e2d9019062c1ed06cc152f6` |
| `exec-bye-inside-app-asterisk-23.6.0.raw` | 499 | `c7f742e4461b41f6d42b58ab4f9884b94a3c19a517621fc511ae0436efdd9ecf` |
| `exec-bye-inside-app-asterisk-24.0.0.raw` | 499 | `40a5473022efc67bed2adc6774152763f215f2f84bd1c1a03f01615a0b986fb3` |
| `exec-ami-hangup-inside-app-asterisk-22.12.0.raw` | 500 | `10df636586db4dff999fc41b8b697bac4ca95948625d3ab1ba072f7cf8f41dea` |
| `exec-ami-hangup-inside-app-asterisk-23.6.0.raw` | 499 | `1dc28b08062dc9e2ef93ab575e52f6d44233497eb7d28dc9af221bb942e714e5` |
| `exec-ami-hangup-inside-app-asterisk-24.0.0.raw` | 499 | `dd5013248ffdbff71bcb7cbce227c320bf1da4b51f9be56eb1a1b35731364811` |
| `exec-dial-fails-asterisk-22.12.0.raw` | 520 | `b3fcc3c487dc5e5f9c66791a57ae9de5a2b5f631c67b03eb84a4d00289cbb8ac` |
| `exec-dial-fails-asterisk-23.6.0.raw` | 519 | `b7f399c3134bba07fcf1f76b6b9962ed65b216517022eb55ff8c1685dedcc3c1` |
| `exec-dial-fails-asterisk-24.0.0.raw` | 519 | `b51f16fde70798c01d3388c69e80f764380741c1bdd5d266cf057cce00d7ac95` |
| `exec-dial-called-party-hangs-up-asterisk-22.12.0.raw` | 529 | `c39445458f46b99618cc8ca6f924a3c3bbc5cfaa8366647fe1ddaabb7b5d8c1b` |
| `exec-dial-called-party-hangs-up-asterisk-23.6.0.raw` | 528 | `f7254851f0b6c32b8298d19409b1920cf7e1d42d34a4504f45d1bec572bdac71` |
| `exec-dial-called-party-hangs-up-asterisk-24.0.0.raw` | 528 | `a4b4e5c8135cb028a22eaea8fe2f828ba76f03d5cf86571241568d43c602cefd` |
| `exec-queue-member-hangs-up-asterisk-22.12.0.raw` | 519 | `fe798b74e510de914c3ac08012b3c80c30b83ba6944844a3992c3371440d5205` |
| `exec-queue-member-hangs-up-asterisk-23.6.0.raw` | 518 | `644627ad362578870d4e8392649f43acd05f6cceefe4de6459b1b17aede1970c` |
| `exec-queue-member-hangs-up-asterisk-24.0.0.raw` | 518 | `a3fe777c01c8d6ea8478aad10f631c65f6b55761a37ac73c1ae8406edb897703` |
| `exec-app-hangs-up-then-commands-asterisk-22.12.0.raw` | 665 | `4c8043e59d2747bf32e4b3dfcadc220c2fbd530420bc391fd56cc534b0a043f0` |
| `exec-app-hangs-up-then-commands-asterisk-23.6.0.raw` | 664 | `695d73ab6341a68f1e138bc7afbb8681f73594dac3208f112ba26f738cdd7a93` |
| `exec-app-hangs-up-then-commands-asterisk-24.0.0.raw` | 664 | `0118da16e6ef1c7273beec05494f85d620c3ef688e4c67bd2db232f8f925abe3` |
| `exec-bye-inside-app-then-commands-asterisk-22.12.0.raw` | 664 | `9c452c931ba4b187296259f5795cf16f9324df61e18f6d3a6411a283295d7a54` |
| `exec-bye-inside-app-then-commands-asterisk-23.6.0.raw` | 663 | `4226717d4b15186dcf89692c9010c1867c52fe25f902e2620df4c2f7dbc6b31d` |
| `exec-bye-inside-app-then-commands-asterisk-24.0.0.raw` | 663 | `b9458155fc2f2e0cdd982372ced28e7966a1a4f57a8c97e86b4d586073161ba5` |

What these captures do not show: an application that returns `-1` on arguments it rejects (the two tried, `Wait abc`
and `Dial` with no argument, returned `0`); `Dial` with its `g` option; and a command sent inside the 40 to 48 ms
between a `-1` reply and the `HANGUP` notice.
