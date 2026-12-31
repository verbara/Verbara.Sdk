# Recordings — agi-exec-reply

The bytes a real Asterisk PBX sent to a FastAGI server over one AGI session, for each way an `EXEC` can end, and the
replies it sent to `GET VARIABLE` (see the last section). The server recorded every byte it received before
interpreting any of it, so the reply lines here are Asterisk's, not the output of an SDK encoder. Each `exec-*` file is
the whole session as received: the `agi_*` request header up to its blank
line, the reply to `EXEC`, and whatever followed it before the server closed the connection.

The tests replay them through the SDK's own reader and `AgiChannel` (`AgiChannelExecReplyTests`, and the activity
tests in `Verbara.Sdk.Activities.Tests`, which link these files), so what `ExecAsync` returns or throws is checked
against what Asterisk actually sends.

The captures hold only what Asterisk sent, so the command column describes what the server sent rather than
quoting it; the names the tests pass for the missing application and the missing endpoint are their own.

The `exec-*` captures were taken with `EXEC` sent unquoted (`EXEC Dial PJSIP/...`). Since 2.12.0 the SDK sends the
application and its argument string each in double quotes (`EXEC "Dial" "PJSIP/..."`), and the replay tests send that
form against these replies. A real-Asterisk integration test (`FastAgiExecQuotingIntegrationTests`) checks that
Asterisk answers both forms with the same reply: a quoted and an unquoted `Dial` to a missing endpoint both get
`200 result=0` and `DIALSTATUS` `CHANUNAVAIL`, and a quoted `NoOp` gets `200 result=0`.

| Case | Command sent | Reply | Then |
|---|---|---|---|
| `missing-app` | `EXEC` of an application name Asterisk does not have, with one argument `x` | `200 result=-2` | nothing |
| `returns-zero` | `EXEC Wait 0.2` | `200 result=0` | nothing |
| `app-hangs-up` | `EXEC Hangup` | `200 result=-1` | `HANGUP` |
| `bye-inside-app` | `EXEC Wait 10`, the far phone hangs up 1 s into it | `200 result=-1` | `HANGUP` |
| `ami-hangup-inside-app` | `EXEC Wait 10`, an AMI `Hangup` of the channel 1 s into it | `200 result=-1` | `HANGUP` |
| `dial-fails` | `EXEC Dial` to a `PJSIP/` endpoint that does not exist, then `GET VARIABLE DIALSTATUS` | `200 result=0` | `200 result=1 (CHANUNAVAIL)` (the reply to the `GET VARIABLE`) |
| `dial-called-party-hangs-up` | `EXEC Dial PJSIP/agent@loop,30` (no `g` option); the agent answers and hangs up first; then `GET VARIABLE DIALSTATUS` and `CHANNEL STATUS` | `200 result=-1` | `200 result=1 (ANSWER)`, `200 result=6` (no `HANGUP`: the caller is still up) |
| `queue-member-hangs-up` | `EXEC Queue vsdkq`; the member answers and hangs up first; then `GET VARIABLE QUEUESTATUS` and `CHANNEL STATUS` | `200 result=-1` | `200 result=0` (`QUEUESTATUS` unset), `200 result=6` (no `HANGUP`) |
| `app-hangs-up-then-commands` | `EXEC Hangup`; then, 1 s later, `GET VARIABLE MARK`, `CHANNEL STATUS`, `STREAM FILE beep ""` and `EXEC Playback beep` | `200 result=-1` | `HANGUP`, then `200 result=1 (alive)`, `511 …`, `511 …`, `200 result=0` (the replies to those four) |
| `bye-inside-app-then-commands` | `EXEC Wait 10`, the far phone hangs up 1 s into it; then the same four commands | `200 result=-1` | the same as `app-hangs-up-then-commands` |
| `dial-caller-hangs-up` | `EXEC Dial PJSIP/agentlong@loop,30`; the agent answers, then the caller is hung up (AMI `Hangup`) while bridged; at once after the reply, `GET VARIABLE DIALSTATUS`, then `GET VARIABLE MARK` and `CHANNEL STATUS` | `200 result=-1` | `HANGUP`, `200 result=1 (ANSWER)`, `200 result=1 (alive)`, `511 …` |
| `queue-caller-hangs-up` | `EXEC Queue vsdkqlong`; the member answers, then the caller is hung up while bridged; at once, `GET VARIABLE QUEUESTATUS`, then `GET VARIABLE MARK` and `CHANNEL STATUS` | `200 result=-1` | `HANGUP`, `200 result=0` (`QUEUESTATUS` unset), `200 result=1 (alive)`, `511 …` |
| `dial-caller-hangs-up-read-later` | as `dial-caller-hangs-up`, with the three commands sent 1 s after the reply | `200 result=-1` | the same lines as `dial-caller-hangs-up` |
| `dial-called-party-hangs-up-read-at-once` | as `dial-called-party-hangs-up`, with `GET VARIABLE DIALSTATUS`, `GET VARIABLE MARK` and `CHANNEL STATUS` sent at once after the reply | `200 result=-1` | `200 result=1 (ANSWER)`, `200 result=1 (alive)`, `200 result=6` (no `HANGUP`) |
| `queue-member-hangs-up-read-at-once` | as `queue-member-hangs-up`, with `GET VARIABLE QUEUESTATUS`, `GET VARIABLE MARK` and `CHANNEL STATUS` sent at once after the reply | `200 result=-1` | `200 result=0`, `200 result=1 (alive)`, `200 result=6` (no `HANGUP`) |

Each file is one session; it was taken from ten sessions of the same case per version, all ten of which carried the
same reply and the same lines after it, in the same order, on every version. The `HANGUP` line never arrived before the
reply. The first six cases are from one capture run (2026-12-07); the next four are from a second capture run of the
same harness (2026-12-08), on images with the same base digests, whose server sent its commands 1 s after the reply,
well after the notice, which arrived 40 to 48 ms after the reply. The last five are from a third capture run
(2026-12-08, same base digests), whose server sent its first command as soon as the reply arrived (0.03 to 0.18 ms
later), except in `dial-caller-hangs-up-read-later`, the control, which waited 1 s.

The files hold only the bytes received, so the order those lines reached the server in, relative to the commands it
sent, is recorded here; the tests replay these five in that order (`AgiExecCapture.OpenInOrderAsync`), each line only
after the commands before it were sent. `X` is the `EXEC`, `R` its reply, `Ck` the k-th command after it, `Ak` that
command's reply, `H` the `HANGUP` notice:

| Case | Order received (30 of 30 sessions) |
|---|---|
| `dial-caller-hangs-up`, `queue-caller-hangs-up` | `X R C1 H A1 C2 A2 C3 A3` |
| `dial-caller-hangs-up-read-later` | `X R H C1 A1 C2 A2 C3 A3` |
| `dial-called-party-hangs-up-read-at-once`, `queue-member-hangs-up-read-at-once` | `X R C1 A1 C2 A2 C3 A3` |

When the caller hung up and the server sent a command at once, the notice reached it 0.004 to 0.070 ms after that
command and the command's reply 40 to 48 ms after it; without a command, the notice came 40 to 48 ms after the reply.
Both orders are what Asterisk sends: it writes the notice right after the reply and answers the command at once, and
the 40 to 48 ms is the time its unacknowledged write waits for the server's acknowledgement (its socket does not set
`TCP_NODELAY`), which a command sent at once carries. That reading of the delay is from Asterisk's source and the
timings, not measured on its own. Every `GET VARIABLE` sent at once was answered with the variable (150 of 150
sessions across the three versions, the caller hung up in 90 of them), never with `511`.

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
| `exec-dial-caller-hangs-up-asterisk-22.12.0.raw` | 609 | `0074b0263c07a7cdaea91dd2f231b2e95c428d51895247d45eee23ee0b7f51bc` |
| `exec-dial-caller-hangs-up-asterisk-23.6.0.raw` | 608 | `ccf997eff33afe168ce20128b734c6061c470f60f802f80ca9fe19f73ab9f8a5` |
| `exec-dial-caller-hangs-up-asterisk-24.0.0.raw` | 608 | `c6fb687bf87724f265fd3e27d48cce86389fe18843a09e24560dee822f1531c7` |
| `exec-queue-caller-hangs-up-asterisk-22.12.0.raw` | 599 | `35b70af76ecc9cdee4c7832badb6c47db3d2e1d1bd4ca848cf60bd023fab6dbd` |
| `exec-queue-caller-hangs-up-asterisk-23.6.0.raw` | 598 | `e8a87bc398660bf9094084da451f46b4fdaf8474fbca274cd8ca8143f8835603` |
| `exec-queue-caller-hangs-up-asterisk-24.0.0.raw` | 598 | `f1650551ca9677015ece20b8f360d34a4111d5bd1d9132cea433aee6609e2f79` |
| `exec-dial-caller-hangs-up-read-later-asterisk-22.12.0.raw` | 609 | `096c9b627137a6b32f260c849d3b09f40c9210d5dae9f52924c44aa9cd4323b6` |
| `exec-dial-caller-hangs-up-read-later-asterisk-23.6.0.raw` | 608 | `5a80f212e8d4c2fff9419562696d891d69c5b078a9ed446fa118e8f100ae487e` |
| `exec-dial-caller-hangs-up-read-later-asterisk-24.0.0.raw` | 608 | `0d18599fce94166fb15d76d4dc24754dd00d56f17078d22b858cf556c7206efd` |
| `exec-dial-called-party-hangs-up-read-at-once-asterisk-22.12.0.raw` | 549 | `80b5bb3fb4644dea5ea20d1cdce12b38c8347f37e5b2397383505f571627369d` |
| `exec-dial-called-party-hangs-up-read-at-once-asterisk-23.6.0.raw` | 548 | `a0c06ad27aa497cb79194693127af3d5dc6998e311e6c9eb8fac7279124f81ae` |
| `exec-dial-called-party-hangs-up-read-at-once-asterisk-24.0.0.raw` | 548 | `c175e6838d8c52bb88853fa7f8c296a1d219292072892a1b7c46a163f8386164` |
| `exec-queue-member-hangs-up-read-at-once-asterisk-22.12.0.raw` | 541 | `a1a0f8febc1663c9c4c594f42441c673b9edde1f12f6ca033242b78777d6ce1c` |
| `exec-queue-member-hangs-up-read-at-once-asterisk-23.6.0.raw` | 540 | `7035beef676bf71a2bb0b586045cc7b43001b4dfdff0bef462850cf584116376` |
| `exec-queue-member-hangs-up-read-at-once-asterisk-24.0.0.raw` | 540 | `a9d7764d3fcbca48fbf7055f76ff4b843d0cf4b2ec91426c0985316ea97a51ef` |

What these captures do not show: an application that returns `-1` on arguments it rejects (the two tried, `Wait abc`
and `Dial` with no argument, returned `0`); `Dial` with its `g` option; and the order of a command sent at once after
the reply on a socket that acknowledges at once, which would let the notice reach the server before that command.

## `GET VARIABLE` replies

The `getvar-*` files are from a fourth capture run (2026-12-08, same base digests), whose server read one variable or
function per command, 21 commands per session in a shuffled order (the ones not kept here are `GET FULL VARIABLE`; three of those are kept
as `fullvar-*` files, see "`GET FULL VARIABLE` replies"), ten
sessions per version. Every
command got the same reply in all ten sessions on every version. Each file holds the request header of the session
with the lowest id and, after it, the one reply line Asterisk sent to that command, byte for byte; the other replies
of that session are left out, so files whose reply is the same line are byte-identical. In every session an AMI read
of each variable confirmed it held the value the case names.

| Case | `GET VARIABLE` of | Reply |
|---|---|---|
| `unset` | a variable never set | `200 result=0` |
| `zero` | a variable set to `0` | `200 result=1 (0)` |
| `empty` | a variable set to nothing | `200 result=1 ()` |
| `closing-parenthesis` | a variable set to `a)b` | `200 result=1 (a)b)` |
| `parenthesised` | a variable set to `(x)` | `200 result=1 ((x))` |
| `function-channel-state` | the function `CHANNEL(state)` | `200 result=1 (Up)` |
| `function-shared-without-store` | the function `SHARED` of a name never stored | `200 result=0` |
| `function-db-missing-key` | the function `DB` of a key that does not exist | `200 result=1 ()` |
| `function-unknown` | a function Asterisk does not have | `200 result=0` |

Asterisk neither escapes nor balances the parentheses of a value: the value is everything between the `(` after
`result=1 ` and the last `)` of the line. No value (`result=0`), an empty value (`()`) and the text `0` (`(0)`) are
three different replies. A function that ran and found nothing replies `()`; one that does not exist or failed
replies `result=0`.

What these captures do not show: a value holding a line break (see the next section), a long or non-ASCII value and a
value with leading or trailing spaces (see "Spaces, UTF-8 text and the 1023-byte cut" below), and a name holding a
space (unquoted, it gets a usage error: see the last section).

| File | Bytes | sha256 |
|---|---|---|
| `getvar-unset-asterisk-22.12.0.raw` | 492 | `0db7a73a9cb3836965afea0b976816f5665e6ce17d07f0419af4c3dfec5858ae` |
| `getvar-zero-asterisk-22.12.0.raw` | 496 | `9190db78b5464e3a08345fe509571da5b04a48c6ca7e5ea3a34bac66b385830c` |
| `getvar-empty-asterisk-22.12.0.raw` | 495 | `0eb8642737bb89bd640f4f76fcd834503be473d91624865340c9aafd8ddbfa28` |
| `getvar-closing-parenthesis-asterisk-22.12.0.raw` | 498 | `4330933794afb9016670ab439cbfeac40ffab6233536b3f5ffa61f2833f6d9aa` |
| `getvar-parenthesised-asterisk-22.12.0.raw` | 498 | `d437d31cac3211661573eabb6501f6531aac612040382b4c451346913b892761` |
| `getvar-function-channel-state-asterisk-22.12.0.raw` | 497 | `66b223b7069f7d716742bf7ac8afe048585e6bbd86f6b6fd93d5006de42702f1` |
| `getvar-function-shared-without-store-asterisk-22.12.0.raw` | 492 | `0db7a73a9cb3836965afea0b976816f5665e6ce17d07f0419af4c3dfec5858ae` |
| `getvar-function-db-missing-key-asterisk-22.12.0.raw` | 495 | `0eb8642737bb89bd640f4f76fcd834503be473d91624865340c9aafd8ddbfa28` |
| `getvar-function-unknown-asterisk-22.12.0.raw` | 492 | `0db7a73a9cb3836965afea0b976816f5665e6ce17d07f0419af4c3dfec5858ae` |
| `getvar-unset-asterisk-23.6.0.raw` | 491 | `4242768ba0123007abc52e05cb572c218ca3ab2dadb3449bc3c91f04fae98026` |
| `getvar-zero-asterisk-23.6.0.raw` | 495 | `c780b69e5c7d140a2957cbefc803a4f463f83ad332a0c80078d6cee78c512e41` |
| `getvar-empty-asterisk-23.6.0.raw` | 494 | `96b08c1d35e8e36b684d961c51350bc285d00233cd6454f9937355d68963f7e6` |
| `getvar-closing-parenthesis-asterisk-23.6.0.raw` | 497 | `075c5aee375ec277dc2dcb31813219634ea738bab49d395331435b9e5c2bc58a` |
| `getvar-parenthesised-asterisk-23.6.0.raw` | 497 | `ecef41b6090f9f0645a06713ea8b58dbe3799f7b694553e332fb150d69559970` |
| `getvar-function-channel-state-asterisk-23.6.0.raw` | 496 | `2b16f7a9c51c28b13c403e55aa50822abc936ad2c616961e52e820b1be172c05` |
| `getvar-function-shared-without-store-asterisk-23.6.0.raw` | 491 | `4242768ba0123007abc52e05cb572c218ca3ab2dadb3449bc3c91f04fae98026` |
| `getvar-function-db-missing-key-asterisk-23.6.0.raw` | 494 | `96b08c1d35e8e36b684d961c51350bc285d00233cd6454f9937355d68963f7e6` |
| `getvar-function-unknown-asterisk-23.6.0.raw` | 491 | `4242768ba0123007abc52e05cb572c218ca3ab2dadb3449bc3c91f04fae98026` |
| `getvar-unset-asterisk-24.0.0.raw` | 491 | `55ce8ac6d7c04f41802d7db69e9fc2ea242fe116ce26cd6bdd5367ec538cc245` |
| `getvar-zero-asterisk-24.0.0.raw` | 495 | `42410b932519161ff59955c272f3932ee044cfc423299c1068eff914951cb214` |
| `getvar-empty-asterisk-24.0.0.raw` | 494 | `c2fd72a13c8df27bf05d70cdfb426fe916c1e3aa158dbc743d877e5a48ddb3e9` |
| `getvar-closing-parenthesis-asterisk-24.0.0.raw` | 497 | `4b6ee1e7b3bcb49a43c714265de4b460dce42b24658d3da549dca4a10fd03ac3` |
| `getvar-parenthesised-asterisk-24.0.0.raw` | 497 | `2ecaa0ec3f75a0187d6d2e39d7439abe84d5f1944b6fc2f8deff9ec12bc401fd` |
| `getvar-function-channel-state-asterisk-24.0.0.raw` | 496 | `861de40748ee0d11b0071789b9ee882306cde96575ed9f7967d8c256773cb1ad` |
| `getvar-function-shared-without-store-asterisk-24.0.0.raw` | 491 | `55ce8ac6d7c04f41802d7db69e9fc2ea242fe116ce26cd6bdd5367ec538cc245` |
| `getvar-function-db-missing-key-asterisk-24.0.0.raw` | 494 | `c2fd72a13c8df27bf05d70cdfb426fe916c1e3aa158dbc743d877e5a48ddb3e9` |
| `getvar-function-unknown-asterisk-24.0.0.raw` | 491 | `55ce8ac6d7c04f41802d7db69e9fc2ea242fe116ce26cd6bdd5367ec538cc245` |

## Values holding a line break

Asterisk does not escape a line feed in a value: a value holding one arrives over two reply lines. The four cases below
are from two capture runs (2026-12-09, same base digests), ten sessions per version, whose server read the variables a
dialplan had set before the AGI call. Every session on every version got the same bytes for each case. Each file holds
the request header of the session with the lowest id and, after it, the reply lines Asterisk sent to that
`GET VARIABLE`, byte for byte; in the last three cases the server sent `GET VARIABLE MARK` next, and its reply,
`200 result=1 (alive)`, follows. `GET FULL VARIABLE` of the same value got the same reply lines in every session.
`AgiChannelUnclosedValueTests` replays them.

