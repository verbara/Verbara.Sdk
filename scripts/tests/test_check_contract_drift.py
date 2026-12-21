"""Unit tests for the wire-identity half of check-contract-drift.py.

Every case runs over the five real pinned contracts under contracts/ (their normalized.json, scope.json
and the shared message-inventory.json); a mutation case edits an in-memory head copy of the pin. The rule
under test: a list member's identity is the set of values its discriminator allows, a list's identity is
the multiset of its members' identities, and drift is any change to that multiset.
"""
import copy
import importlib.util
import io
import json
import os
import tempfile
import unittest
from collections import Counter
from contextlib import redirect_stderr, redirect_stdout

_HERE = os.path.dirname(os.path.abspath(__file__))
_REPO = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir))
_CONTRACTS = os.path.join(_REPO, "contracts")
_SCRIPT = os.path.join(_REPO, "scripts", "check-contract-drift.py")


def _load_module():
    spec = importlib.util.spec_from_file_location("check_contract_drift", _SCRIPT)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


DRIFT = _load_module()
SLUGS = ("deepgram", "speechmatics-stt", "openai", "google-stt", "azure-openai-whisper")

with open(os.path.join(_CONTRACTS, "message-inventory.json"), encoding="utf-8") as _handle:
    INVENTORY = json.load(_handle)
with open(os.path.join(_CONTRACTS, "coverage-exclusions.json"), encoding="utf-8") as _handle:
    EXCLUSIONS = json.load(_handle)["exclusions"]

_PINS = {slug: DRIFT.load_contract(_CONTRACTS, slug) for slug in SLUGS}

LISTEN = ("deepgram-stt", "listen-client-messages")
LISTEN_SERVER = ("deepgram-stt", "listen-server-messages")
SPEAK = ("deepgram-tts", "speak-client-messages")
SPEAK_SERVER = ("deepgram-tts", "speak-server-messages")


def identities(slug, document=None):
    pinned, fmt, scope = _PINS[slug]
    return DRIFT.contract_identities(pinned if document is None else document, fmt, scope, INVENTORY, slug)


def head(slug):
    return copy.deepcopy(_PINS[slug][0])


def dg_schema(document, name):
    return document["components"]["schemas"][name]


def dg_message(document, suffix):
    messages = document["components"]["messages"]
    (key,) = [key for key in messages if key.endswith(suffix)]
    return messages[key]


class TheFivePins(unittest.TestCase):
    def test_ShouldResolveEveryListedMember_WhenEachPinIsReadAsLanded(self):
        for slug in SLUGS:
            with self.subTest(slug=slug):
                identities(slug)  # a broken job raises

    def test_ShouldReportNoDrift_WhenEachPinIsComparedWithItself(self):
        for slug in SLUGS:
            with self.subTest(slug=slug):
                self.assertEqual([], DRIFT.diff_identities(identities(slug), identities(slug, head(slug))))

    def test_ShouldCoverEveryInventoriedMessageList_WhenAContractHasOne(self):
        expected = {
            "deepgram": {LISTEN_SERVER, LISTEN, SPEAK_SERVER, SPEAK},
            "speechmatics-stt": {("speechmatics-stt", "server-messages"), ("speechmatics-stt", "client-messages")},
            "openai": {("openai-realtime", "server-events"), ("openai-realtime", "client-events")},
            "google-stt": set(),
            "azure-openai-whisper": set(),
        }
        for slug in SLUGS:
            with self.subTest(slug=slug):
                self.assertEqual(expected[slug], set(identities(slug)))

    def test_ShouldGiveEachMemberOfASharedEnumTheWholeSet_WhenDeepgramMessagesShareADiscriminatorEnum(self):
        found = identities("deepgram")
        self.assertEqual(3, found[LISTEN][("CloseStream", "Finalize", "KeepAlive")])
        self.assertEqual(1, found[LISTEN][("Configure",)])
        self.assertEqual(1, found[LISTEN][("non-text", "ListenV1Media")])
        self.assertEqual(3, found[SPEAK][("Clear", "Close", "Flush")])
        self.assertEqual(1, found[SPEAK][("Speak",)])
        self.assertEqual(2, found[SPEAK_SERVER][("Cleared", "Flushed")])

    def test_ShouldCountEveryMultiValueDiscriminator_WhenTheFivePinsAreCensused(self):
        multi = {slug: sum(count for found in identities(slug).values() for identity, count in found.items()
                           if identity[0] != "non-text" and len(identity) > 1) for slug in SLUGS}
        self.assertEqual({"deepgram": 8, "speechmatics-stt": 0, "openai": 0, "google-stt": 0,
                          "azure-openai-whisper": 0}, multi)


