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
the two reads are left out. `AgiChannelGetVariableRereadTests` replays them.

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