| Case | `GET VARIABLE` of a variable set to | Reply | Then |
|---|---|---|---|
| `line-feed` | `a` LF `b` | `200 result=1 (a`, then `b)` | nothing (the server's next command differs between sessions) |
| `carriage-return-line-feed` | `a` CR LF `b` | `200 result=1 (a` CR, then `b)` | `200 result=1 (alive)` |
| `line-feed-then-reply-line` | `a` LF `200 result=1 (x)` | `200 result=1 (a`, then `200 result=1 (x))` | `200 result=1 (alive)` |
| `parenthesis-line-feed-then-reply-line` | `a)` LF `200 result=1 (x` | `200 result=1 (a)`, then `200 result=1 (x)` | `200 result=1 (alive)` |

The first line of the first three cases opens the value and never closes it. In the last, each line is by itself a
well-formed reply: nothing in the bytes tells the second line from the reply to a next command. A CR is sent as it is,
inside the value or at the end of its first line. In every session a dialplan event reported the length of each
variable as set (3, 4, 18 and 18 bytes).

| File | Bytes | sha256 |
|---|---|---|
| `getvar-line-feed-asterisk-22.12.0.raw` | 499 | `72b1d7d3440c7032263dc807fbd0e7104106ebc1d7e71fdd7d1a68ba1f7e9274` |
| `getvar-line-feed-asterisk-23.6.0.raw` | 498 | `33cffc22427225dbaac2acba0424dc2e32ac83b4523649739df696fe5d9413fb` |
| `getvar-line-feed-asterisk-24.0.0.raw` | 498 | `f0c908dc9ceedd8f578de5ae9bb72bacff6032aaca859b0126d1fa601516f6ef` |
| `getvar-carriage-return-line-feed-asterisk-22.12.0.raw` | 521 | `7a58288c64c32ce504ada470681a7c93b94e658a4781ca63c118296a15ae6e20` |
| `getvar-carriage-return-line-feed-asterisk-23.6.0.raw` | 520 | `881e962fca1bee5608a4bbe716a744619df363a8b3d37ccf044d9358247aaa05` |
| `getvar-carriage-return-line-feed-asterisk-24.0.0.raw` | 520 | `e0b31df45da619b4644e536e700bba88d83c34a7c33ff615e1f50e19ca10bae6` |
| `getvar-line-feed-then-reply-line-asterisk-22.12.0.raw` | 535 | `bbcffd713ccef3e95f952dd4734c18f7e00f2ebc7a3081270451b4622b47e4f1` |
| `getvar-line-feed-then-reply-line-asterisk-23.6.0.raw` | 534 | `e9c27271608b6afeae19af37b7e5f9c441b9fd4696f1eec6f36ca91fc019e8a6` |
| `getvar-line-feed-then-reply-line-asterisk-24.0.0.raw` | 534 | `f405e99a8c19e1e234dc60df54eee8dcc895883ae8a09be2c154916af42d620e` |
| `getvar-parenthesis-line-feed-then-reply-line-asterisk-22.12.0.raw` | 535 | `15d1465c5cd4cdfa80a5df0b547443490ee05852e16081ee1aa31deb09fc380a` |
| `getvar-parenthesis-line-feed-then-reply-line-asterisk-23.6.0.raw` | 534 | `c0daa4990400a6b42eb199d102bb5790e44d540b02ee757e131c0768e6863c9f` |
| `getvar-parenthesis-line-feed-then-reply-line-asterisk-24.0.0.raw` | 534 | `bc23e7597c811c8cfadd4c6eb8d547ea75fd4fc62ec4c2acdc584fb98427d08d` |

## Spaces, UTF-8 text and the 1023-byte cut

The first two cases are from a capture run (2026-12-09, same base digests) whose server read 16 variables per session,
one per command, in a shuffled order about 300 ms apart, ten sessions per version; the last three are from a second
capture run (2026-12-09, same base digests) whose server sent `GET VARIABLE CELLMARK` after every command, ten sessions
per version. Every session on every version got the same bytes for each case. Each file holds the request header of the
session with the lowest id and, after it, the one reply line Asterisk sent to that `GET VARIABLE`, byte for byte; in
the last three cases the reply to `GET VARIABLE CELLMARK`, `200 result=1 (alive)`, follows. In every session a dialplan
event reported the length in bytes of each variable as set (7, 7, 1024, 1024 and 1025). `AgiChannelGetVariableTests`
replays them.

| Case | `GET VARIABLE` of a variable set to | Reply |
|---|---|---|
| `space-edged` | two spaces, `a b`, two spaces | `200 result=1 (  a b  )` |
| `non-ascii` | `ñandú` (UTF-8 bytes `c3 b1 61 6e 64 c3 ba`) | `200 result=1 (ñandú)`, the same seven bytes |
| `cut-two-byte-character` | 1022 bytes of `0123456789abcdef` repeated, then `ñ` (`c3 b1`) | the 1022 bytes and `c3`, then `)` |
| `cut-three-byte-character-after-two-bytes` | 1021 bytes of the same run, then `€` (`e2 82 ac`) | the 1021 bytes and `e2 82`, then `)` |
| `cut-three-byte-character-after-one-byte` | 1022 bytes of the same run, then `€` | the 1022 bytes and `e2`, then `)` |

Asterisk sends a value's bytes as they are: spaces at its edges are kept, and UTF-8 text arrives as its UTF-8 bytes.
It sends back only the first 1023 bytes of a value, and the cut does not respect characters, so a character that
straddles it arrives as its first one or two bytes; the reply still closes on its line. The SDK reads each reply line
as UTF-8, so those bytes read as one U+FFFD replacement character. Since the cut reply is 1023 bytes long, the SDK
reads a plain variable name again with `GET FULL VARIABLE` (see "Reading a 1023-byte value again"); those capture runs
did not send it for these variables, so the tests write its reply, the value as set, and replay every other line as
captured. What these captures do not show: `GET FULL VARIABLE` of these values, and a cut that leaves three bytes of a
four-byte character.

| File | Bytes | sha256 |
|---|---|---|
| `getvar-space-edged-asterisk-22.12.0.raw` | 503 | `4e0d407b680a12426a667c2c18e1401e1eef4a40ef6fc29deb63775a6a480294` |
| `getvar-space-edged-asterisk-23.6.0.raw` | 502 | `a7829353dc255af5201caf80c5151b2681b76e20f9a2028fb23db25b82d740a5` |
| `getvar-space-edged-asterisk-24.0.0.raw` | 502 | `0fcc606b28d0f5949e682ad9400187df92d5de2576bec8c22e7c34ceb8bce23b` |
| `getvar-non-ascii-asterisk-22.12.0.raw` | 503 | `5804b42cecbe57338ae4a98cbd6f2fa4ee4979d99fae8172f6e7e74575ae9406` |
| `getvar-non-ascii-asterisk-23.6.0.raw` | 502 | `8958ba66d23f2df5a9523af6e98d0c5067a87ebae5397420db5f8e29d1d568cf` |
| `getvar-non-ascii-asterisk-24.0.0.raw` | 502 | `951dcdcd3755e55bba1ac23e5dd4b7c43a9081d5f0b5440a9ddd376d8a9702f1` |
| `getvar-cut-two-byte-character-asterisk-22.12.0.raw` | 1540 | `90145769e460e6fa5169e5be62a7b23124cc3bd482a41ba2b4d350da7cc9f0d3` |
| `getvar-cut-two-byte-character-asterisk-23.6.0.raw` | 1539 | `e4814d5f7b87fec895072112a898e86693f21c01611916b449b4518450b0e237` |
| `getvar-cut-two-byte-character-asterisk-24.0.0.raw` | 1539 | `56e0846da8253eb38d249d50a326146cf9928f0ec1e719d232273f909c3f8783` |
| `getvar-cut-three-byte-character-after-two-bytes-asterisk-22.12.0.raw` | 1540 | `dd7d1a0b9864985ce36b41af72380d8b048430b658d45f21246bd0c00a518ad2` |
| `getvar-cut-three-byte-character-after-two-bytes-asterisk-23.6.0.raw` | 1539 | `dea20c7362377fc33ba94a11e754eb90d9630ffc6de0041dc71d032a6283669f` |
| `getvar-cut-three-byte-character-after-two-bytes-asterisk-24.0.0.raw` | 1539 | `1f7ea68def2aabae5fdee6cd27b988b86dc0ce243bb33ebf34d6101ce46a62f5` |
| `getvar-cut-three-byte-character-after-one-byte-asterisk-22.12.0.raw` | 1540 | `8bff262af0c4b8d43093001ae8a534c892a7fb8e12703ecd815fb9e0853c248a` |
| `getvar-cut-three-byte-character-after-one-byte-asterisk-23.6.0.raw` | 1539 | `970508790fc8a7eb124ea1279aa6ed057363406e6492a19b05e28076d0f61091` |
| `getvar-cut-three-byte-character-after-one-byte-asterisk-24.0.0.raw` | 1539 | `fa585c0f906f3a6fafe8658bbc652b0d28b6963c634337510baaad470c4c8488` |

## Usage errors

Asterisk answers a command whose syntax it rejects with a usage-error block rather than one line: a line starting
`520-`, the command's usage text, and `520 End of proper usage.`. The `usage-*` files are from two capture runs
(2026-12-09, same base digests), ten sessions per version, whose server sent its commands about 300 ms apart. Each
file holds the request header of the session with the lowest id, the block, and the reply to the command the server
sent next, byte for byte; the other replies of that session are left out. In all ten sessions on every version the
block was the same bytes and no `HANGUP` notice arrived. In the run of the first two cases the server sent
`GET VARIABLE MARK` after every command, and it was answered `200 result=1 (alive)` after the block in every
session; in the run of the third the commands came in a shuffled order, so the command after the block differs
between sessions. The bytes after the request header are the same on the three versions.
`AgiChannelUsageErrorTests` and `AgiChannelExecReplyTests` replay them.

| Case | Command sent | Reply | Then |
|---|---|---|---|
| `exec-without-application` | `EXEC` with no application | a five-line block: `520-Invalid command syntax.  Proper usage follows:`, three lines of usage text, `520 End of proper usage.` | `200 result=1 (alive)` (the reply to `GET VARIABLE MARK`) |
| `set-variable-unquoted-space` | `SET VARIABLE` of a name and an unquoted value holding a space (`a b`) | a three-line block: `520-Invalid command syntax.  Proper usage follows:`, `Sets a variable to the current channel.`, `520 End of proper usage.` | `200 result=1 (alive)` (the reply to `GET VARIABLE MARK`) |
| `get-variable-name-with-space` | `GET VARIABLE` of an unquoted name holding a space (`V SPACE`) | a four-line block whose third line is `Example return code: 200 result=1 (testvariable)` | `200 result=1 (  a b  )` (the reply to `GET VARIABLE V_SP`, a variable set to `  a b  `) |

A line inside the block can read like a reply (`200 result=1 (testvariable)` above); only the first line that starts
with `520 ` ends it. What these captures do not show: a `HANGUP` notice inside a block, a usage error that is one
`520 ` line with no block, and a reply other than `520` sent as a block.

| File | Bytes | sha256 |
|---|---|---|
| `usage-exec-without-application-asterisk-22.12.0.raw` | 1016 | `44278f7163b0389bb9c4f428e5b5149a869930da728206ee77e750f41af3a421` |
| `usage-exec-without-application-asterisk-23.6.0.raw` | 1015 | `13299529b9eb418eabba4d0f2d5fe37bc94ecc81348567ffcbb5f40e68a0e694` |
| `usage-exec-without-application-asterisk-24.0.0.raw` | 1015 | `b618edc8fade851df2600e312d54b9ddc3b2b40d3a123c1ac6a43b4471288d16` |
| `usage-set-variable-unquoted-space-asterisk-22.12.0.raw` | 617 | `cc010b9cd73b713c3af14973769db82301c3857bf4148178d6753806d4ff6b4a` |
| `usage-set-variable-unquoted-space-asterisk-23.6.0.raw` | 616 | `bb15843fa2b4d025f49ba49d527bb40694025d0e6a5aac9f51357fb3ae49152a` |
| `usage-set-variable-unquoted-space-asterisk-24.0.0.raw` | 616 | `71e0c43996ca7d56d0d0f492f7318d9f611a7c77822687963157a6dc236b3fa4` |
| `usage-get-variable-name-with-space-asterisk-22.12.0.raw` | 832 | `5a9117dd16120ff60d75de3996360d90235b3207e30ee15021220151fb6e6171` |
| `usage-get-variable-name-with-space-asterisk-23.6.0.raw` | 831 | `9d0a50aa2901860ca35cad7263edc2f0109898638bdbc5e37cded7fbbe9efd86` |
| `usage-get-variable-name-with-space-asterisk-24.0.0.raw` | 831 | `487d37b56928638822b4fcf6ba10c0a3bc93cfa4839a5e3116433f803919f83a` |

## `GOSUB` replies

Asterisk answers a `GOSUB` that runs its subroutine with two lines: `100 result=0 Trying...` as the subroutine starts,
and `200 result=0 Gosub complete` once it returns. The `gosub-subroutine-returns-*` files are from a capture run (2026-12-09, same base
digests) whose server sent `GOSUB` to a three-line subroutine that sets three variables from its arguments and
returns, and `GET VARIABLE MARK` at once after the first line of the reply; ten sessions per version, three
`GOSUB` forms per session (the argument quoted two ways and unquoted). Each file holds the request header of the
session with the lowest id and every line Asterisk sent after the unquoted `GOSUB`, up to the reply to
`GET VARIABLE MARK`, byte for byte. All 90 `GOSUB`s (three per session, 30 sessions) got the same three lines on
every version; the `200` line always arrived after the server's next command (0.009 to 0.278 ms after it), never
before. In every session the subroutine ran: the variable it sets to its argument count read `2` afterwards.
`AgiChannelGosubReplyTests` replays these and the files of the second run below.

A second capture run (2026-12-10, same base digests) sent `GOSUB` to a label that does not exist (three ways: a label
name, a priority and a context that do not exist) and to a subroutine that hangs the channel up (`Hangup()`), each on a
connection with nothing pending, read every line up to the final one and 1 s of silence after it, then sent
`GET VARIABLE MARK`; ten sessions per version for each. The `gosub-label-not-found-*` files hold the request header
of the session with the lowest id, the reply to the `GOSUB` to a label name that does not exist and the reply to the
next command; the `gosub-subroutine-hangs-up-*` files the same for the subroutine that hangs up.

| Case | Command sent | Reply | Then |
|---|---|---|---|
| `subroutine-returns` | `GOSUB` of a context, `s`, priority `1` and an unquoted argument `x\y,z` | `100 result=0 Trying...`, then `200 result=0 Gosub complete` | `200 result=1 (alive)` (the reply to `GET VARIABLE MARK`) |
| `label-not-found` | `GOSUB` of a context, `s` and a label that does not exist | `200 result=-1 Gosub label not found` (no `100` line) | `200 result=1 (alive)` |
| `subroutine-hangs-up` | `GOSUB` of a context whose `s` runs `Hangup()`, priority `1` | `100 result=0 Trying...`, then `200 result=0 Gosub complete (abnormal exit)` | `HANGUP`, then `200 result=1 (alive)` |

The three label cases got the same single line in 30 of 30 sessions each, and nothing in the second after it. In all 30
`subroutine-hangs-up` sessions the `HANGUP` notice came after the `200` line (0.0 to 0.1 ms after it), never between
the `100` and the `200`; the `100` line came in a read of its own, and the `200` line and the notice came in the same
read of the connection in 14 of the 30 sessions (6, 5 and 3 on 22.12.0, 23.6.0 and 24.0.0) and in two reads in the
other 16. A file holds only the bytes, so the tests replay both: the reply is the `200` line and the notice stays on the
connection for the next read, which records it (`HangupNoticeReceived`) and returns the next command's reply.

In Asterisk's source (`apps/app_stack.c`, the same at the three versions) `GOSUB` is the only AGI command that sends a
`100` line; one that fails to start answers a single `200` line, and one whose arguments break the syntax gets a
usage-error block (the first run: 30 of 30). What these captures do not show: a stream that ends between the two lines
of a reply.

| File | Bytes | sha256 |
|---|---|---|
| `gosub-subroutine-returns-asterisk-22.12.0.raw` | 552 | `5ea5f1195e1a80ad632eb2f7d97fc78bac9b152a98cfe80e8a816994a38a17a6` |
| `gosub-subroutine-returns-asterisk-23.6.0.raw` | 551 | `1c2a627e2770ee8b80e9b2223a803b599d483f7259d16d04f60f19b417a1bf88` |
| `gosub-subroutine-returns-asterisk-24.0.0.raw` | 551 | `0175f3518d9f252fc4f8f00fc478111feca58674cd23d98e3e09527db18c6155` |
| `gosub-label-not-found-asterisk-22.12.0.raw` | 536 | `2d58d2df0f064c153b8bd405cb2e37cf1a80cff91b08c19f95e40b15b4cf0881` |
| `gosub-label-not-found-asterisk-23.6.0.raw` | 535 | `8682095f7fe4730776d5bcc70b8caa51681bc87a4ed35b02c6dc778c50d8f1cd` |
| `gosub-label-not-found-asterisk-24.0.0.raw` | 535 | `38978209e324ff127f15309bd7c38a8dfdc50ffd633a39ddf6bc91a532a0df2e` |
| `gosub-subroutine-hangs-up-asterisk-22.12.0.raw` | 574 | `860ebfb277c8c8fc13d90e56d3f14708662a313588184ce09089df923b50eacf` |
| `gosub-subroutine-hangs-up-asterisk-23.6.0.raw` | 573 | `65a170e4c290908adb0814528ad032e946e6d59cbd7dd69233dce840b1a97532` |
| `gosub-subroutine-hangs-up-asterisk-24.0.0.raw` | 573 | `22d9cc12d0965c099d818f8afb3929071b24dbcda067b2ec750bd9cb5af8340e` |

## Playback with no key pressed

The `*-no-digit` files are from a capture run (2026-12-10, same base digests) whose server sent each command on an
empty connection and read all its lines, ten sessions per version, and played an 800-byte u-law file to its end with
no key pressed. Every command got the same reply in all ten sessions on every version. Each file holds the request
header of the session with the lowest id and, after it, the one reply line Asterisk sent to that command, byte for byte;
the other replies of that session are left out, so files whose reply is the same line are byte-identical.
`AgiChannelPlaybackDigitTests` replays them.

| Case | Command sent | Reply |
|---|---|---|
| `stream-file-no-digit` | `STREAM FILE` of the file, no escape digits | `200 result=0 endpos=800` |
| `get-option-no-digit` | `GET OPTION` of the file, no escape digits, a 300 ms timeout | `200 result=0 endpos=800` |
| `control-stream-file-no-digit` | `CONTROL STREAM FILE` of the file, no escape digits | `200 result=0 endpos=-1` |

`result=0` means no key was pressed. In the same run Asterisk's own usage text for `STREAM FILE`, sent in a usage-error
block, reads: "Returns 0 if playback completes without a digit being pressed, or the ASCII numerical value of the
digit if one was pressed, or -1 on error or if the channel was disconnected." What these captures do not show: a reply
to a key pressed while the file plays (the integration test `FastAgiIntegrationTests` reads one from a real Asterisk:
`200 result=49 endpos=…` for the key `1`), and a reply of `-1`.

| File | Bytes | sha256 |
|---|---|---|
| `stream-file-no-digit-asterisk-22.12.0.raw` | 503 | `85cbb323b36d43daea618b630f922c38ae4731e697469cfc687bffe999b0c9f7` |
| `get-option-no-digit-asterisk-22.12.0.raw` | 503 | `85cbb323b36d43daea618b630f922c38ae4731e697469cfc687bffe999b0c9f7` |
| `control-stream-file-no-digit-asterisk-22.12.0.raw` | 502 | `63d89aba2c835e30499b4fec131f2152f6970909735f2993b6d76cd907e78bd2` |
| `stream-file-no-digit-asterisk-23.6.0.raw` | 502 | `2a6f3a5ed89eb679b864fa5ed2b854cc1a128f0e0bca356e346b01140cbc2d40` |
| `get-option-no-digit-asterisk-23.6.0.raw` | 502 | `2a6f3a5ed89eb679b864fa5ed2b854cc1a128f0e0bca356e346b01140cbc2d40` |
| `control-stream-file-no-digit-asterisk-23.6.0.raw` | 501 | `b4d82a18977c5f6b4c3570c564831eaaba75d2c6dfe26576a049bf8f0789723e` |
| `stream-file-no-digit-asterisk-24.0.0.raw` | 502 | `074f7649de3b6f721f102b4abc3e2a6a383a3c77932d34f4f74cd243a7cd7a66` |
| `get-option-no-digit-asterisk-24.0.0.raw` | 502 | `074f7649de3b6f721f102b4abc3e2a6a383a3c77932d34f4f74cd243a7cd7a66` |
| `control-stream-file-no-digit-asterisk-24.0.0.raw` | 501 | `866533ce21e18f3eb0602538a678021bb3a842b79af84bc39bbf5f1b7c98e760` |

## `GET FULL VARIABLE` replies

`GET FULL VARIABLE` has Asterisk expand its argument as dialplan text, on the script's own channel or on the channel a
second argument names, and send the result back. The `fullvar-*` files are from two capture runs. The `zero`,
`function-channel-state` and `literal` cases are from the run of the `getvar-*` files above (2026-12-08), and their
request headers are those files' headers, so `fullvar-zero` and `fullvar-function-channel-state` are byte-identical to
`getvar-zero` and `getvar-function-channel-state`. The other cases are from a run of 2026-12-19 (same base digests),
whose server sent each command on an empty connection, about 300 ms after a `VERBOSE` marker, and
`GET VARIABLE CELLMARK` after every command, ten sessions per version. Every command got the same reply in all ten sessions on every version,
and every `GET VARIABLE CELLMARK` got `200 result=1 (alive)`. Each file holds the request header of the session with
the lowest id and, after it, the one reply line Asterisk sent to that command, byte for byte; the other replies of that
session are left out. `AgiChannelGetFullVariableTests` replays them.

| Case | `GET FULL VARIABLE` of | Reply |
|---|---|---|
| `unset` | `${V_UNSET}`, a variable never set | `200 result=1 ()` |
| `empty` | `${V_EMPTY}`, a variable set to nothing | `200 result=1 ()` |
| `zero` | `${V_ZERO}`, a variable set to `0` | `200 result=1 (0)` |
| `closing-parenthesis` | `${V_RPAREN}`, a variable set to `a)b` | `200 result=1 (a)b)` |
| `function-channel-state` | `${CHANNEL(state)}` | `200 result=1 (Up)` |
| `literal` | `V_ZERO`, without `${}` | `200 result=1 (V_ZERO)` |
| `space` | `"${V_A} ${V_B}"`, two variables set to `x` and `y` | `200 result=1 (x y)` |
| `comma` | `"${IF($[1=1]?a,b:c)}"` | `200 result=1 (a,b)` |
| `16384-bytes` | four copies of a 4096-byte variable, `0123456789abcdef` repeated | `200 result=1 (` the 16384 bytes `)` |
| `65536-bytes` | sixteen copies of the same variable | `200 result=1 (` the 65536 bytes `)` |
| `other-channel-by-name` | `"${CELLMARK}"` and the name of the call's other channel, where `CELLMARK` was set to `peer` (on the script's channel it was `alive`) | `200 result=1 (peer)` |
| `other-channel-by-uniqueid` | `"${CELLMARK}"` and the uniqueid of that other channel, set when the call was originated | `200 result=1 (peer)` |
| `missing-channel` | `${CELLMARK}` and `PJSIP/nosuchcell-00000000`, a channel that does not exist | `200 result=0` |

