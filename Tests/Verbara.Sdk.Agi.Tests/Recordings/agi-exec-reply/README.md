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

Each file is one session; it was taken from ten sessions of the same case per version, all ten of which carried the
same reply and the same lines after it, on every version. The `HANGUP` line arrived after the reply in every hangup
session, 40 to 48 ms later.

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

What these captures do not show: an application that returns `-1` while the channel stays up (for example on
arguments it rejects), and what a command sent after the `HANGUP` line is answered with.