class ParityWithTheScopeGuard(unittest.TestCase):
    """The guard unions the same values per list and holds them against the inventory."""

    def _union(self, found):
        return {value for identity in found for value in identity if identity[0] != "non-text"}

    def test_ShouldEqualTheInventoriedKindsLessBeyondContract_WhenTheServerListsAreUnioned(self):
        beyond = {(item["surface"], item["message"]) for item in EXCLUSIONS
                  if item.get("kind") == "beyond-contract" and item.get("inventory") == "receive"}
        for slug in ("deepgram", "speechmatics-stt", "openai"):
            for (surface, list_id), found in identities(slug).items():
                if list_id != INVENTORY["surfaces"][surface]["server_messages"]:
                    continue
                with self.subTest(surface=surface):
                    kinds = {kind["name"] for entry in INVENTORY["receive"] if entry["surface"] == surface
                             for kind in entry["kinds"] if (surface, kind["name"]) not in beyond}
                    self.assertEqual(kinds, self._union(found))

    def test_ShouldHoldEverySentMessage_WhenTheClientListsAreUnioned(self):
        for slug in ("deepgram", "speechmatics-stt", "openai"):
            for (surface, list_id), found in identities(slug).items():
                if list_id != INVENTORY["surfaces"][surface]["client_messages"]:
                    continue
                with self.subTest(surface=surface):
                    sent = {message["name"] for entry in INVENTORY["send"] if entry["surface"] == surface
                            for message in entry["messages"]}
                    self.assertTrue(sent, surface)
                    self.assertLessEqual(sent, self._union(found))


class DriftOnTheRealPins(unittest.TestCase):
    def drift(self, slug, document):
        return DRIFT.diff_identities(identities(slug), identities(slug, document))

    def test_ShouldReportDrift_WhenAValueLeavesTheEnumFinalizeAndKeepAliveShare(self):
        document = head("deepgram")
        dg_schema(document, "ChannelsListenV1MessagesListenV1FinalizeType")["enum"].remove("KeepAlive")
        lines = self.drift("deepgram", document)
        self.assertTrue(any("listen-client-messages" in line and "removed 1" in line for line in lines), lines)

    def test_ShouldReportDrift_WhenKeepAliveLeavesTheListAlthoughAnotherSetStillHoldsItsValue(self):
        document = head("deepgram")
        members = document["channels"]["/v1/listen"]["subscribe"]["message"]["oneOf"]
        members[:] = [member for member in members if not member["$ref"].endswith("ListenV1KeepAlive")]
        self.assertEqual(["deepgram-stt listen-client-messages: removed 1 x ['CloseStream', 'Finalize', 'KeepAlive']"],
                         self.drift("deepgram", document))

    def test_ShouldReportDrift_WhenTheSpeakClearEnumRenamesAValue(self):
        document = head("deepgram")
        enum = dg_schema(document, "ChannelsSpeakV1MessagesSpeakV1ClearType")["enum"]
        enum[enum.index("Clear")] = "ClearBuffer"
        self.assertTrue(any(line.startswith("deepgram-tts speak-client-messages: added")
                            for line in self.drift("deepgram", document)))

    def test_ShouldReportDrift_WhenMetadataRenamesItsWireValueWithItsNameAndReferencesUnchanged(self):
        document = head("deepgram")
        dg_schema(document, "ChannelsListenV1MessagesListenV1MetadataType")["enum"] = ["MetadataV2"]
        self.assertEqual(["deepgram-stt listen-server-messages: removed 1 x ['Metadata']",
                          "deepgram-stt listen-server-messages: added 1 x ['MetadataV2']"],
                         self.drift("deepgram", document))

    def test_ShouldReportNoDrift_WhenOnlyAMessageNameChanges(self):
        document = head("deepgram")
        dg_message(document, "ListenV1Finalize")["name"] = "ListenV1FinalizeRenamed"
        self.assertEqual([], self.drift("deepgram", document))

    def test_ShouldReportNoDrift_WhenAnUnsentMessageBodyGainsAProperty(self):
        document = head("deepgram")
        dg_schema(document, "ListenV1_ListenV1Finalize")["properties"]["extra"] = {"type": "string"}
        self.assertEqual([], self.drift("deepgram", document))

    def test_ShouldReportDrift_WhenSpeechmaticsAudioAddedRenamesItsConst(self):
        document = head("speechmatics-stt")
        document["components"]["schemas"]["AudioAdded"]["properties"]["message"]["const"] = "AudioAppended"
        self.assertEqual(2, len(self.drift("speechmatics-stt", document)))

    def test_ShouldReportDrift_WhenOpenAiSessionUpdatedRenamesItsConstInsideTheReferencedSchema(self):
        document = head("openai")
        document["components"]["schemas"]["RealtimeServerEventSessionUpdated"]["properties"]["type"]["const"] = "session.changed"
        self.assertEqual(["openai-realtime server-events: removed 1 x ['session.updated']",
                          "openai-realtime server-events: added 1 x ['session.changed']"],
                         self.drift("openai", document))