A variable never set and a variable set to nothing get the same reply: this read cannot tell them apart, where
`GET VARIABLE` can (`200 result=0` and `200 result=1 ()`). `200 result=0` came only for the channel that does not
exist. The values of 16384 and 65536 bytes arrived whole, on one line; the parentheses of a value are neither escaped
nor balanced, as for `GET VARIABLE`. In the same run a value holding a line feed was not read (see "Values holding a
line break": `GET FULL VARIABLE` got the same reply lines as `GET VARIABLE`). What these captures do not show: a value
longer than 65536 bytes, a reply other than `200`, and a channel named by a uniqueid Asterisk generated itself.

| File | Bytes | sha256 |
|---|---|---|
| `fullvar-unset-asterisk-22.12.0.raw` | 496 | `7774de29e30cbec970148721e05e84a3131cc61c976c6b1909c7973ea06cb34a` |
| `fullvar-unset-asterisk-23.6.0.raw` | 495 | `45bf0693dece397ec460eb7ea16e8f0c22aaba6d43b2622ab17ccf367afc3010` |
| `fullvar-unset-asterisk-24.0.0.raw` | 495 | `1c2d9c3a6ce639fdd5f0b1871001885a1ffadb3222e9f47e221b9c77063b530b` |
| `fullvar-empty-asterisk-22.12.0.raw` | 496 | `7774de29e30cbec970148721e05e84a3131cc61c976c6b1909c7973ea06cb34a` |
| `fullvar-empty-asterisk-23.6.0.raw` | 495 | `45bf0693dece397ec460eb7ea16e8f0c22aaba6d43b2622ab17ccf367afc3010` |
| `fullvar-empty-asterisk-24.0.0.raw` | 495 | `1c2d9c3a6ce639fdd5f0b1871001885a1ffadb3222e9f47e221b9c77063b530b` |
| `fullvar-zero-asterisk-22.12.0.raw` | 496 | `9190db78b5464e3a08345fe509571da5b04a48c6ca7e5ea3a34bac66b385830c` |
| `fullvar-zero-asterisk-23.6.0.raw` | 495 | `c780b69e5c7d140a2957cbefc803a4f463f83ad332a0c80078d6cee78c512e41` |
| `fullvar-zero-asterisk-24.0.0.raw` | 495 | `42410b932519161ff59955c272f3932ee044cfc423299c1068eff914951cb214` |
| `fullvar-closing-parenthesis-asterisk-22.12.0.raw` | 499 | `d224c74062bc02c1f8fb00372a9ede60929b241def5138a2cafd51c4a08731e6` |
| `fullvar-closing-parenthesis-asterisk-23.6.0.raw` | 498 | `e84bcb022634b723ab83eaec6ab7394e090726f3c1fc644d934c54387112b4d4` |
| `fullvar-closing-parenthesis-asterisk-24.0.0.raw` | 498 | `b586c2718db3d70834492568cce54d13ac70c8237fa37b2740bf8c395734dfa5` |
| `fullvar-function-channel-state-asterisk-22.12.0.raw` | 497 | `66b223b7069f7d716742bf7ac8afe048585e6bbd86f6b6fd93d5006de42702f1` |
| `fullvar-function-channel-state-asterisk-23.6.0.raw` | 496 | `2b16f7a9c51c28b13c403e55aa50822abc936ad2c616961e52e820b1be172c05` |
| `fullvar-function-channel-state-asterisk-24.0.0.raw` | 496 | `861de40748ee0d11b0071789b9ee882306cde96575ed9f7967d8c256773cb1ad` |
| `fullvar-literal-asterisk-22.12.0.raw` | 501 | `c00ee0c07e9c16c320bd40cd3289ccc0fe04cab6a90ca5160e322e7131553095` |
| `fullvar-literal-asterisk-23.6.0.raw` | 500 | `90be77974e7d933fb8a59c81b9f2eb83df92976c2f956b869bc94348c2eeeaa8` |
| `fullvar-literal-asterisk-24.0.0.raw` | 500 | `61a319fe0ab7be41ab6a033aabef6fdae147616237b946ff76cfada5442efb25` |
| `fullvar-space-asterisk-22.12.0.raw` | 499 | `15511ad44f29dc3efc345b08de69fb32d4c694666076fd8f948d56533732e6e1` |
| `fullvar-space-asterisk-23.6.0.raw` | 498 | `17a7df42d65f0b402e09b769fe0826638ad1868042e1ecd1a6355d9588b6976d` |
| `fullvar-space-asterisk-24.0.0.raw` | 498 | `0f26de297e80fedd3e5e51da3dfa2a51e073c8e88cc99884e3b08365566bf01f` |
| `fullvar-comma-asterisk-22.12.0.raw` | 499 | `be11c7fd3be3806584e12a6ef7ee803c49d924e292361c3410dfc9a88a9c283b` |
| `fullvar-comma-asterisk-23.6.0.raw` | 498 | `1cb59bf1d0009f3bbdae39a62ebd21087f288dcc07a3d7989b6199da76c0ffaa` |
| `fullvar-comma-asterisk-24.0.0.raw` | 498 | `5accd687b31947f15f09374e437ca8403cb523340b66ed59eb1c3b3f578b2fa5` |
| `fullvar-16384-bytes-asterisk-22.12.0.raw` | 16880 | `ab984081ea888a054b7c3134cb5b8e5cd4b78acc720360e04c2b4e4f32527703` |
| `fullvar-16384-bytes-asterisk-23.6.0.raw` | 16879 | `7555f40630293ffa39b53fdfca29a042db3ce672fa12938f2f5a84018a8b9606` |
| `fullvar-16384-bytes-asterisk-24.0.0.raw` | 16879 | `425b8ef8064f45b22e4ca1568aafe484e1be7000f3beed71aba2a55bb22df7ad` |
| `fullvar-65536-bytes-asterisk-22.12.0.raw` | 66032 | `fd2f7a2aa03c96d2d1486d949dc846333b9d718856ea129781f6a52c78f7083f` |
| `fullvar-65536-bytes-asterisk-23.6.0.raw` | 66031 | `b7cfdadba3fce6cd8dabf0b7a1928b9b86e41620fbe443371af77921c8d4143e` |
| `fullvar-65536-bytes-asterisk-24.0.0.raw` | 66031 | `561aacca554b9c9417d5160c25801e93a245b736a6aed7c15b551f42ecb0e3f8` |
| `fullvar-other-channel-by-name-asterisk-22.12.0.raw` | 500 | `14aa252f8a933b9c6951ffc419e10f299009b1e8296ce3be313f1748710bb45d` |
| `fullvar-other-channel-by-name-asterisk-23.6.0.raw` | 499 | `0eaf738202a2638bb95be90c4522f4c8019ae3f6306bdce9ff4f5bff8dfe5938` |
| `fullvar-other-channel-by-name-asterisk-24.0.0.raw` | 499 | `6678d0a8aa4dcf52a99ad418f24cf1c7176037dbb51995b60cfa61f4badaf176` |
| `fullvar-other-channel-by-uniqueid-asterisk-22.12.0.raw` | 500 | `14aa252f8a933b9c6951ffc419e10f299009b1e8296ce3be313f1748710bb45d` |
| `fullvar-other-channel-by-uniqueid-asterisk-23.6.0.raw` | 499 | `0eaf738202a2638bb95be90c4522f4c8019ae3f6306bdce9ff4f5bff8dfe5938` |
| `fullvar-other-channel-by-uniqueid-asterisk-24.0.0.raw` | 499 | `6678d0a8aa4dcf52a99ad418f24cf1c7176037dbb51995b60cfa61f4badaf176` |
| `fullvar-missing-channel-asterisk-22.12.0.raw` | 493 | `5a2737a2ac09e1c337188c66e3d8166c7d36bcbb2249f57e040871042c646ce3` |
| `fullvar-missing-channel-asterisk-23.6.0.raw` | 492 | `966b1d947213b5c22a4a8a69ba543a0888b452a02e24a13c35dabac37cb6f31b` |
| `fullvar-missing-channel-asterisk-24.0.0.raw` | 492 | `17285b64b52d9b9e97db1f80be6ae391a1846636a2acec50cf239db0f04a8b62` |

## Reading a 1023-byte value again

`GET VARIABLE` sends back at most the first 1023 bytes of a value (see "Spaces, UTF-8 text and the 1023-byte cut"), so a
reply of exactly 1023 bytes may be a longer value cut. The `getvar-reread-*` files are from the 2026-12-19 run above,
whose server read a variable with `GET VARIABLE`, then, about 800 ms later, with `GET FULL VARIABLE "${name}"`, ten
sessions per version. Every session on every version got the same bytes. Each file holds the request header of the
session with the lowest id, the reply to the `GET VARIABLE`, the reply to the `GET FULL VARIABLE` and the reply to the
`GET VARIABLE CELLMARK` sent after it, `200 result=1 (alive)`, byte for byte; the marker and follow-up replies between
the two reads are left out. `AgiChannelGetVariableRereadTests` replays them; the SDK now follows each read with a
fence (see "Value reads with an echo fence"), whose echo the replay writes after each read's reply.

| Case | Variable set to | Reply to `GET VARIABLE` | Reply to `GET FULL VARIABLE` |
|---|---|---|---|
| `2000-bytes` | 2000 bytes of `0123456789abcdef` repeated | the first 1023 bytes | the 2000 bytes |
| `1023-bytes` | 1023 bytes of the same run | the 1023 bytes | the same 1023 bytes, byte for byte |

What these captures do not show: the second read of a value whose 1023-byte cut falls inside a UTF-8 character, and a
second read of a function (the SDK never sends one: reading a function runs it again).

| File | Bytes | sha256 |
|---|---|---|
| `getvar-reread-2000-bytes-asterisk-22.12.0.raw` | 3556 | `c240a7cec458557db31d96b256d6583fbc2501d880c1f5d964b4308700e2c0fb` |
| `getvar-reread-2000-bytes-asterisk-23.6.0.raw` | 3555 | `38d20eed279ea09b0f19d1ce0093827ab0ec72ce896a5bb1ca256908365d8ebc` |
| `getvar-reread-2000-bytes-asterisk-24.0.0.raw` | 3555 | `cad5d0e3a9661285406e4523220fffb1e67498b93386145ae9b43a636c70d0b2` |
| `getvar-reread-1023-bytes-asterisk-22.12.0.raw` | 2579 | `359219138fec3e90e164e3e5fd05f0c099566b6c937d26f8ac873f8078a47968` |
| `getvar-reread-1023-bytes-asterisk-23.6.0.raw` | 2578 | `e195d9eedc618bde5fb3f8ae084349eb4980c87af1d8c322e68562b6cdc7037a` |
| `getvar-reread-1023-bytes-asterisk-24.0.0.raw` | 2578 | `729902e08db2ca0226cd897975ce7824b1cde13d0f630e53f883412f18b19f1a` |

## Counting a long value's line feeds first

Kept as evidence of how Asterisk answers these commands. The SDK no longer sends the count: every value read is now
fenced (see "Value reads with an echo fence"), so a second read of a value holding a line feed comes back whole, and no
test replays these files.

A value longer than 1023 bytes that holds a line feed after its first 1023 bytes is cut by `GET VARIABLE` before the
line feed, so the reply closes on its line, but `GET FULL VARIABLE "${name}"` sends it whole and splits it at the line
feed: an 1100-byte value with its line feed at byte 1096 arrived as `200 result=1 (` and 1095 bytes, then `tail)`, in
every session on every version, with `func_uri` loaded or not. So before a second read the SDK asks how many
line-feed-separated fields the whole value has, marked with a leading `=`, with
`GET FULL VARIABLE "${URIDECODE(%3D)}${FIELDQTY(name,${URIDECODE(%0A)})}"`, and reads again only on the exact reply
`200 result=1 (=1)`.

The marker is there for a server without `func_uri`. There `URIDECODE` is not registered and expands to nothing, so
`FIELDQTY` gets an empty delimiter and counts one field for any value that is not empty, a line feed in it or not: the
count without the marker read `200 result=1 (1)` for every such value. The `=` comes from the same module as the line
feed, so it is missing exactly when the line feed is, and that reply is not the marked one field.

The `getvar-probe-*` and `getvar-lf-past-*-count*` files are from a capture run of 2026-12-19 (same base digests as
the runs above), ten sessions per version of each of three calls: one with every module loaded, one with
`func_strings` unloaded, and one in a container whose `modules.conf` adds `noload = func_uri.so` (Asterisk's
`module show like func_uri` read `0 modules loaded` at the start, before every count and at the end of each such take).
The values were built byte for byte as in the earlier run, checked by length and SHA-1 in every session. The server sent
each command about 100 ms after a `VERBOSE` marker and `GET VARIABLE CELLMARK` 300 ms after it. Every command got the
same reply in all ten sessions on every version, and every `GET VARIABLE CELLMARK` got `200 result=1 (alive)`. Each
file holds the request header of the call's session with the lowest id and, after it, the reply lines named below, byte
for byte, as Asterisk's own `AGI Tx` log also shows them; the markers and the other commands of that session are left
out. `AgiChannelGetVariableRereadTests` replays them, joining a `getvar-probe-*` reply after the first reply of a
`getvar-reread-*` file, and the `*-count*` files after the first reply of a `getvar-lf-past-*-cut` file.

| Case | Variable | Lines after the header |
|---|---|---|
| `probe-one-field` | `V_2K`, 2000 bytes, no line feed | the count, `200 result=1 (=1)` (the counts of `V_1023` and of two more values with no line feed got the same bytes) |
| `probe-two-fields` | `V_LFPAST`, 1100 bytes, a line feed at byte 1096 | `200 result=1 (=2)` |
| `probe-65000-bytes` | 65000 bytes, a line feed at byte 64995 | `200 result=1 (=2)` |
| `probe-four-fields` | 1059 bytes, three line feeds past byte 1050 | `200 result=1 (=4)` |
| `probe-empty` | set to nothing | `200 result=1 (=0)` |
| `probe-unset` | never set | `200 result=1 (=0)` |
| `probe-without-func-strings` | `V_LFPAST`, `func_strings` unloaded | `200 result=1 (=)` (`V_2K` got the same) |
| `probe-without-func-uri` | `V_LFPAST`, `func_uri` not loaded | `200 result=1 (1)` (every value that is not empty got the same, line feed or not) |
| `probe-without-func-uri-empty` | set to nothing, `func_uri` not loaded | `200 result=1 (0)` (never set got the same) |
| `lf-past-count` | `V_LFPAST` | the count `200 result=1 (=2)` and the `200 result=1 (alive)` sent after it |
| `lf-past-parenthesis-count` | `V_LFPAST_RP`, the same with `)` before its line feed | its count `200 result=1 (=2)` and the `alive` after it |
| `lf-past-count-without-func-uri` | `V_LFPAST`, `func_uri` not loaded | the count `200 result=1 (1)` and the `alive` after it |
| `lf-past-parenthesis-count-without-func-uri` | `V_LFPAST_RP`, `func_uri` not loaded | its count `200 result=1 (1)` and the `alive` after it |

The files below are from the earlier capture run of 2026-12-19 (every module loaded, or `func_strings` unloaded), which
counted without the marker. `lf-past-cut` and `lf-past-parenthesis-cut` hold the reply to `GET VARIABLE V_LFPAST` (its
first 1023 bytes, on one line; `V_LFPAST_RP` shares its first 1040 bytes), then that run's unmarked count `200 result=1 (2)`
and the `alive` after it; the tests replay only their first reply. `probe-get-variable-form-without-func-strings` is that
Asterisk's `200 result=0` to the count sent as `GET VARIABLE "FIELDQTY(V_LFPAST,\\n)"` with `func_strings` unloaded.

The count's line feed is spelled `${URIDECODE(%0A)}`, and its marker `${URIDECODE(%3D)}`, because AGI's argument parser
removes one backslash before the function sees it: the count sent with one backslash on the wire counted the letter
`n`, and with four (two reaching the function) counted backslashes. What these captures do not show: a server built
without `func_uri` (here it was not loaded; by Asterisk's source an unregistered function expands to nothing either way),
and a variable changed between the count and the second read.

| File | Bytes | sha256 |
|---|---|---|
| `getvar-probe-65000-bytes-asterisk-22.12.0.raw` | 498 | `cdd5ff7cf070fd0f6acb29e0f0c7011e0461963bac7c582d6655bde0de5061f4` |
| `getvar-probe-65000-bytes-asterisk-23.6.0.raw` | 497 | `2bd27e3df07e8d54b0d64c6ef00b4bd23a028bc9c941a3397824216722571571` |
| `getvar-probe-65000-bytes-asterisk-24.0.0.raw` | 497 | `b4c3b313ccd20b0a4952179207ffdb28e65324c4c1851e6a7f1f9a33163bd622` |
| `getvar-probe-empty-asterisk-22.12.0.raw` | 498 | `7e9806d24a3e5987166feb79603d964022e5d9ef0a66384ed65835952925478d` |
| `getvar-probe-empty-asterisk-23.6.0.raw` | 497 | `a0967b8f59480e04eae9169c8404f5206a511d2648d48340c712235836e9ef90` |
| `getvar-probe-empty-asterisk-24.0.0.raw` | 497 | `7d003c51f5bcca2b9febc9b8d6935aa08c3b2953b22a9e9174c0859da445a523` |
| `getvar-probe-four-fields-asterisk-22.12.0.raw` | 498 | `a3afd1b26124e2104b92b5e0967a2b1fa7ab46f1d876fc114f221cc853cb5720` |
| `getvar-probe-four-fields-asterisk-23.6.0.raw` | 497 | `405d2a8d664749ba25edd30583a2943ad5933380940522c42be7e0a037c68670` |
| `getvar-probe-four-fields-asterisk-24.0.0.raw` | 497 | `405aac30edbe6769171297f3a38fce19e30fd95830de04ea91fa178d798cddd3` |
| `getvar-probe-one-field-asterisk-22.12.0.raw` | 498 | `74d75bdd15cc25cb2b1c84739b46975ba90b71e7e169cc5c0bf050931951a67d` |
| `getvar-probe-one-field-asterisk-23.6.0.raw` | 497 | `402fefc1a52766c2b47559d0ccda3e682542659aba5a5734d009e93843562030` |
| `getvar-probe-one-field-asterisk-24.0.0.raw` | 497 | `5cb39824545d46309c908a744616c29c08ed88de603014fce4060d667eb17533` |
| `getvar-probe-two-fields-asterisk-22.12.0.raw` | 498 | `cdd5ff7cf070fd0f6acb29e0f0c7011e0461963bac7c582d6655bde0de5061f4` |
| `getvar-probe-two-fields-asterisk-23.6.0.raw` | 497 | `2bd27e3df07e8d54b0d64c6ef00b4bd23a028bc9c941a3397824216722571571` |
| `getvar-probe-two-fields-asterisk-24.0.0.raw` | 497 | `b4c3b313ccd20b0a4952179207ffdb28e65324c4c1851e6a7f1f9a33163bd622` |
| `getvar-probe-unset-asterisk-22.12.0.raw` | 498 | `7e9806d24a3e5987166feb79603d964022e5d9ef0a66384ed65835952925478d` |
| `getvar-probe-unset-asterisk-23.6.0.raw` | 497 | `a0967b8f59480e04eae9169c8404f5206a511d2648d48340c712235836e9ef90` |
| `getvar-probe-unset-asterisk-24.0.0.raw` | 497 | `7d003c51f5bcca2b9febc9b8d6935aa08c3b2953b22a9e9174c0859da445a523` |
| `getvar-probe-without-func-strings-asterisk-22.12.0.raw` | 497 | `2658bc3ea3fece6a67205ef42f9525890daaeadf91effa6ac76d5194966bf007` |
| `getvar-probe-without-func-strings-asterisk-23.6.0.raw` | 496 | `7033f680d20e15efc2133f1e3cddfe32c729a6fdf6ae4653178f2c1b284c813c` |
| `getvar-probe-without-func-strings-asterisk-24.0.0.raw` | 496 | `39e1ba1f520ec403efd2f3db54f6b82ec207cc5244f140ee4805a32c3ae89bcb` |
| `getvar-probe-without-func-uri-asterisk-22.12.0.raw` | 497 | `a6506bb57dc010e3fa818dced2d19fb8c88a01050b9d441a1f4ab428ab918602` |
| `getvar-probe-without-func-uri-asterisk-23.6.0.raw` | 496 | `214077649c32e38c2ce8e1538f07a84eec95b131440fb42ffecbccf3e9b8116c` |
| `getvar-probe-without-func-uri-asterisk-24.0.0.raw` | 496 | `174997725c75adea85e238860e5ad5dfb50d0bc17570c3ae1f3cdb1500fbce0a` |
| `getvar-probe-without-func-uri-empty-asterisk-22.12.0.raw` | 497 | `d117c876cceef0a63bbd73809584416df2c25617d3a35eb81981c3e74d9a02e3` |
| `getvar-probe-without-func-uri-empty-asterisk-23.6.0.raw` | 496 | `de0943b71a432c8cb6075600e90e28e6c88c7c5f0c4d913f879b332e7c3d5b80` |
| `getvar-probe-without-func-uri-empty-asterisk-24.0.0.raw` | 496 | `357baa16beddaf95e9cc1619a49bba1ecc0987bdb3f5449ca58207a4d6418ead` |
| `getvar-lf-past-count-asterisk-22.12.0.raw` | 519 | `bc91b15e8819b0d135376241a44ef65b44df6429a821257dae3dc600baacc6c8` |
| `getvar-lf-past-count-asterisk-23.6.0.raw` | 518 | `1d2f4869b758defc93f1301e5326b342486052d85c14eba92ba33b851df7439d` |
| `getvar-lf-past-count-asterisk-24.0.0.raw` | 518 | `92a0039d3f6164215f4af07fbe0044f0dcb887d6ebdb97fea5b0b73491dc37da` |
| `getvar-lf-past-count-without-func-uri-asterisk-22.12.0.raw` | 518 | `186e7fdf9ba2217068b4ed241c5a1eaa5742eedd626de827f0bdae6caeca2565` |
| `getvar-lf-past-count-without-func-uri-asterisk-23.6.0.raw` | 517 | `54b9b3e0fcb3e1108ba14357b4772288de9c303a6b3700841d315a258dfc5d04` |
| `getvar-lf-past-count-without-func-uri-asterisk-24.0.0.raw` | 517 | `58ebbf3693271f8926b525e50d6d7c665b1fc175e42e0ff40d0250d1bc719cde` |
| `getvar-lf-past-parenthesis-count-asterisk-22.12.0.raw` | 519 | `bc91b15e8819b0d135376241a44ef65b44df6429a821257dae3dc600baacc6c8` |
| `getvar-lf-past-parenthesis-count-asterisk-23.6.0.raw` | 518 | `1d2f4869b758defc93f1301e5326b342486052d85c14eba92ba33b851df7439d` |
| `getvar-lf-past-parenthesis-count-asterisk-24.0.0.raw` | 518 | `92a0039d3f6164215f4af07fbe0044f0dcb887d6ebdb97fea5b0b73491dc37da` |
| `getvar-lf-past-parenthesis-count-without-func-uri-asterisk-22.12.0.raw` | 518 | `186e7fdf9ba2217068b4ed241c5a1eaa5742eedd626de827f0bdae6caeca2565` |
| `getvar-lf-past-parenthesis-count-without-func-uri-asterisk-23.6.0.raw` | 517 | `54b9b3e0fcb3e1108ba14357b4772288de9c303a6b3700841d315a258dfc5d04` |
| `getvar-lf-past-parenthesis-count-without-func-uri-asterisk-24.0.0.raw` | 517 | `58ebbf3693271f8926b525e50d6d7c665b1fc175e42e0ff40d0250d1bc719cde` |
| `getvar-probe-get-variable-form-without-func-strings-asterisk-22.12.0.raw` | 493 | `10046eeff4dc74e66fd23405fffb8ce34e9c983e59e518a1f5ab2fb1a4c4bb99` |
| `getvar-probe-get-variable-form-without-func-strings-asterisk-23.6.0.raw` | 492 | `511bbc7165cc840f3126823fff5508f40f75a7f906c7dd671c536921f07351f6` |
| `getvar-probe-get-variable-form-without-func-strings-asterisk-24.0.0.raw` | 492 | `5190a6740215969bb1124ada82ec812fd3cf88ce0df35c2dc2e058df329ca401` |
| `getvar-lf-past-cut-asterisk-22.12.0.raw` | 1557 | `da2e5a37981f4fc6743f2cc72eb10b01339219eed1155ecd969ae269e1a2b50d` |
| `getvar-lf-past-cut-asterisk-23.6.0.raw` | 1556 | `ba402ba5a276fe511b693e3b4b1a694ca44f894f3aabf627f29d203b4b13c1dd` |
| `getvar-lf-past-cut-asterisk-24.0.0.raw` | 1556 | `d45b77a254b54e26d2cb91e9c7dca123dc69e7331ce3c0367c43e25aaedf8ea1` |
| `getvar-lf-past-parenthesis-cut-asterisk-22.12.0.raw` | 1557 | `da2e5a37981f4fc6743f2cc72eb10b01339219eed1155ecd969ae269e1a2b50d` |
| `getvar-lf-past-parenthesis-cut-asterisk-23.6.0.raw` | 1556 | `ba402ba5a276fe511b693e3b4b1a694ca44f894f3aabf627f29d203b4b13c1dd` |
| `getvar-lf-past-parenthesis-cut-asterisk-24.0.0.raw` | 1556 | `d45b77a254b54e26d2cb91e9c7dca123dc69e7331ce3c0367c43e25aaedf8ea1` |

## Digits, recordings, database reads and text

The replies to `GET DATA`, `RECORD FILE`, `DATABASE GET` and `RECEIVE TEXT`, from a capture run of 2026-12-19 (same
base digests). The server sent each command on an empty connection, about 300 ms after a `VERBOSE` marker, and
`GET VARIABLE CELLMARK` after it; keys reached the call as DTMF while the command ran. Ten sessions per case and version.
Each file holds the request header of the session with the lowest id and the reply Asterisk sent to that one command,
byte for byte. For the two hang-up cases the call was hung up 500 ms into the command, and the file also holds the
`HANGUP` notice that came after the reply and the reply to the `GET VARIABLE CELLMARK` sent next, `200 result=1 (alive)`.
`AgiChannelReplyFieldsTests` replays them.

| Case | Command sent | What happened | Reply |
|---|---|---|---|
| `getdata-timeout-no-digits` | `GET DATA` of a tone, unquoted, timeout 300, maximum 1 | no key | `200 result= (timeout)` |
| `getdata-timeout-after-digits` | `GET DATA "<tone>" 3000 4` | `1`, `2`, then nothing | `200 result=12 (timeout)` |
| `getdata-max-digits` | the same | `1 2 3 4` | `200 result=1234` |
| `getdata-hash-after-digits` | the same | `1 2 #` | `200 result=12` |
| `getdata-hash-alone` | the same | `#` alone | `200 result=` |
| `getdata-max-digits-no-timeout` | `GET DATA "<tone>" 0 2` | `1 2 3` | `200 result=12` |
| `getdata-missing-file` | `GET DATA` of a file that does not exist, 300 1 | — | `200 result=-1` |
| `getdata-hangup` | `GET DATA "<tone>" 5000 4` | the call hung up | `200 result=-1`, then `HANGUP` |
| `recordfile-no-sound` | `RECORD FILE` in `ulaw`, unquoted, escape `#`, timeout 300 | silence | `200 result=0 (timeout) endpos=0` |
| `recordfile-sound-until-timeout` | `RECORD FILE "<file>" "ulaw" "#" 1000` | a tone played into the channel | `200 result=<0 or 1> (timeout) endpos=<8000 or 8160>` |
| `recordfile-dtmf` | the same, timeout 3000 | `#` at 500 ms | `200 result=35 (dtmf) endpos=0` |
| `recordfile-hangup` | the same, timeout 5000 | the call hung up | `200 result=-1 (hangup) endpos=0`, then `HANGUP` |
| `recordfile-no-format` | the same, in a format Asterisk does not have, timeout 300 | — | `200 result=-1 (writefile)` |
| `recordfile-silence` | the same, timeout 3000, `0 BEEP s=1` | silence after the beep | `200 result=<1990-1997> (timeout) endpos=8160` |
| `recordfile-key-during-beep` | the same, timeout 3000, `0 BEEP` | `#` during the beep | `200 result=35 (randomerror) endpos=0` |
| `dbget-missing-key` | `DATABASE GET "cellf" "nokey"` | the key does not exist | `200 result=0` |
| `dbget-empty` | `DATABASE GET "cellf" "e"` | set to nothing | `200 result=1 ()` |
| `dbget-zero` | `DATABASE GET "cellf" "z"` | set to `0` | `200 result=1 (0)` |
| `dbget-closing-parenthesis` | `DATABASE GET "cellf" "p"` | set to `a)b` | `200 result=1 (a)b)` |
| `dbget-4096-bytes` | `DATABASE GET "cellf" "l"` | set to 4096 bytes of `0123456789abcdef` repeated | `200 result=1 (` the 4096 bytes `)` |
| `receivetext-no-timeout` | `RECEIVE TEXT` | — | a three-line `520` usage block |
| `receivetext-nothing-sent` | `RECEIVE TEXT 1000` | nothing | `200 result=-1`, 1000 ms later |
| `receivetext-sip-message` | `RECEIVE TEXT 3000` | a SIP `MESSAGE` carrying `a)b` reached the channel and was answered `202` | `200 result=-1`, 3000 ms later |

Every case got the same reply in all ten sessions on every version, except the values the table marks as ranges:
with a tone recorded until the timeout, `result=` was `1` in 21 sessions and `0` in 9, and `endpos=` `8160` in 29 and
`8000` in one; after a silence stop `result=` ran from 1990 to 1997, at 1260 to 1282 ms. Those values are the session's
own, so they differ between the three files of a case. The `HANGUP` notice never came before the reply; in 6 of 30
sessions of each hang-up case it came in the same read of the connection. A silence stop and a timeout send the same
`(timeout)`. What these captures do not show: a `RECORD FILE` reply with no parenthesis, a `DATABASE GET` reply
`200 result=-1`, a `GET DATA` key other than `1`-`4` and `#`, and a text received by `RECEIVE TEXT`.

| File | Bytes | sha256 |
|---|---|---|
| `getdata-timeout-no-digits-asterisk-22.12.0.raw` | 502 | `b5c00acbd1eca9a9e450a3c0088aca2d61f9146c675976c375588f87b1529969` |
| `getdata-timeout-no-digits-asterisk-23.6.0.raw` | 501 | `b69ccc8b33768cd3fab76e7476eee7c6c3faedc215f9801235a3ae40c467d3fb` |
| `getdata-timeout-no-digits-asterisk-24.0.0.raw` | 501 | `f9b49df7c6f057b2e0cb6fb807676f16611318e08096392a70a430b29ffff1c4` |
| `getdata-timeout-after-digits-asterisk-22.12.0.raw` | 504 | `d40735abef443033676f11b9a6124ec4489b4add968c4c71bd297f676b2f8315` |
| `getdata-timeout-after-digits-asterisk-23.6.0.raw` | 503 | `1e2574c4def4cd0f961192f75f5e7dd44e9307488becf0a82369e89b64d8f335` |
| `getdata-timeout-after-digits-asterisk-24.0.0.raw` | 503 | `353e0c8b3683efc0ee3f770de0fdae731578755c39f494b23c7df659dc32eaec` |
| `getdata-max-digits-asterisk-22.12.0.raw` | 496 | `e7a80d09d618895947c03d64eef9ab06eb43ac9377f9fc42be24f29520f14083` |
| `getdata-max-digits-asterisk-23.6.0.raw` | 495 | `008f2c7ed544330c6e6bf1f8f4645256bfe00990e5215fc2ebdbd6882433a19a` |
| `getdata-max-digits-asterisk-24.0.0.raw` | 495 | `1e7b33f9960b6fda7769de3692f07aeeea08f8f62354f6fb4f448b9da2fe5a28` |
| `getdata-hash-after-digits-asterisk-22.12.0.raw` | 494 | `e6b8ac2f70ed06930907c61efcee37365310cdca9eccc5f39b78d5aabb27437f` |
| `getdata-hash-after-digits-asterisk-23.6.0.raw` | 493 | `756f0f6a78bd6d430595cd22d597b7e490b62816c315257a00123122b490cc28` |
| `getdata-hash-after-digits-asterisk-24.0.0.raw` | 493 | `1cd966d36ada2a63a1124cbaf12a553388a719ef782767a298571a92b360ed62` |
| `getdata-hash-alone-asterisk-22.12.0.raw` | 492 | `c0b427d66623487168b94b991f6f9804241e865d25d33d3bafad85084926c62b` |
| `getdata-hash-alone-asterisk-23.6.0.raw` | 491 | `12d962096028ae5a7b6ccdcb127add3fbe47cdf0ecdb77704ecd83f7505f9b6c` |
| `getdata-hash-alone-asterisk-24.0.0.raw` | 491 | `6f79020ca9ab4368d092071862726809ac577dfadf54920dc2a4e2e59f0a3094` |
| `getdata-max-digits-no-timeout-asterisk-22.12.0.raw` | 494 | `e6b8ac2f70ed06930907c61efcee37365310cdca9eccc5f39b78d5aabb27437f` |
| `getdata-max-digits-no-timeout-asterisk-23.6.0.raw` | 493 | `756f0f6a78bd6d430595cd22d597b7e490b62816c315257a00123122b490cc28` |
| `getdata-max-digits-no-timeout-asterisk-24.0.0.raw` | 493 | `1cd966d36ada2a63a1124cbaf12a553388a719ef782767a298571a92b360ed62` |
| `getdata-missing-file-asterisk-22.12.0.raw` | 494 | `9c87d234cae11e34d3ae0b54aa66e492d83a5008a126f423678de4d77cd9a335` |
| `getdata-missing-file-asterisk-23.6.0.raw` | 493 | `8742c60e3720d2d05ad676cbcb3490812cb2a14aaf053274703a404b29f61aaa` |
| `getdata-missing-file-asterisk-24.0.0.raw` | 493 | `18c4ae6e411f4a5b7cb5faa0dd148f761d025645868bcea954119cec9f4ec804` |
| `getdata-hangup-asterisk-22.12.0.raw` | 522 | `393441f11d5e7ef6c6f67c90b44e9f68242f1d10900022cb05f41caeb7e6db7b` |
| `getdata-hangup-asterisk-23.6.0.raw` | 521 | `aaf6cd3b2e5c340cee32eddee1e2cb68ba8452cc7139d23ceb113fef543f1c3b` |
| `getdata-hangup-asterisk-24.0.0.raw` | 521 | `eb112fe7632105efb982e20b907f7537692b26899c3fa651cf8db6517980ddbe` |
| `recordfile-no-sound-asterisk-22.12.0.raw` | 512 | `e4c3eb40f53cc0d23322a22d13b4beb01e9ffa21ad59c2d69fb04da236c9c1f8` |
| `recordfile-no-sound-asterisk-23.6.0.raw` | 511 | `23e2b9922d333395bdf298d71eefc9e84abb15690991a331779c2e908bbbf624` |
| `recordfile-no-sound-asterisk-24.0.0.raw` | 511 | `9934a296ee4b32eb65e35b80b1cc915cbd93606b55350218b926ef0030e5025f` |
| `recordfile-sound-until-timeout-asterisk-22.12.0.raw` | 515 | `09a28fa5a7e70d4874fbbab9a8d06f3507f39db15ef0295bceafc7d444cd3540` |
| `recordfile-sound-until-timeout-asterisk-23.6.0.raw` | 514 | `d4f3bef58a660371d16bf45d16a576ad05d0f3824870339d903df0dbad1b0ca1` |
| `recordfile-sound-until-timeout-asterisk-24.0.0.raw` | 514 | `d9afca3261791b7258698a35d1bfbed96650a7fe0fb6f0c703b1fd6f85e266f1` |
| `recordfile-dtmf-asterisk-22.12.0.raw` | 510 | `286780207750687a651d5a2da47d9492d221c3f0623ed2d12c6d778f10d061f7` |
| `recordfile-dtmf-asterisk-23.6.0.raw` | 509 | `927d650366a7daef94d593679db52169a1e49ebfad5f5f9dbddd0fa17b626e0d` |
| `recordfile-dtmf-asterisk-24.0.0.raw` | 509 | `cab3e42a5f55cba7dd9b5ad99ef7c8e31b3d2c51d102fe8b94c128f236ad13ba` |
| `recordfile-hangup-asterisk-22.12.0.raw` | 540 | `7e472e5a80a88c64abe0f41a88ad6b9a4a801c64215739cbc6eb61120ebc484f` |
| `recordfile-hangup-asterisk-23.6.0.raw` | 539 | `9c63fdd9f50fd68b363efff1e21e8f236e709400d4015476a2ac0e4400d55b22` |
| `recordfile-hangup-asterisk-24.0.0.raw` | 539 | `ef397eb17e3c73fcbfeeec05f71e232c0979f24c6731b6324f086b4f38307d90` |
| `recordfile-no-format-asterisk-22.12.0.raw` | 506 | `efc69c419b67df20d742f3c045df870422df26fed17b80afb3acd9836518fd72` |
| `recordfile-no-format-asterisk-23.6.0.raw` | 505 | `f7e2a73e3daed806576bf0eece63bdcc7ad93e47380461ff93958cb163f56722` |
| `recordfile-no-format-asterisk-24.0.0.raw` | 505 | `8837007928ef932721409f81c9e40db2dd63504fbbd1d52ffcd74c1693e9f115` |
| `recordfile-silence-asterisk-22.12.0.raw` | 518 | `e83ff259ad5d29a1521865136a32d479ebd974ab040c45126f1e87475cf870b7` |
| `recordfile-silence-asterisk-23.6.0.raw` | 517 | `f71ea1ba1cc9545286a90affd4827d2c2795a1bb745da29accfa29af9846861b` |
| `recordfile-silence-asterisk-24.0.0.raw` | 517 | `860be421cea36d03c3f069f4893c49ebde1e596ffdae62af9d57f496f66bba38` |
| `recordfile-key-during-beep-asterisk-22.12.0.raw` | 517 | `85915eecb075799cc668d55bfbff05ae742d29b7b74ed9c290f91e3175f41d00` |
| `recordfile-key-during-beep-asterisk-23.6.0.raw` | 516 | `985c289fbd5af8d4a36b07b2de6a7d61a737c7c710fe557d8723863fe3812ec5` |
| `recordfile-key-during-beep-asterisk-24.0.0.raw` | 516 | `97ad93dfbe9201998743867bf50e69426ca2b00255a9281ad39882cc5584789b` |
| `dbget-missing-key-asterisk-22.12.0.raw` | 493 | `5a2737a2ac09e1c337188c66e3d8166c7d36bcbb2249f57e040871042c646ce3` |
| `dbget-missing-key-asterisk-23.6.0.raw` | 492 | `966b1d947213b5c22a4a8a69ba543a0888b452a02e24a13c35dabac37cb6f31b` |
| `dbget-missing-key-asterisk-24.0.0.raw` | 492 | `17285b64b52d9b9e97db1f80be6ae391a1846636a2acec50cf239db0f04a8b62` |
| `dbget-empty-asterisk-22.12.0.raw` | 496 | `7774de29e30cbec970148721e05e84a3131cc61c976c6b1909c7973ea06cb34a` |
| `dbget-empty-asterisk-23.6.0.raw` | 495 | `45bf0693dece397ec460eb7ea16e8f0c22aaba6d43b2622ab17ccf367afc3010` |
| `dbget-empty-asterisk-24.0.0.raw` | 495 | `1c2d9c3a6ce639fdd5f0b1871001885a1ffadb3222e9f47e221b9c77063b530b` |
| `dbget-zero-asterisk-22.12.0.raw` | 497 | `8e38e4227fd92ef2ed4cfdc2fa6571c16cc7c39cfe81ec2cc1999b582eb804b9` |
| `dbget-zero-asterisk-23.6.0.raw` | 496 | `8a408e2056fb2ac7a0c1a3fca79e2408f2d16a05850f8892edc1970afc211edd` |
| `dbget-zero-asterisk-24.0.0.raw` | 496 | `1ec4b463929e0745a799bdd631d40915be8f076fb52cb2ac2d4eaabfe5e107b2` |
| `dbget-closing-parenthesis-asterisk-22.12.0.raw` | 499 | `d224c74062bc02c1f8fb00372a9ede60929b241def5138a2cafd51c4a08731e6` |
| `dbget-closing-parenthesis-asterisk-23.6.0.raw` | 498 | `e84bcb022634b723ab83eaec6ab7394e090726f3c1fc644d934c54387112b4d4` |
| `dbget-closing-parenthesis-asterisk-24.0.0.raw` | 498 | `b586c2718db3d70834492568cce54d13ac70c8237fa37b2740bf8c395734dfa5` |
| `dbget-4096-bytes-asterisk-22.12.0.raw` | 4592 | `61f7d73bf069a4d5e642fa4540fd15d5f50c31a727cae2e3142e323c2cbcedd5` |
| `dbget-4096-bytes-asterisk-23.6.0.raw` | 4591 | `785b581d43cae5a6aebdfce703c97a640ca1699401d38b9ffdbb33da7336fb9e` |
| `dbget-4096-bytes-asterisk-24.0.0.raw` | 4591 | `612f6e5f12dcbcfd0ac0446dad79b4e30c777b3656a0ce392dbbcf064cd1f21d` |
| `receivetext-no-timeout-asterisk-22.12.0.raw` | 758 | `cadfb2374aa8499cc3c4cbac7b9834023d615a66a0f3fc73b7a2a44b935fe4ce` |
| `receivetext-no-timeout-asterisk-23.6.0.raw` | 757 | `9f4b46929b9a54f05cad2f0ee5eedfc1283f97d9007f20ebecd60b5c4504ab4b` |
| `receivetext-no-timeout-asterisk-24.0.0.raw` | 757 | `3bb73babd445da44db713cac8fc0140a06ba76ba7508a5d7152c48eb38ef88de` |
| `receivetext-nothing-sent-asterisk-22.12.0.raw` | 494 | `9c87d234cae11e34d3ae0b54aa66e492d83a5008a126f423678de4d77cd9a335` |
| `receivetext-nothing-sent-asterisk-23.6.0.raw` | 493 | `8742c60e3720d2d05ad676cbcb3490812cb2a14aaf053274703a404b29f61aaa` |
| `receivetext-nothing-sent-asterisk-24.0.0.raw` | 493 | `18c4ae6e411f4a5b7cb5faa0dd148f761d025645868bcea954119cec9f4ec804` |
| `receivetext-sip-message-asterisk-22.12.0.raw` | 494 | `9c87d234cae11e34d3ae0b54aa66e492d83a5008a126f423678de4d77cd9a335` |
| `receivetext-sip-message-asterisk-23.6.0.raw` | 493 | `8742c60e3720d2d05ad676cbcb3490812cb2a14aaf053274703a404b29f61aaa` |
| `receivetext-sip-message-asterisk-24.0.0.raw` | 493 | `18c4ae6e411f4a5b7cb5faa0dd148f761d025645868bcea954119cec9f4ec804` |

## Value reads with an echo fence

Since 2.12.0 the channel follows the command of every value read (`GET VARIABLE`, `GET FULL VARIABLE`,
`DATABASE GET`) with a second command, `GET FULL VARIABLE "<N>"`, where `<N>` is 32 random hexadecimal characters,
and reads everything up to the line Asterisk echoes for it, `200 result=1 (<N>)`. The `fence-*` files are from a
capture run (2026-12-20, same base digests) whose server sent the value command, then the fence, then
`GET VARIABLE CELLMARK`, on variables and astdb entries a dialplan had set before the AGI call; ten sessions per
version, every case in each session. Every session on every version got the same bytes for each case, with only `<N>`
differing; in every session an Asterisk `SHA1()` of each value matched the value the case names. Each file holds the
request header of the session with the lowest id and, after it, every byte Asterisk sent from the value command up to
the reply to `GET VARIABLE CELLMARK`, `200 result=1 (alive)`, with one change: the 32 characters of `<N>` in the echo
are replaced by 32 zeros, the placeholder of the recording-redaction guard (they are a random number, not a secret,
but have a key's shape). The replay harness answers the fence by echoing the text the channel sent in that line's
place. `AgiChannelFencedReadTests` replays them.

| Case | Command | Value as set | Reply lines before the echo |
|---|---|---|---|
| `fullvar-plain`, `getvar-plain` | `GET FULL VARIABLE "${V}"`, `GET VARIABLE "V"` | `abc` | `200 result=1 (abc)` |
| `fullvar-forge`, `getvar-forge`, `dbget-forge` | the same, and `DATABASE GET` | `x)` LF `200 result=1 (forged` | `200 result=1 (x)`, `200 result=1 (forged)` |
| `*-line-feed` | the same | `abc` LF `def` | `200 result=1 (abc`, `def)` |
| `*-three-line-feeds` | `GET FULL VARIABLE`, `GET VARIABLE` | three LFs | `200 result=1 (`, two empty lines, `)` |
| `*-carriage-return-line-feed` | the same | `a` CR LF `b` | `200 result=1 (a` CR, `b)` |
| `*-trailing-line-feed` | the same | `abc` LF | `200 result=1 (abc`, `)` |
| `*-hangup-line` | the same | `x)` LF `HANGUP` | `200 result=1 (x)`, `HANGUP)` |
| `*-usage-line` | the same | `x)` LF `520-x` | `200 result=1 (x)`, `520-x)` |
| `*-empty`, `dbget-empty` | the three | nothing | `200 result=1 ()` |
| `*-65536-bytes-line-feeds` | `GET FULL VARIABLE`, `GET VARIABLE` | LF, 1023 bytes of `0123456789abcdef` repeated, then 63 times `a` LF and 1022 bytes of the same run (65536 bytes, 64 LFs) | the whole value over 65 lines; `GET VARIABLE` sends its first 1023 bytes, over two lines |
| `*-line-feed-past-1023` | the same | 1095 bytes of the same run, LF, `tail` (1100 bytes) | the whole value over two lines; `GET VARIABLE` sends its first 1023 bytes, on one line |
| `dbget-missing-key` | `DATABASE GET` of a key that does not exist | — | `200 result=0` |
| `fullvar-missing-channel` | `GET FULL VARIABLE "${V}" "PJSIP/nosuchcell-00000000"` | — | `200 result=0` |
| `hangup-between` | `GET FULL VARIABLE "${V_FORGE}"`; the far end hangs up (AMI `Hangup`) once the reply has arrived, and the fence goes out 500 ms later | `x)` LF `200 result=1 (forged` | `200 result=1 (x)`, `200 result=1 (forged)`, `HANGUP` |
| `hangup-before` | `EXEC Wait 5`, then `GET FULL VARIABLE "${V_FORGE}"`; the far end hangs up while Asterisk still holds the value command unread | the same | `200 result=-1` (the reply to `EXEC`), `HANGUP`, `200 result=1 (x)`, `200 result=1 (forged)` |
| `hangup-exit` | as `hangup-between`, with `AGIEXITONHANGUP=yes` set; the fence goes out once the stream has ended | the same | `200 result=1 (x)`, `200 result=1 (forged)`, `HANGUP`, `HANGUP`, then the end of the stream: no echo and no reply to `CELLMARK` |

The echo always followed the value's last line, with nothing but a `HANGUP` notice between them (0 of 900 replies),
and Asterisk answered the fence on a channel that had hung up. A fence sent in the same write as the value command was
not read until another byte arrived (30 of 30 sessions), which is why the channel sends it only once the value's first
reply line has been read. What these captures do not show: a reply Asterisk cut short, and a `HANGUP` notice arriving
while a value reply's lines were still being written (in every `hangup-between` session the whole reply had arrived
before the far end hung up).

| File | Bytes | sha256 | sha256 as received, before the 32 zeros |
|---|---|---|---|
| `fence-dbget-empty-asterisk-22.12.0.raw` | 565 | `7d1cd2ca52699b05d8828da57c8cd5237ee48c0176b078c1477f0f8a43de9eef` | `1104665c9ccff8114da5b93d97fa77b644e9a2e2e305b5825eb7c315b8c67021` |
| `fence-dbget-empty-asterisk-23.6.0.raw` | 564 | `3e38eed10b63207ca630c9589c851c22d75e758da9f1b5e62840a4fb91cb8866` | `49a66ded973c650fffce2b2ef94a8dbfdb761eb30934ca8c6f7110ad0359d2ee` |
| `fence-dbget-empty-asterisk-24.0.0.raw` | 564 | `78982b535ddfbe596331027467e5d3c5bf9c07ce1144a53b0a8f99cdf9c4659a` | `2b15aa8ed3c9a303f197ab5c88ca36f570aa80534d8e0ef5dfc2a77c10b84ffc` |
| `fence-dbget-forge-asterisk-22.12.0.raw` | 588 | `20252e7d016a32b5c8d62a8e72684c05aa31394faee3577bb4f5d6769c4116f0` | `c27976bbb9fb5eb711a442e621463350548ae0621074028d6d053f2d39becbff` |
| `fence-dbget-forge-asterisk-23.6.0.raw` | 587 | `447f24261299c6b66f58c0168911329c4607cede81b813ac5943f29092df833f` | `d99ae6a6dd49109e29cc0fa257f0196d0a8238d5fc566d30c6a91102b71a6a56` |
| `fence-dbget-forge-asterisk-24.0.0.raw` | 587 | `7383535108f4bf1f468993b0794a225eea7c79593aae70f4c4e501ba7ddf6706` | `fd97fca902dfdb7a2c1cab81a09a06a50e58ecb7f0614fe87a4a86915ee78afd` |
| `fence-dbget-line-feed-asterisk-22.12.0.raw` | 572 | `926d52374a97c0b1eb89e2374eb6162b1f8134127ce1947f33dfb485a6736d99` | `59d2cf95776bcfaf85322b73186628b1620ab1e55973bc091ebb8f40236f69a0` |
| `fence-dbget-line-feed-asterisk-23.6.0.raw` | 571 | `53b2b7df3208bd729837edb635e375bd1d2c4ae62f3c7b2fad985b6e95072df1` | `f26a7a4c6a306c512e551d68750ede5c86baa2e325dcd2fec97453f8954b4d74` |
| `fence-dbget-line-feed-asterisk-24.0.0.raw` | 571 | `7a3a537aafc95d16a1c438370d213291f1d52952279550143aa8c6eef42aeb65` | `60f6c439a29c5226c0c0be50743dca3342f707a5df4935f8a9f68f96ef0c240b` |
| `fence-dbget-missing-key-asterisk-22.12.0.raw` | 562 | `4b67f6c088cbc6aaa797cdea62a72aa6a8c2093dd5717f50ff6560de248e1363` | `f95df47d8f6fd109c7df9fe38b2a191e0b278ab90076814d6c892198c96c550c` |
| `fence-dbget-missing-key-asterisk-23.6.0.raw` | 561 | `b98a7181c5f70fafb84fe708beb1f18f148d834007d5cebd5ac700df25d22728` | `7a1a7ce5a78109bca74e3c9abd291dba8a7864243d31c5fd1c41011f6cf796db` |
| `fence-dbget-missing-key-asterisk-24.0.0.raw` | 561 | `1b5559ba0414ddcc4fc4dbe4f071e41c55ee067dd0e0403a9cd5970ad4cc7add` | `3f95b687ee1762c815fb1d6a9f25a344b43f431861f2b00d0612ae6752ece1ce` |
| `fence-fullvar-65536-bytes-line-feeds-asterisk-22.12.0.raw` | 66101 | `b498b80cfcbc6a713f6b31e3146bfb499c7b92f82f818c8f63080aa5d55da776` | `cb5ab3e028ff32042e4280e18451888b7493ddca821822f6eb5292062f5548b9` |
| `fence-fullvar-65536-bytes-line-feeds-asterisk-23.6.0.raw` | 66100 | `b1b1e280fb6d799036ac81bba33386231cb1eb6316ef320ab0afc7f65465d046` | `fda1eb77a48bb491416306014f81365dc36a4886a3376794b67cebedbd4485ac` |
| `fence-fullvar-65536-bytes-line-feeds-asterisk-24.0.0.raw` | 66100 | `52ad46232a6554bc6e1d65c902dfe45e070e42de8b5e7ed17ba439cc45d60cde` | `0cf65bab7d4543f72f724c04123d62a833ca28cafe72d386841d7fc9666e3345` |
| `fence-fullvar-carriage-return-line-feed-asterisk-22.12.0.raw` | 569 | `2f934b0e3528ac6bcc971e79017d2ecfc6004eab545c92bdc1ee889e3b47d2a0` | `d199a64283799c11be70be699c6fafc55bd93dcced7f15484f8bd57b2a58f59e` |
| `fence-fullvar-carriage-return-line-feed-asterisk-23.6.0.raw` | 568 | `badd914c559edf8f24ea0d66b985a8a8f25ab96f80dc8c1ca16b06e66e02da28` | `c65eb02a3e9cbde76095ef3d975051534a8ada04d15e53117f6a4104c3a76e45` |
| `fence-fullvar-carriage-return-line-feed-asterisk-24.0.0.raw` | 568 | `c1ad3b08c9263ea15c671fb77f6a21823894ebdf81bce5df3a9092cb94a09ef0` | `cbb4136a57f3e8c8a2f95b02efe31cd4668b8b5991299ab8a70da089b06f54ad` |
| `fence-fullvar-empty-asterisk-22.12.0.raw` | 565 | `7d1cd2ca52699b05d8828da57c8cd5237ee48c0176b078c1477f0f8a43de9eef` | `3daf97f23abeafcabd75a9566cd07ba7335851b3da2433172c22d3193631f0f8` |
| `fence-fullvar-empty-asterisk-23.6.0.raw` | 564 | `3e38eed10b63207ca630c9589c851c22d75e758da9f1b5e62840a4fb91cb8866` | `fdb51ef68a6d729256201f62582b85a8fa7dbc2075180a0e3d7805f29efc792d` |
| `fence-fullvar-empty-asterisk-24.0.0.raw` | 564 | `78982b535ddfbe596331027467e5d3c5bf9c07ce1144a53b0a8f99cdf9c4659a` | `73191f12dddb330c3b8d3781a40ea4133f91db8cd9493d81f7650912729d7499` |
| `fence-fullvar-forge-asterisk-22.12.0.raw` | 588 | `20252e7d016a32b5c8d62a8e72684c05aa31394faee3577bb4f5d6769c4116f0` | `b553fca2c719d06d41243e58de4df35598db6a068bc115e8b09d39e73963dafb` |
| `fence-fullvar-forge-asterisk-23.6.0.raw` | 587 | `447f24261299c6b66f58c0168911329c4607cede81b813ac5943f29092df833f` | `d9a92e43365aec8c3f40b868846e7839a71a841d12cb9e1758d21f509648a7eb` |
| `fence-fullvar-forge-asterisk-24.0.0.raw` | 587 | `7383535108f4bf1f468993b0794a225eea7c79593aae70f4c4e501ba7ddf6706` | `91b0745b9cd67e1c0ec5b188b4ae5bfdec77b900c8210ec388eca1567a5f364e` |
| `fence-fullvar-hangup-line-asterisk-22.12.0.raw` | 574 | `b765422ff5acef7e8be2961768182c7a9a67a1fa9c5fc6aa80e2894dd34442c9` | `ec5c090cadb2f2a6fccf073d1d9b19f902eb672596b505b79df02868654f5b98` |
| `fence-fullvar-hangup-line-asterisk-23.6.0.raw` | 573 | `cc9af61438896cc94f3d64156647b189a52532f13cceee62d0c82fc61a7c2650` | `b377be0a0bf4ceaac94198d0590ab58875c1e3dbed18a592325e98ee570c3f90` |
| `fence-fullvar-hangup-line-asterisk-24.0.0.raw` | 573 | `fbd72c08b1ff6e90ec5f03ba6e4a3e0714925352ab4e2379d8bce6e91098f154` | `ec3e2bbca58dff7d8fb95d6ed6e6e31f1d8f1596f269d5984ccd1e4ca309e84e` |
| `fence-fullvar-line-feed-asterisk-22.12.0.raw` | 572 | `926d52374a97c0b1eb89e2374eb6162b1f8134127ce1947f33dfb485a6736d99` | `c6d54a1f33d51b5351017b2175cb29b25787ce518a6d30515024a541d27b54e6` |
| `fence-fullvar-line-feed-asterisk-23.6.0.raw` | 571 | `53b2b7df3208bd729837edb635e375bd1d2c4ae62f3c7b2fad985b6e95072df1` | `3d8093200ecd452a0283ab0393b29bd395ab49664bacee7a83f9c59a83e09a3e` |
| `fence-fullvar-line-feed-asterisk-24.0.0.raw` | 571 | `7a3a537aafc95d16a1c438370d213291f1d52952279550143aa8c6eef42aeb65` | `8ccab9ab6399fd721b23919266ca3e07c3ff4e63288d3e82e0f05784d3f7f0cb` |
| `fence-fullvar-line-feed-past-1023-asterisk-22.12.0.raw` | 1665 | `daf3df8bc0f8ee6a7aec319d57b9912b0fb853d13fe102529fbc6785fae7249a` | `1134d4cc23d0ad54382df76f3dd4fb55a3309c7c95b5652663dfe33f52671f88` |
| `fence-fullvar-line-feed-past-1023-asterisk-23.6.0.raw` | 1664 | `81ec54ab04379077460d395c4f5a218ffc9dbc235d11b4de4d2dde08df9ec39f` | `d4de517b55092ab6560edab9e270149ae54176bc95fb1afcdbebf20195617266` |
| `fence-fullvar-line-feed-past-1023-asterisk-24.0.0.raw` | 1664 | `180c33f70d95098afbb568a11da2699a56f19dcdaa4415f7a6505dc4b1f75049` | `ce71b627850523f50165e8d7b951375e3618d59aaad7845bb1e46b847a69f923` |
| `fence-fullvar-missing-channel-asterisk-22.12.0.raw` | 562 | `4b67f6c088cbc6aaa797cdea62a72aa6a8c2093dd5717f50ff6560de248e1363` | `e2bedcc7adbdfa5c1e9f39bc03c1cbbf9a15063103035af1f0d256495da4a974` |
| `fence-fullvar-missing-channel-asterisk-23.6.0.raw` | 561 | `b98a7181c5f70fafb84fe708beb1f18f148d834007d5cebd5ac700df25d22728` | `d48dec535db128694449d6e704cee7ccb64b695ee93c164da6e7aafc40bc5dba` |
| `fence-fullvar-missing-channel-asterisk-24.0.0.raw` | 561 | `1b5559ba0414ddcc4fc4dbe4f071e41c55ee067dd0e0403a9cd5970ad4cc7add` | `02bcd16df160b4da09e2b61da4d46bfcadb9e71d9826366d7923faee88014b22` |
| `fence-fullvar-plain-asterisk-22.12.0.raw` | 568 | `ff5ea9bf7f6b26984687c68d010bee7ed58242c00726ccf2baa4d0164e5fe6b5` | `e4b5570598580583dd711039d319d9bfc2c977e0b1f73bcee3c148f81644128f` |
| `fence-fullvar-plain-asterisk-23.6.0.raw` | 567 | `4f5b23ec1876308b2730e73da5fd6e24e97a7692439ca09c520ca8ba01932033` | `26b7c6ae7238797ca544c5e978b7ba970ed7e249acdb05cf3cf7660b28f749bd` |
| `fence-fullvar-plain-asterisk-24.0.0.raw` | 567 | `6d431e6ddbe6cab4394db3bc328c7c9ec45e425ac9b3165a8fcc27451fba7b86` | `444efcf9b45cf5c03bf57ffc4f562babc834f6966f668060d88b361b2edb58bb` |
| `fence-fullvar-three-line-feeds-asterisk-22.12.0.raw` | 568 | `47b113f05b487b033222b9932bbffd842cf9612a4ee2cbb1fb2d9e4d178414af` | `8d95adebc0d19ca2fdd42756d2439712ced1df459e6e78603f5b841b9119055a` |
| `fence-fullvar-three-line-feeds-asterisk-23.6.0.raw` | 567 | `6c8b778068cf250c76f4b1408d0e6515aad8d1b6c0fc4f7597aa9b4a901da8ae` | `746c1dc7d4d8c7bad7986432681de3326b806a209b765ce955c48122826213ab` |
| `fence-fullvar-three-line-feeds-asterisk-24.0.0.raw` | 567 | `4ffe4f95718cd7c1e7dd96ef1b13f50e83cae2943c98951d44bb2aecce081487` | `40d2c065a17b8d6814f4d05599e157ea3f616deec62bf0a785a40d6a0d3e4b33` |
| `fence-fullvar-trailing-line-feed-asterisk-22.12.0.raw` | 569 | `dd1c155c449a12ccf042e65b6046cf055662396c70658c977609cd688dbc9887` | `e526a8097f380b0246e489a830d2c10e927527c6256784ef4f7f183ce5533e65` |
| `fence-fullvar-trailing-line-feed-asterisk-23.6.0.raw` | 568 | `a7a27af1b466ce3a14b9eb1135e4b93142a1e55f7055528110f6a8404b4af890` | `d079ff7e086bd6ca315f20da817d74a06f98085ff7581918453f581cda91f558` |
| `fence-fullvar-trailing-line-feed-asterisk-24.0.0.raw` | 568 | `149f545ff7b1fa5422fed045cf7bdb6e8ae24b86835032f3bf13837b914a5a1b` | `b2309605b3324e8a40e3f0d6bfca4dca51f682dff1c14ef83cc6a6c5a14cda0a` |
| `fence-fullvar-usage-line-asterisk-22.12.0.raw` | 573 | `8c8019d9231c8148469165c6bbb01be6bab8e2c279e50242bcb5ddf0995fd823` | `703513aaec6a9ead20be39a3171be9ef6419f66446d7b1f7b15d949ef3ae4241` |
| `fence-fullvar-usage-line-asterisk-23.6.0.raw` | 572 | `c832c632721dec66825d426c7aea8bcc73c0945989f0a074fa62fb6f24626878` | `f4588a3eefcd6229bc693ce1a6db0d325a49766305d5f01ba51e41d48bfcc2ed` |
| `fence-fullvar-usage-line-asterisk-24.0.0.raw` | 572 | `74b20dd20f1f48c9a0952b0a00bbf16355d504f626466086ea9fab5d38aecba7` | `587103ae2109cdd790904dd34b233e20a42e69fd440ed2606f7bcf75aef2a036` |
| `fence-getvar-65536-bytes-line-feeds-asterisk-22.12.0.raw` | 1588 | `a4612e41218cbcb018f4fb5ca1f588e3f0178e45fe5b1eff92a867474569f460` | `423b63a6b866bdca4bcdfcf3439355814ccd094104f18fd646706a2e079476ad` |
| `fence-getvar-65536-bytes-line-feeds-asterisk-23.6.0.raw` | 1587 | `915280200619332413c1b00dd1c277cf78180ee6638dfe22abd7cc4deae82bb0` | `0a8837843ce3feb4c8f75d4af7ccbbd6802e6f30aece185f47cf44ed385ee258` |
| `fence-getvar-65536-bytes-line-feeds-asterisk-24.0.0.raw` | 1587 | `4ba972cd36b2a202a5d6c66de95ffdf83047504974347e1d011b4ee57eefad31` | `dfc883d256733d97ce470b5ed4a5e4fb2bac7bdc51a900818823da247ea7a1d3` |
| `fence-getvar-carriage-return-line-feed-asterisk-22.12.0.raw` | 569 | `2f934b0e3528ac6bcc971e79017d2ecfc6004eab545c92bdc1ee889e3b47d2a0` | `7116dc33cef76305f6bec2fa2f16ecf42a749130b0a787e134d10a0325f9b258` |
| `fence-getvar-carriage-return-line-feed-asterisk-23.6.0.raw` | 568 | `badd914c559edf8f24ea0d66b985a8a8f25ab96f80dc8c1ca16b06e66e02da28` | `2cdaf1a5cb145eb7682a9870597860ed287e43f9178dc99ac554f410ebc58a3f` |
| `fence-getvar-carriage-return-line-feed-asterisk-24.0.0.raw` | 568 | `c1ad3b08c9263ea15c671fb77f6a21823894ebdf81bce5df3a9092cb94a09ef0` | `71e726d1504eae5b6028a7c530a2f01798107ea25dbcf690f2a8972c1acc66aa` |
| `fence-getvar-empty-asterisk-22.12.0.raw` | 565 | `7d1cd2ca52699b05d8828da57c8cd5237ee48c0176b078c1477f0f8a43de9eef` | `5bfd4e491c41ce8d098a3e3f37325e34b1f161f03f07f2e1970e0912452be282` |
| `fence-getvar-empty-asterisk-23.6.0.raw` | 564 | `3e38eed10b63207ca630c9589c851c22d75e758da9f1b5e62840a4fb91cb8866` | `78bcb06f7f3f43c3ac3b7238f44c4048e10f6d36121b5238afd206f2654c653a` |
| `fence-getvar-empty-asterisk-24.0.0.raw` | 564 | `78982b535ddfbe596331027467e5d3c5bf9c07ce1144a53b0a8f99cdf9c4659a` | `a96dee9e7f269b3651f176a34d4a47d8f1b67f0bbb036f753966537c694b8c24` |
| `fence-getvar-forge-asterisk-22.12.0.raw` | 588 | `20252e7d016a32b5c8d62a8e72684c05aa31394faee3577bb4f5d6769c4116f0` | `451fcd8bf02b0ca7614930bbe15c1b317779014bbca09586e4cf472e034dcb83` |
| `fence-getvar-forge-asterisk-23.6.0.raw` | 587 | `447f24261299c6b66f58c0168911329c4607cede81b813ac5943f29092df833f` | `ea25b8f8eec92e180980a0980ed0166472180ccd23e01cbc53ffbfaaa940505e` |
| `fence-getvar-forge-asterisk-24.0.0.raw` | 587 | `7383535108f4bf1f468993b0794a225eea7c79593aae70f4c4e501ba7ddf6706` | `44c4f3370968d67237eecbf7c65f25cf3e39a4023a20791f5136f5cfccd2ab71` |
| `fence-getvar-hangup-line-asterisk-22.12.0.raw` | 574 | `b765422ff5acef7e8be2961768182c7a9a67a1fa9c5fc6aa80e2894dd34442c9` | `db9beeaf645336deab76f322f2859d3897a130e4c737a3406db4961d6896916e` |
| `fence-getvar-hangup-line-asterisk-23.6.0.raw` | 573 | `cc9af61438896cc94f3d64156647b189a52532f13cceee62d0c82fc61a7c2650` | `5c173d5b140e1e53b7d393814db0f7269e32fb1eea0ef7a890d88c84614ca69d` |
| `fence-getvar-hangup-line-asterisk-24.0.0.raw` | 573 | `fbd72c08b1ff6e90ec5f03ba6e4a3e0714925352ab4e2379d8bce6e91098f154` | `f44e7cb384c6f8dbb0def46a0ce5708bb5d01c5546c911856a2bdc693ee6898c` |
| `fence-getvar-line-feed-asterisk-22.12.0.raw` | 572 | `926d52374a97c0b1eb89e2374eb6162b1f8134127ce1947f33dfb485a6736d99` | `e865b6c8a4abb7521ce5dd1c3f89b6c31724a9837fa4a7d1c16efbbab45f51f8` |
| `fence-getvar-line-feed-asterisk-23.6.0.raw` | 571 | `53b2b7df3208bd729837edb635e375bd1d2c4ae62f3c7b2fad985b6e95072df1` | `cb6febcfdc4d0387fa0d518e37ae435c5cad5f465ae4ab7c7b70c18afa447975` |
| `fence-getvar-line-feed-asterisk-24.0.0.raw` | 571 | `7a3a537aafc95d16a1c438370d213291f1d52952279550143aa8c6eef42aeb65` | `36b5116807e977d48f974a5d3b5d418c6fc9a9042409cdedeb8ca1894af23c24` |
| `fence-getvar-line-feed-past-1023-asterisk-22.12.0.raw` | 1588 | `e72b99db743d839376c1361e74795dcc1983d2b4887adab5921718475c725189` | `e0807d34cdaf7e473701b3ebcb87ff01cfd77ee1fea4238dfea714301dea38df` |
| `fence-getvar-line-feed-past-1023-asterisk-23.6.0.raw` | 1587 | `7f3f43e4cc3f08c79330b2e8de3a878b50a92bcf6b6bd813de0116eb59f7ab86` | `4c749dd54b33c04d2d6011d9dc3a4d4fac7d23df3d1dc1ceddb0c65b047d29bd` |
| `fence-getvar-line-feed-past-1023-asterisk-24.0.0.raw` | 1587 | `f48c29e2ab7f0b313dc2fa145cadec438e0aaa55f1592aace189d8cbfc01a204` | `cd7841aa893de4c4931e20684985f34c378c1dfa9d4ae19a9b14ac76e87955c8` |
| `fence-getvar-plain-asterisk-22.12.0.raw` | 568 | `ff5ea9bf7f6b26984687c68d010bee7ed58242c00726ccf2baa4d0164e5fe6b5` | `c2f15838ff12e75023d86b2ac9d23a5d5ec95d2765071895b321329ed10da705` |
| `fence-getvar-plain-asterisk-23.6.0.raw` | 567 | `4f5b23ec1876308b2730e73da5fd6e24e97a7692439ca09c520ca8ba01932033` | `5de74c17c3143c29b9c44345dd5ec3f33c1e55c4946822c3257b6a46668dacc4` |
| `fence-getvar-plain-asterisk-24.0.0.raw` | 567 | `6d431e6ddbe6cab4394db3bc328c7c9ec45e425ac9b3165a8fcc27451fba7b86` | `71fe9be82addeeab5bc2bdb9b536dd93b0b29337ab4e9111aa4cd243902d8f31` |
| `fence-getvar-three-line-feeds-asterisk-22.12.0.raw` | 568 | `47b113f05b487b033222b9932bbffd842cf9612a4ee2cbb1fb2d9e4d178414af` | `5186d1e159a311f4346afa2f9f1cad02ab960fbb6f4095ed9b00e6feb8dd0cd2` |
| `fence-getvar-three-line-feeds-asterisk-23.6.0.raw` | 567 | `6c8b778068cf250c76f4b1408d0e6515aad8d1b6c0fc4f7597aa9b4a901da8ae` | `f854a3ccba2514889dcd46c42df2e1d447d90ba50c9cb4ead3923792f09ca239` |
| `fence-getvar-three-line-feeds-asterisk-24.0.0.raw` | 567 | `4ffe4f95718cd7c1e7dd96ef1b13f50e83cae2943c98951d44bb2aecce081487` | `a3232ac6aa439db0d68effebd9041e5e4f8966f92d38bc552e83460a4d4d2c10` |
| `fence-getvar-trailing-line-feed-asterisk-22.12.0.raw` | 569 | `dd1c155c449a12ccf042e65b6046cf055662396c70658c977609cd688dbc9887` | `a9250a62c6b776b2cb802bb063191974dad730ff0bdcfc977226971e46bb0f63` |
| `fence-getvar-trailing-line-feed-asterisk-23.6.0.raw` | 568 | `a7a27af1b466ce3a14b9eb1135e4b93142a1e55f7055528110f6a8404b4af890` | `9e2f370733248bc7f14e1d33d791a449c0f7827d2205ee2e62d837afc4403691` |
| `fence-getvar-trailing-line-feed-asterisk-24.0.0.raw` | 568 | `149f545ff7b1fa5422fed045cf7bdb6e8ae24b86835032f3bf13837b914a5a1b` | `3a68e2fc617b0d372e8c383b74c5c14206a08e72f87913562cdd1767ef95a3a6` |
| `fence-getvar-usage-line-asterisk-22.12.0.raw` | 573 | `8c8019d9231c8148469165c6bbb01be6bab8e2c279e50242bcb5ddf0995fd823` | `18ccbfc082131afc7aecfc161a4f9495ed2f5e33e082b99f2f92ce10f9e44982` |
| `fence-getvar-usage-line-asterisk-23.6.0.raw` | 572 | `c832c632721dec66825d426c7aea8bcc73c0945989f0a074fa62fb6f24626878` | `2dbe311c9384fb7e4e16ffc75da782cdcc78a313027aaeebe4a79dd982a0ff06` |
| `fence-getvar-usage-line-asterisk-24.0.0.raw` | 572 | `74b20dd20f1f48c9a0952b0a00bbf16355d504f626466086ea9fab5d38aecba7` | `0f5a3ebc7ecaa6da15b2c2ef3173feb17503552869bed87afb68b4d1ef63f0ff` |
| `fence-hangup-before-asterisk-22.12.0.raw` | 609 | `7125395947d8d1693bf4e4635e9c6c5f73bf18bf86cd83c6a29ac16520af5f2c` | `444875f5dd0a703fdc1d206ebbc2b7bd0b6253babc0c468f3f6a57241c5629f8` |
| `fence-hangup-before-asterisk-23.6.0.raw` | 608 | `76530bb87dd3cd91ccb97fd987244e7d1de1c75fd0621911429ba0ebeb83f74b` | `867c39ecd36df91193d2451f1c4daa840d2ab4827dd5fbc820a948e086edfa1d` |
| `fence-hangup-before-asterisk-24.0.0.raw` | 608 | `0432df0ef659967bf90f34f9c6fa1c64ce7d23a8bde88eae6d092e1e6a0cb208` | `7dce2c266feafb581874047df4959dcd2503a600591f8c25f99d5bb189653e59` |
| `fence-hangup-between-asterisk-22.12.0.raw` | 595 | `dc699a4e9102d4cb0cfd15f7543e16edf64c009f64b44949a8d5dbcaea46444e` | `46517eb705d8b6d8db4670005326c1e12dd018cb0b3cdf953dde553fe0e15efc` |
| `fence-hangup-between-asterisk-23.6.0.raw` | 594 | `abcd239cd3669c6166b358d47920053cfe97f826a8ae4b70384e95ea37c2d674` | `a6812cdf5b8615c0bc771fa5f3188151d4289654a6281e6a8418a9c64e7e3f3c` |
| `fence-hangup-between-asterisk-24.0.0.raw` | 594 | `ea341c86aff647358164741c8573e7870b5dd093c8df4b198ea52ba78676f4fc` | `1d9a632416587a1bede04defac22be34ef46b4fbd8032be788957446b7cf05e7` |
| `fence-hangup-exit-asterisk-22.12.0.raw` | 533 | `2d02d1cae4c34f45408e8fe5502d0349270afbd7ab5a43b07810e9a7a30c1109` | `2d02d1cae4c34f45408e8fe5502d0349270afbd7ab5a43b07810e9a7a30c1109` |
| `fence-hangup-exit-asterisk-23.6.0.raw` | 532 | `e3f0ec0f9d3ca567c505048221af97b004f0b2732dab3e9ed6c83d664bf49b30` | `e3f0ec0f9d3ca567c505048221af97b004f0b2732dab3e9ed6c83d664bf49b30` |
| `fence-hangup-exit-asterisk-24.0.0.raw` | 532 | `1ac9bc8028a88b8195361dc9e2560883170b7da4c33439db684e4b064007f63f` | `1ac9bc8028a88b8195361dc9e2560883170b7da4c33439db684e4b064007f63f` |

## Digits, speech and text with an echo fence

The channel follows `GET DATA`, `SPEECH RECOGNIZE` and `RECEIVE TEXT` with the same fence. The `fence-getdata-*`,
`fence-speech-*` and `fence-receivetext-*` files are from two capture runs (2026-12-21, and 2026-12-25 for
`speech-no-speech-object`, `speech-zero-timeout-hangup` and `receivetext-zero-timeout`; the base digests of the value
reads' run) whose server sent the command, then the fence once the first reply line had arrived, then
`GET VARIABLE CELLMARK`; ten sessions per version. Every session on every version got the same bytes for each case, with
only `<N>` differing. The keys were AMI `PlayDTMF` on the far leg, the texts were sent with the dialplan's `SendText()`
over a `Local` channel, and the speech results came from a test server speaking Asterisk's external application protocol
(`speech_to_text`) that answered with the text and the grammar each case names: no real recognizer produced them. The
hang-ups are an AMI `Hangup` of the far leg during the wait. Each file holds the request header and every byte from the
command's reply up to `200 result=1 (alive)`, taken and stored as the value reads' files are, with the same 32 zeros.
`AgiChannelFencedCommandTests` and `AgiChannelSpeechTextReadTests` replay them.

`H` is `200 result=1 (speech) endpos=0 results=1 score0=900`, `<tone>` a sound file of the image.

| Case | Command | What happened | Reply lines before the echo |
|---|---|---|---|
| `getdata-timeout-after-digits` | `GET DATA "<tone>" 3000 4` | `1`, `2`, then nothing | `200 result=12 (timeout)` |
| `getdata-max-digits` | `GET DATA "<tone>" 3000 2` | `1`, `2` | `200 result=12` |
| `getdata-timeout-no-digits` | `GET DATA "<tone>" 1000 4` | no key | `200 result= (timeout)` |
| `getdata-hangup` | `GET DATA "<tone>" 5000 4` | the far end hung up | `200 result=-1`, `HANGUP` |
| `speech-plain` | `SPEECH RECOGNIZE "<tone>" 3` | text `a b`, grammar `g1` | `H text0="a b" grammar0=g1` |
| `speech-text-line-feed` | the same | text `a` LF `b` | `H text0="a`, `b" grammar0=g1` |
| `speech-grammar-forge` | the same | text `ab`, grammar `g1` LF `200 result=1 (forged)` | `H text0="ab" grammar0=g1`, `200 result=1 (forged)` |
| `speech-grammar-hangup-line` | the same | text `ab`, grammar `g1` LF `HANGUP` | `H text0="ab" grammar0=g1`, `HANGUP` |
| `speech-digit` | the same | key `5` | `200 result=1 (digit) digit=5 endpos=0` |
| `speech-timeout` | `SPEECH RECOGNIZE "<tone>" 1` | nothing | `200 result=1 (timeout) endpos=0` |
| `speech-hangup` | `SPEECH RECOGNIZE "<tone>" 5` | the far end hung up | `200 result=1 (hangup) endpos=0`, `HANGUP` |
| `speech-zero-timeout-hangup` | `SPEECH RECOGNIZE "<tone>" 0` | the far end hung up 3 s later | the same |
| `speech-no-speech-object` | `SPEECH RECOGNIZE "<tone>" 2`, with no `SPEECH CREATE` before it | — | `200 result=0` |
| `receivetext-plain` | `RECEIVE TEXT 3000` | text `a b` | `200 result=1 (a b)` |
| `receivetext-line-feed` | the same | text `a` LF `b` | `200 result=1 (a`, `b)` |
| `receivetext-forge` | the same | text `a)` LF `200 result=1 (forged` | `200 result=1 (a)`, `200 result=1 (forged)` |
| `receivetext-hangup-line` | the same | text `a` LF `HANGUP` LF `b` | `200 result=1 (a`, `HANGUP`, `b)` |
| `receivetext-nothing-sent` | `RECEIVE TEXT 1000` | nothing | `200 result=-1` |
| `receivetext-zero-timeout` | `RECEIVE TEXT 0` | nothing; the reply came at once | `200 result=-1` |
| `receivetext-hangup` | `RECEIVE TEXT 5000` | the far end hung up | `200 result=-1`, `HANGUP` |

The echo always followed the reply's last line, with nothing but the `HANGUP` notice between them. A grammar's own
`HANGUP` line and Asterisk's notice are the same bytes (`speech-grammar-hangup-line`, `speech-hangup`), so no reader can
tell them apart.

| File | Bytes | sha256 | sha256 as received, before the 32 zeros |
|---|---|---|---|
| `fence-getdata-hangup-asterisk-22.12.0.raw` | 569 | `e5c0dd523e3dde5a0d45270acfb8b962de9fa79f6da3a6ae99f7398a30ec87eb` | `abf2cc34c6295a670b55b79b86a26e60d5ed52efecfefc0bd9b8f4b1137b94eb` |
| `fence-getdata-hangup-asterisk-23.6.0.raw` | 568 | `c7c238593a3ede54d8b753e3b2792d10da831251b2a5459e334f85b7ee3e424c` | `d71f29227fdb7a31672ec6e56f89dd3715e6a2cefc3acd4a80bf8d6ea5fcd1ea` |
| `fence-getdata-hangup-asterisk-24.0.0.raw` | 568 | `8edd2f514455cb864cafece938c59cfc303c9d25342a8bea0878b296fa3bab03` | `817b251f2ac2ae32e3dede706ebe1213a17bb1d679f8755787f5d56283fcd61d` |
| `fence-getdata-max-digits-asterisk-22.12.0.raw` | 562 | `7927ea4207bcb1f4b7829f00c74e358d9b850a656d477c0a233db4eb86796b07` | `a64d1d52792817e69f90500b8bd30a380b7d79054a09641679c8ba43505394f8` |
| `fence-getdata-max-digits-asterisk-23.6.0.raw` | 561 | `4655fa97f15fcb78d38eb43cb1d09945d3ea07544b45665aabbf364b4862836c` | `94db716de3a702c2a25ef840a6612869cd561e6a5715da8411e97176426ec9a1` |
| `fence-getdata-max-digits-asterisk-24.0.0.raw` | 561 | `75bf5dab38404c5c4529bbd0c59d97d3aeefc969533c2f4dbe77e42313e7ecc1` | `d612456fed07fbe8412d1fbf080e81d51be278ece47b4c2326d9d2cb77d182fb` |
| `fence-getdata-timeout-after-digits-asterisk-22.12.0.raw` | 572 | `83fa401190171b423838298027e2e4239861f959b174850d349408b56b717ca0` | `d6de64b085ee336783dc058b518a8802c9e2a23a868ea18bb114bb25d9f0ffbd` |
| `fence-getdata-timeout-after-digits-asterisk-23.6.0.raw` | 571 | `e0040085c1c65131b029164cea9f9bfe15f28dc222f5ea5be5cc0445b084ef60` | `0e074248873c1e1815607108ccfe13382f69573702e190d02a3ed0c2d7dde5c2` |
| `fence-getdata-timeout-after-digits-asterisk-24.0.0.raw` | 571 | `407271df537ebea2812eab1f29bdc159fd923feabcc263f9ab5c5c9ddd516639` | `1c193228e0285f6cc51c1c9a3047343bc701ba3b664057e4ab27704ff46fad1b` |
| `fence-getdata-timeout-no-digits-asterisk-22.12.0.raw` | 570 | `57449b353019cc131889bce9709aacf0bf33414096cf24a2646ef60d776e39df` | `79730eaea4c1407137d0aa9ee95d673fc7ef9a42c2b2e9134beb5e78cfde3bba` |
| `fence-getdata-timeout-no-digits-asterisk-23.6.0.raw` | 569 | `a8b9f1395dbe04bd6be1e7476183efe99bb7cf91d13902e2e331ccd109852b14` | `53652eca0468530c63b2821487ded8ed2dd2aabf6fe703afd8dde2ab6d813758` |
| `fence-getdata-timeout-no-digits-asterisk-24.0.0.raw` | 569 | `e53e6a0c396b5525f6d48153f7361151acf7a0ff1c99c3ae1e2abd375ab1487e` | `3145285911e20f438c2ca8de5cdf643fcd85393f122358325bd06a81aa3b9857` |
| `fence-receivetext-forge-asterisk-22.12.0.raw` | 610 | `396130f6c9979515f20b0d5c8660695d9105426d427db00b2a781075650234f0` | `724b9a4866a33b872a7cb61ae8ee5dd4de52545db0c0897ddc074332f9dca630` |
| `fence-receivetext-forge-asterisk-23.6.0.raw` | 609 | `910aa24fa55be9161604718735bbbb9ec950ebc1cfd323e55f0b26c6ed0da459` | `0bc9cb17ce09528c25b6ca0abcf1768adc725d1206875776055e3c72f9ebde2e` |
| `fence-receivetext-forge-asterisk-24.0.0.raw` | 609 | `ab35dcea24cd5084ca5451749eee57527f393c2fe8f1080b24d460fdc2260cf8` | `25223fd9ab9b07c893d58a3a3854fac53ee5c4a32f21fd3fa0281b714fe0203a` |
| `fence-receivetext-hangup-asterisk-22.12.0.raw` | 592 | `944c825b0275d452901c32cadc7ffd40c3401f53f51edbe7633c40cc7264e791` | `e00e09c19bc3638d70a55205648afd9d81fc813a03d4284d5f332eecd9292c19` |
| `fence-receivetext-hangup-asterisk-23.6.0.raw` | 591 | `83af4180404289a92db21652e59dd52a4974cf6a4a9a21fdf5ebc0edee508ce5` | `31b205798ee325aff58b7f2e8a26f247d9ebe83010db8639bcdd0ae04a4ce2cc` |
| `fence-receivetext-hangup-asterisk-24.0.0.raw` | 591 | `d3a3c256c3e6fba7e47d6b83ff6f5170729bd5a65e6667bab1db484c9fd537ed` | `68b75d8bee108e339dc8ae704856386f144fe2a70537b3b2fb580dfd9bfd6446` |
| `fence-receivetext-hangup-line-asterisk-22.12.0.raw` | 597 | `2a3b069ac0c9805a9ad2466de09ceace141b89bef1d7bb43f02c1c4b51f8b181` | `9d25fc6db1945dc0e98b33e15a5bb2d8ed06f1bc9e9ca63f960c325e618c0d6f` |
| `fence-receivetext-hangup-line-asterisk-23.6.0.raw` | 596 | `98e4d8898f773469e8b3e79a9118b7af6dc594e6305e9de9eeac4f448ef3261e` | `6855da70d86aec824fffb3c94fefadb72a05224d821bf81c1f3847586e19f2c7` |
| `fence-receivetext-hangup-line-asterisk-24.0.0.raw` | 596 | `ff1c532c0471e53306bf882297bbb3a705ef83d9ab52b21b4911fe804e91a623` | `d81149eca987d1d235ebbdf4b8b8beaac6a4ea033eff4ebc332282c9f036097c` |
| `fence-receivetext-line-feed-asterisk-22.12.0.raw` | 590 | `fb45b0af198530d736e93edc1c64e2d4c4188df4fce91e19772907c7c0fca944` | `5fa3dea41f7fa7eb927f7e6284023bdd62302f12be310af692062543a7ea721e` |
| `fence-receivetext-line-feed-asterisk-23.6.0.raw` | 589 | `804e5a869c3ee8ebb2f3344ae3cc8fa7683d1e33f1c48d0b12f58a6551a1d221` | `3e1a519bbe3b1bafc880c7b6066a2a304dff6a598a0afaa018be10456c7a037f` |
| `fence-receivetext-line-feed-asterisk-24.0.0.raw` | 589 | `cfbb217ca0195c11d266694679a35993524a6cca8dc6bda895035ef19192c7a3` | `b360199fed1198db92518afc14404cbdd8a5b07a4e140162e1bb7dfe4893cb78` |
| `fence-receivetext-nothing-sent-asterisk-22.12.0.raw` | 585 | `6afabb611e0671e774567113e4dfbb11b0a60fbbd45944f4a958bb8491bab3d1` | `e50a0005677e307a615443bbaef025c9b08b9ab3b190b523957f91f070f41da4` |
| `fence-receivetext-nothing-sent-asterisk-23.6.0.raw` | 584 | `931e9c7a16ce1c653b85bc91811079200125147aec37093dbbcac7dd83ee1013` | `5a8b35e6a5c5ffdb1520e064db001fcf5246d59628e80f9b4b5b055225074c21` |
| `fence-receivetext-nothing-sent-asterisk-24.0.0.raw` | 584 | `4d70c95ed3fac2fdb84e7a47e4e0225aedd5b28b8a49280dd6ff8c432eaf0fb9` | `d5b16098c09ca0b8df67c2a9e0d5a044a7cdac4534d3dce770491e5f20420cda` |
| `fence-receivetext-plain-asterisk-22.12.0.raw` | 590 | `cd32b1141494d924bedda0a46acc54ec7245138f20e2eeb908ba496616c74282` | `bccede203cead5c1440d5f20407f1b2a113bb3c4ac9680ea2bac1be699455ca5` |
| `fence-receivetext-plain-asterisk-23.6.0.raw` | 589 | `1354ff87d56bff94076db53b3112c6bda7c64a2f14283be3ca58da7047fb7500` | `470a5fe34df705f211bdf048368ed7319bfbe22408ce9803cfd449d203accdfc` |
| `fence-receivetext-plain-asterisk-24.0.0.raw` | 589 | `17a2a69b97d039233800a57f9463c70f086ea8d57192ca619ff128ba8edbeb99` | `04eabed24336cc66f85ff12f58f35814cfa054433d8d4bb6f7f9ea25a6393343` |
| `fence-receivetext-zero-timeout-asterisk-22.12.0.raw` | 585 | `be212fc7ff83252b097f93e628a17d98c5f75a8eed80cd48dadf9e8d43a306d8` | `4f23d4ec855c2917406e1507facc3c7aacca02e7ba5704607f4c0d617a77094d` |
| `fence-receivetext-zero-timeout-asterisk-23.6.0.raw` | 584 | `a656006449b058c96d34f12c0e94c7204a7bd2ce81031cb964d9f262c93d386b` | `642fc40a6eb6f6ee6ab3ac344d94a7e9281df7ceed9fe2b308769a0a8fe49404` |
| `fence-receivetext-zero-timeout-asterisk-24.0.0.raw` | 584 | `b2b47defd26a1394ca4dd9976e342cc7597f7343dc124e7c34949a6f973037ea` | `64f0f9d1846eb36d6c10d627c00bb9e638a5a8e22af45751be01a8e2bed5841a` |
| `fence-speech-digit-asterisk-22.12.0.raw` | 586 | `8d5dff31fdb8a77c7392e0078e860e8d34b45b102bd38719ada8dc6d63f13fd4` | `8fe8cc29afe809d55914a926394f9c22ca717edc09d3403ec76e60609f4b2899` |
| `fence-speech-digit-asterisk-23.6.0.raw` | 585 | `2957ebada490f834db1cb93138f0caa5a5e5f1608c3b3722ffa87979b3069096` | `fd2ca25f55989748b29838af0ce2f33b75f865668f213a3032d791e35233cc7b` |
| `fence-speech-digit-asterisk-24.0.0.raw` | 585 | `49799fdb095942bc101af2ed85fbf02daf5ab0d8e35d9646ee00d34c2d0b40b5` | `4cae93f75ff87776c43705d976298c2c38fd0903b13435304464f36bebd6b86b` |
| `fence-speech-grammar-forge-asterisk-22.12.0.raw` | 645 | `48ed2376bc8fa77412167449d920187d0c3ec38e2632c5ee7e4707212113b25b` | `350af82586f42e81b64d8a9d1370ff0c571e6280eedc6c280def39ab1aa7fefe` |
| `fence-speech-grammar-forge-asterisk-23.6.0.raw` | 644 | `675c4fb572e91808b76a38678fad2f0a0e210414fb0b784f331de8cb7f5f4597` | `6a29594db1358715b9d9c0e36c7e12c6bd2ff69dbfa833d27564f58c7b3049be` |
| `fence-speech-grammar-forge-asterisk-24.0.0.raw` | 644 | `5da6d469936758d94599e6ca3b21eaf3754587df3c6d37493590a499a25f6624` | `812755c6414a2c6ddff181068406d2cf50dce0de76cc4d4774cf44a4e974b1f8` |
| `fence-speech-grammar-hangup-line-asterisk-22.12.0.raw` | 630 | `562e842e84458aae31bba30948029c1f3cba16d0199718ff3efe10577484b8f3` | `b3436fdd3b0560ae041e1ffe6961b58afc257b50b496c2c8222c196dabc19fe3` |
| `fence-speech-grammar-hangup-line-asterisk-23.6.0.raw` | 629 | `596a6c35b37e711848c87c1adc833c43f64993a800cd6d182be4dcda756b68cf` | `b341e64ec892da16e2eda3988f1d51f50c9e88cafc2c4a4eeaaa7b4497f570c0` |
| `fence-speech-grammar-hangup-line-asterisk-24.0.0.raw` | 629 | `2bf160aa64c9b96224e8897b2a76f3b191de82260ffc517b14524325d7ddcc31` | `d99f1cfa37bb928186b294b918d3cdfdfdd93736e0fe2d8a50720af4bd8cb40e` |
| `fence-speech-hangup-asterisk-22.12.0.raw` | 586 | `cc760c96ce36644c4f147b57afc7c895cd73d0c6c784fde05133bcf1469ce746` | `f71b2b2433093c066345e92e9c74453b32bec3def7e384bcf71373ccf911d99b` |
| `fence-speech-hangup-asterisk-23.6.0.raw` | 585 | `6b11880af995138dfe152a4d5d9488532f15fd42cde5c9209b0477201bd28121` | `bdb86f7323fcbb62f6fa1d2db27186c51548dc0d2a8ab8ea0e00901ec4a14329` |
| `fence-speech-hangup-asterisk-24.0.0.raw` | 585 | `816c1e7d72d66c8b675729dfbc914500e6195d5d810fcf0e526b779b2033bb6e` | `f64e4beede08c7f95cb6bda44efd452b368427f21af7d6b7d186ef0fba74b9f7` |
| `fence-speech-no-speech-object-asterisk-22.12.0.raw` | 561 | `e9d4aa2f4af1f22dcc999f74715fcb247b6fc171b2b2e356873409418f5c01f6` | `209b84a3059f9b865fbd377aef512a850b1b271a9565e9a8109134135fde3236` |
| `fence-speech-no-speech-object-asterisk-23.6.0.raw` | 560 | `b58703e4e35550143020f13c37b32e84daa185d5d60b8ec7de52412adb50516d` | `db8040307ca49265aa691613cb89d4e3be48836ac4c131909ea37b846bb09e0b` |
| `fence-speech-no-speech-object-asterisk-24.0.0.raw` | 560 | `7c7d03e7a67d562d8b155e269cf21ad897433170dd01c2fea4ad7617c4e30917` | `5de3efe0df651971465cafeed11cae1b4932774c46c2b943fdbd071f06e51c55` |
| `fence-speech-plain-asterisk-22.12.0.raw` | 624 | `c946008cb6ac91a843a24cfff08fe98e39c5e756a19fe3de8d85540b9ef6e0f5` | `a01f53c34ec524efdf9f32ef2cd3287bf826af840f0e6885723d81e97bea15a9` |
| `fence-speech-plain-asterisk-23.6.0.raw` | 623 | `2650ec7aa46c926a00535d27a6e2b9dc2c47a1ac9c2c4f60c6aa84fac5a7df35` | `7c77a9e148a713be01ee5c98079962e7b8a7a46192b9ab86cdd35387c66de2ae` |
| `fence-speech-plain-asterisk-24.0.0.raw` | 623 | `c98d1b0964defa0f06e585e6025aca95ba1c681b5ba60cb359e803966ddb95b0` | `c8c120ea6302891ba7c34b6868c5f140e6ec064070cf2ec8b741862f7161c2d1` |
| `fence-speech-text-line-feed-asterisk-22.12.0.raw` | 624 | `21389c4ed7aff778308d963009b9d0dcda945ee22d731c6e4d991aa97c12195b` | `a8e4aee3c452979cb493b89825b8ea8e21cab71aff5e99e1687f22366be3c32b` |
| `fence-speech-text-line-feed-asterisk-23.6.0.raw` | 623 | `49fb6b4e65c0585e48a737c57dca8bbae2d3a38ae13fa55d68fe87c6962c9a33` | `a2684597e55b5030ec15a7eba1bcea9efb32b6e18eaee3d3039027de1641a733` |
| `fence-speech-text-line-feed-asterisk-24.0.0.raw` | 623 | `02d3d07f200eff6f59d093eb6148b7cd2849b9f17761f84b5dcb45fbb7a93b26` | `5e677982101c677abbde12ce93b26f75a126cbbae28c772a1a75b6a7490a7868` |
| `fence-speech-timeout-asterisk-22.12.0.raw` | 580 | `ba31855ff67510d47f5abae95ae459a0439bab0f73a47f758ff57a4852c6d8e3` | `331efb6c23dff8eb86652b89fac65fc794d2cd1dd2a3749cac9189d390e8a92d` |
| `fence-speech-timeout-asterisk-23.6.0.raw` | 579 | `aebd80f73c3fdbe5855eafbeb7f2c305da5efb08f80bd4ee5d4dd1d76f07b046` | `a698ec1e0f129d477e61bec9945aad78a6677c11eb573481fd7e4e9ab07efbdd` |
| `fence-speech-timeout-asterisk-24.0.0.raw` | 579 | `da9e674ab4627e28d1631a7b46869e3537a15e57032884767641ed7d2775a7d7` | `b0d611b34bd58353a02e6c2815d4c00fefa926e8cd534bd717456fa3769c31a8` |
| `fence-speech-zero-timeout-hangup-asterisk-22.12.0.raw` | 586 | `91e86fd177df942e6bf7dbd99b7132046239e9403794fd1b0b00871b2f8c4932` | `ac1503536d53b6d88ccfdb3f5ab63394958bc9b26bb44ffd997a769e7a98f5fb` |
| `fence-speech-zero-timeout-hangup-asterisk-23.6.0.raw` | 585 | `bdd615a1166c7dcf025d06122897156819439e4b53821a577d5672086477c47a` | `a74704d665ffb5504dba03e8a67de182bb2090ced866537786114bf615ad38e6` |
| `fence-speech-zero-timeout-hangup-asterisk-24.0.0.raw` | 585 | `24b0403c81216e26b16f5e6ecf6ee48918e2d4e6c798198365f8cec22ca25ab9` | `21cb5e2da43181e5fa12d39a977b9ffb81e624b3f27a91cbf4022cdc443fddfb` |

## A digits read cancelled, then a fence

What Asterisk sends when a command arrives while `GET DATA` still waits, or just after it ended by itself. The `cancel-*`
files are from a capture run of 2026-12-30 (same base digests as the value reads' run) whose server sent `GET DATA`, then
the fence, then `GET VARIABLE CELLTWO`, whose value is `two`, with no SDK in between. The keys were AMI `PlayDTMF` on the
far leg and the hang-ups an AMI `Hangup` of it. Each file holds the request header and every byte received from the
moment `GET DATA` was sent up to `200 result=1 (two)`, cut from one session of ten per version; the reply to the marker
command sent before `GET DATA` is left out. The text of the first fence's echo is written as 32 zeros, and that of the second one in
`stalled` as 32 ones. `AgiChannelDigitsResyncTests` replays them.

| Case | Command | What happened | Lines before `200 result=1 (two)` |
|---|---|---|---|
| `during-prompt` | `GET DATA "<tone>" 5000 4` | the fence arrived while the file played | the echo |
| `during-wait` | the same | the fence arrived while Asterisk waited for keys | the echo |
| `after-keys` | the same | keys `1` and `2`, then the fence; then `GET DATA "" 600 4` and key `3` | the echo, `200 result=3 (timeout)`: `1` and `2` are lost |
| `late-timeout` | `GET DATA "" 400 4` | the fence was sent about when the wait ended | `200 result= (timeout)`, the echo |
| `late-digits` | `GET DATA "" 3000 2` | keys `1` and `2`, the fence sent about when the read ended | `200 result=12`, the echo |
| `hangup-before-echo` | `GET DATA "<tone>" 5000 4` | the far end hung up just before the fence | `200 result=-1`, `HANGUP`, the echo |
| `hangup-after-echo` | the same | the far end hung up at about the same moment | the echo, `HANGUP` |
| `stalled` | `GET DATA "" 400 4` | `GET DATA` and the fence sent in one write: no echo came until a second fence, sent once the wait had ended | `200 result= (timeout)`, the first echo, the second echo |

| File | Bytes | sha256 | sha256 as received, before the fences' text was replaced |
|---|---|---|---|
| `cancel-after-keys-asterisk-22.12.0.raw` | 561 | `a7dd69e55f3caa73add8261ef6a3b21264880914fe16936aed313fe2a42ddfc3` | `40f77860b4eb30ffb46f2803d1810b968801eccc268aec979717ff564614b195` |
| `cancel-after-keys-asterisk-23.6.0.raw` | 560 | `19378692ab07dc6cdc3082ab28f943952f5f4bbf8ccf990d72940ea695fd6afa` | `de907217599c15bdb0959980267c114ba7af274edfd4dcc26bcfa8b69e88a210` |
| `cancel-after-keys-asterisk-24.0.0.raw` | 560 | `03a77885113b9fb7605ae5cff74be942f7d8ef6f59ad420948a5f516eae9dcaa` | `ef09a55cc91b70764a4732d53e9342733a2058e0af3dad4adb4f63eeaecc46fa` |
| `cancel-during-prompt-asterisk-22.12.0.raw` | 538 | `666669fac2eecf0dd50950f0f9ee66b7e94719a5c87322ed6d75caa0343830a6` | `78aae0fc416adc351af0531f209fe90016d782a287a549cecab3bcad153a7ca8` |
| `cancel-during-prompt-asterisk-23.6.0.raw` | 537 | `efc44d5720648c27ed293ad4ea7691849a0e9e3f7c0b67ff6f637e0eecb24b3f` | `3fc8806a3d04121ac79374387392488be34677d9a3a75fc6ee4dbbcf8817bb38` |
| `cancel-during-prompt-asterisk-24.0.0.raw` | 537 | `e2073be02bc24882071037b12397fda74a2253afb15f8fb53e8764c20a3f51de` | `685442b839e7b4fe49e52e4b287e18b8c24a058e836160717b8ad42cb445f68a` |
| `cancel-during-wait-asterisk-22.12.0.raw` | 538 | `666669fac2eecf0dd50950f0f9ee66b7e94719a5c87322ed6d75caa0343830a6` | `5682aca0e527e5a79791495a44f4d8bfda145c20daa5c6929823d6e65eedbbc6` |
| `cancel-during-wait-asterisk-23.6.0.raw` | 537 | `efc44d5720648c27ed293ad4ea7691849a0e9e3f7c0b67ff6f637e0eecb24b3f` | `ae64c5f8da98c392a5ebc487b591e08cec2f7eceed96fe859debd4ca0fcaa380` |
| `cancel-during-wait-asterisk-24.0.0.raw` | 537 | `e2073be02bc24882071037b12397fda74a2253afb15f8fb53e8764c20a3f51de` | `075d8549511fa1a38a6ca9f5bbd39235242902b4fc09af6e2ff1ae503e78175a` |
| `cancel-hangup-after-echo-asterisk-22.12.0.raw` | 546 | `40d83cf5f17a3415d985f75e65281e4bc091c81f9b7152928134a713fcd950c6` | `3d55b3ba96f3134d0984f2e27a148fa47762eb3b0335a281c3b02d382500de31` |
| `cancel-hangup-after-echo-asterisk-23.6.0.raw` | 545 | `c15dfed1fe8275b6139359d637ecbfa842ab549489bce77368eb81599852b135` | `8a51871d985b7a400e6b55f8503f5a89276b6d7445a92489efc03edeed0e0e61` |
| `cancel-hangup-after-echo-asterisk-24.0.0.raw` | 545 | `fbc779eaeb8500e274ea67a79ddb45851210708e3a7ed28337700579567209e1` | `09cf04de92e5ffa49fcea33ef703e49902836c5f090197f3d82f3fbfed22853d` |
| `cancel-hangup-before-echo-asterisk-22.12.0.raw` | 561 | `68957b2ba93a603817652dc92b4137ee160709029daa23f099424d4a4e819259` | `a54f33c83297b0ce8cffd16f805c0abd52d88abfb552d46b4d95e06a4104fd02` |
| `cancel-hangup-before-echo-asterisk-23.6.0.raw` | 560 | `968bab2a439b391e2f8dc7ace0847f0194bb5955022ced08c24e943a1ae29c8a` | `7378c2b6cc4f3e5fc9924a7ff4ba3a0f9619742441ecda3a149e86736ea01180` |
| `cancel-hangup-before-echo-asterisk-24.0.0.raw` | 560 | `0610b5855ec57ad4580744a24b1752790f1c9c995e8334cedea189aa81c47d78` | `51982af0edf04e0eb8826ef59a5615c0eafa607a0253c0947b5066f1c8faf37d` |
| `cancel-late-digits-asterisk-22.12.0.raw` | 552 | `cdfea1a042c87ef03de8d649a6c81792d40e4a6aa5bd081e27d4f96a626b44f3` | `f535bafc723881e4e0e3ea8a39969d79dd74ba1f3e7ff60d8cf6b1e277475acd` |
| `cancel-late-digits-asterisk-23.6.0.raw` | 551 | `9fee804739bfa627a553c97cdfb9c2e5a42484b0c3667fd583d7381b32673073` | `673aa9cb5ad14b9add36911ed847da4980a3224512639eab4fbafc27a14e7fa2` |
| `cancel-late-digits-asterisk-24.0.0.raw` | 551 | `9613a5180591ff0d7323d68abedd0e978ca64bc74efad54110b38d38acd44ff4` | `49810d796376b2d148789bb96263fd0986d4f7947af6ae94f343f6925966e9cb` |
| `cancel-late-timeout-asterisk-22.12.0.raw` | 560 | `df80186a6b65f136aa731e2487988f76d435e7bcfe67e8c619d87ce7a367344d` | `74cbe291e929bcce831cd8ae010b5894fb873dcaeb1c449f13b8d978dc052452` |
| `cancel-late-timeout-asterisk-23.6.0.raw` | 559 | `da4b06b1a4b60cb4bb37e112f5efe5745fb376f1781cd82ae0436ef7a7881c8c` | `07874c1ec39e3de82af30119bd21133041f3b19d42b8616a455fe05910ded6d6` |
| `cancel-late-timeout-asterisk-24.0.0.raw` | 559 | `50b6fe2122fc9e71be0ac41ecd4a7b0c2a4dd2364e68e464046f8495443d283e` | `926fe66d02f54644ba2d6f8df3b91733597bc70df86433f925569e2308f59fe5` |
| `cancel-stalled-asterisk-22.12.0.raw` | 608 | `aa29bc909846813b3b6a58e313e94df9a56d0bbbfbee90423adab60524a7f039` | `a21e93ea1e9fc048a0735e519a37b24d3dccc7f4472be90cfe2e7c67cbada5d1` |
| `cancel-stalled-asterisk-23.6.0.raw` | 607 | `298f457f5f9bacaad05354d9ef17b34440b2173db93e482751f6d3acd5a39ecf` | `683430afae1768839e12aed09c364ea4bcdc92f3df361e7ca97ed762597ceccf` |
| `cancel-stalled-asterisk-24.0.0.raw` | 607 | `1fe5e87f7460d96596e4bedc3428e42e654caa780fcdaabcc69d4ad530aed536` | `f618d3fc896d1d6185ba21d1f91d595235307624b5cc477ef7da256171d74cde` |
