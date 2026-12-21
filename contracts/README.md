# Vendored provider contracts

**Repository-only, third-party material.** Nothing under `contracts/` is MIT-licensed by this project, and
nothing under it ships in any package: each vendored contract stays under the licence its publisher gave it,
and a copy of that licence sits beside it. `NOTICE` and `THIRD-PARTY-NOTICES.md` say the same, and the
**Pack Warnings Gate** job fails if any `.nupkg` carries a file from here.

These files exist so that the SDK's provider DTOs can be checked against what each vendor publishes, and so
that a later change to a vendor's contract can be detected instead of discovered in production.

## Layout

```text
contracts/
  README.md                   # this file
  message-inventory.json      # every text frame the SDK sends and every message kind it receives
  coverage-exclusions.json    # what is deliberately not watched, one entry per type or message, with a reason
  <slug>/
    <contract-file>           # the vendor's file at a pinned upstream commit
    <stem>.provenance.json    # where it came from: repository, commit, path, hash, licence, cadence
    LICENSE                   # a copy of the licence the contract is published under
    normalized.json           # derived: scripts/normalize-contract.py over <contract-file>
    scope.json                # authored: the subtrees of normalized.json the SDK depends on
```

| Slug | Vendor file | Format | Licence | Surfaces it covers |
|------|-------------|--------|---------|--------------------|
| `deepgram` | `deepgram/deepgram-api-specs` `asyncapi.yml` | AsyncAPI 2.6 | CC-BY-4.0 | `deepgram-stt`, `deepgram-tts` |
| `speechmatics-stt` | `speechmatics/docs` `spec/realtime.yaml` | AsyncAPI 3.0 | MIT | `speechmatics-stt` |
| `google-stt` | `googleapis/discovery-artifact-manager` `discoveries/speech.v1.json` | Discovery JSON | Apache-2.0 | `google-stt` |
| `openai` | `openai/openai-openapi` `openapi.yaml`, extracted | OpenAPI 3.1 subset | MIT | `openai-realtime`, `openai-whisper` |
| `azure-openai-whisper` | `Azure/azure-rest-api-specs` `…/OpenAIInference/stable/2024-02-01/inference.json` | OpenAPI 3.0 | MIT | `azure-openai-whisper` |

A slug follows the provider vocabulary of `docs/guides/provider-recording-protocol.md` §2. A contract that
covers more than one surface of the same vendor sits under the vendor's name (`deepgram`, `openai`); its
sidecar lists the surfaces.

Each vendored file is a byte-for-byte copy of the file at the pinned commit, except OpenAI's: its published
document covers every OpenAI API in several megabytes, so `scripts/extract-openai-subtree.py` keeps the
Realtime client and server events, the transcription response and every schema they reference. The sidecar
records the source file's hash, the roots and the extractor's own hash.

Surfaces with no vendored contract (AssemblyAI, Cartesia, ElevenLabs, LMNT, Speechmatics TTS) are listed
in `coverage-exclusions.json` with the reason.

## The normalized form

`normalized.json` is what every check reads. It is the contract with its documentation annotations removed
(`description`, `enumDescriptions`, `example`, `examples`, `summary`, `title` and `x-*` keys, but only where
they are annotations: a wire property called `description` stays), keys sorted and the whole re-encoded as
JSON.
Vendors edit prose far more often than structure, so comparing prose would bury the changes that matter.
A unit test regenerates each `normalized.json` from its vendored file and fails if the bytes differ, so a
re-pin that forgets to regenerate it fails CI.

## The scope manifest, the inventory and the exclusions

A governance test (`ProviderContractScopeGuardTests`) checks that these three files and `src/` agree:

- **`scope.json`** names subtrees of `normalized.json` by JSON Pointer, and which provider DTO types each one
  is the authority for. Every pointer must resolve, and never into a location the normalized form strips.
- **`message-inventory.json`** lists every `SendAsync(…, WebSocketMessageType.Text, …)` call in the VoiceAi
  packages, by file and payload expression, with the message each one sends. For each reply union on a
  contracted surface it lists every kind the contract publishes for that socket and every value the provider
  class compares with the union's discriminator. A kind is `mapped` to its own subtrees, or `listed`
  (covered by the subtree holding the message list, so only its name is watched). A kind the code compares,
  or whose schema has a field the DTO reads, is always mapped.
- **`coverage-exclusions.json`** holds one entry per type or per message, never per surface, with a `kind`
  (`no-contract`, `withheld`, `sdk-authored`, `beyond-contract`) and a reason.

The test fails when a reachable DTO type has neither a subtree nor an exclusion, when the scan finds a send
site the inventory does not list (or the reverse), when a contract kind or a compared value has no inventory
entry, when an item is covered twice, and when an exclusion is stale or has no reason. So:

- **Add an entry** when you add a DTO, a send site or a dispatch branch; the test names what is missing.
- **Remove an entry** when the code it describes is gone; the test names it as stale.
- **An exclusion is the exception.** Use it only when no openly licensed contract models the item
  (`no-contract`), a licence question holds the contract back (`withheld`), the payload is the SDK's own
  invention carried as opaque data (`sdk-authored`), or the SDK handles a message the contract does not
  publish (`beyond-contract`, with why the SDK handles it).

## Five kinds of evidence that are easy to confuse

1. **A recorded capture** (`Tests/**/Recordings/`, class `recorded`): what a vendor actually sent once.
2. **A spec-derived fixture** (class `spec-derived`): field set and optionality from a contract here,
   values written locally.
3. **A synthetic fixture** (class `synthetic`): written from the vendor's prose documentation.
4. **A vendored contract** (this directory): what the vendor published at a pinned commit. It says what
   should be sent, not what is.
5. **A drift report**: what changed in the vendor's published contract since the pin. A change is a question
   about the SDK, not proof that the wire changed.

## Re-pinning

A pin moves only by a deliberate commit, after the upstream difference has been read and its effect on the SDK
decided: replace the vendored file (for OpenAI, re-extract from the new `openapi.yaml`), regenerate
`normalized.json` with `scripts/normalize-contract.py`, update the sidecar's commit, URL, hashes and read date,
fix any pointer in `scope.json` the new version moved, and update the commit list in
`scripts/tests/test_vendored_contracts.py`. The DTO documentation comments that cite a pinned commit move in
the same change.

## When the drift check reports a difference

Read the reported difference first. If it touches a subtree the SDK depends on, decide whether the SDK must
change; a change to a member the SDK requires is a defect to fix, not a pin to move. Then re-pin as above. A
difference outside every subtree in `scope.json` is not reported, by design.