class BrokenJobs(unittest.TestCase):
    def test_ShouldBeABrokenJob_WhenAListedMembersWalkReachesNoValue(self):
        document = head("deepgram")
        del dg_schema(document, "ChannelsListenV1MessagesListenV1MetadataType")["enum"]
        with self.assertRaises(DRIFT.BrokenJob):
            identities("deepgram", document)

    def test_ShouldBeABrokenJob_WhenAMemberReferenceStopsResolving(self):
        document = head("deepgram")
        document["channels"]["/v1/speak"]["subscribe"]["message"]["oneOf"][2]["$ref"] += "-gone"
        with self.assertRaises(DRIFT.BrokenJob):
            identities("deepgram", document)

    def test_ShouldBeABrokenJob_WhenAKeyJoinHasTwoCandidates(self):
        document = {"a": {"b/c": {"d": 1}, "b": {"c": {"d": 2}}}}
        with self.assertRaises(DRIFT.BrokenJob):
            DRIFT.resolve_pointer(document, "#/a/b/c/d")

    def test_ShouldResolveTheOnlyCandidate_WhenAKeyHoldsAnUnescapedSlash(self):
        document = head("deepgram")
        ref = document["channels"]["/v1/listen"]["subscribe"]["message"]["oneOf"][1]["$ref"]
        self.assertEqual("ListenV1Finalize", DRIFT.resolve_reference(document, ref, DRIFT.FORMAT_POINTER)["name"])

    def test_ShouldBeABrokenJob_WhenAReferenceIsNotLocalOrIsABareNameOutsideDiscovery(self):
        for reference, fmt in (("other.json#/x", DRIFT.FORMAT_POINTER), ("RecognitionConfig", DRIFT.FORMAT_POINTER),
                               ("#/schemas/RecognitionConfig", DRIFT.FORMAT_DISCOVERY)):
            with self.subTest(reference=reference, fmt=fmt):
                with self.assertRaises(DRIFT.BrokenJob):
                    DRIFT.resolve_reference({"schemas": {"RecognitionConfig": {}}}, reference, fmt)

    def test_ShouldResolveABareSchemaName_WhenTheContractIsDiscovery(self):
        document, fmt, _ = _PINS["google-stt"]
        self.assertEqual(DRIFT.FORMAT_DISCOVERY, fmt)
        self.assertIs(document["schemas"]["RecognitionConfig"],
                      DRIFT.resolve_reference(document, "RecognitionConfig", fmt))

    def test_ShouldBeABrokenJob_WhenAReferenceChainCycles(self):
        document = {"a": {"$ref": "#/b"}, "b": {"$ref": "#/a"}}
        with self.assertRaises(DRIFT.BrokenJob):
            DRIFT.dereference(document, {"$ref": "#/a"}, DRIFT.FORMAT_POINTER)


class CommandLine(unittest.TestCase):
    def run_main(self, document):
        with tempfile.TemporaryDirectory() as folder:
            target = os.path.join(folder, "head.json")
            with open(target, "w", encoding="utf-8") as handle:
                json.dump(document, handle)
            out, err = io.StringIO(), io.StringIO()
            with redirect_stdout(out), redirect_stderr(err):
                code = DRIFT.main([_CONTRACTS, "deepgram", target])
            return code, out.getvalue() + err.getvalue()

    def test_ShouldExitZero_WhenTheHeadEqualsThePin(self):
        self.assertEqual((0, "no drift\n"), self.run_main(head("deepgram")))

    def test_ShouldExitOne_WhenAnIdentityChanges(self):
        document = head("deepgram")
        dg_schema(document, "ChannelsSpeakV1MessagesSpeakV1FlushedType")["enum"].append("Drained")
        code, text = self.run_main(document)
        self.assertEqual(1, code, text)

    def test_ShouldExitOne_WhenAListReferenceResolvesInThePinOnly(self):
        document = head("deepgram")
        document["channels"]["/v1/speak"]["subscribe"]["message"]["oneOf"][2]["$ref"] += "-gone"
        code, text = self.run_main(document)
        self.assertEqual(1, code, text)
        self.assertIn("the pin resolves it", text)

    def test_ShouldExitThree_WhenTheHeadIsABrokenJob(self):
        document = head("deepgram")
        del dg_schema(document, "ChannelsListenV1MessagesListenV1MetadataType")["enum"]
        code, text = self.run_main(document)
        self.assertEqual(3, code, text)
        self.assertIn("broken job", text)


class MultisetSemantics(unittest.TestCase):
    def test_ShouldReportEachSideOnce_WhenOneIdentityReplacesAnother(self):
        pin = {("s", "l"): Counter({("A",): 1, ("B",): 1})}
        moved = {("s", "l"): Counter({("A",): 1, ("C",): 1})}
        self.assertEqual(["s l: removed 1 x ['B']", "s l: added 1 x ['C']"], DRIFT.diff_identities(pin, moved))


if __name__ == "__main__":
    unittest.main()
