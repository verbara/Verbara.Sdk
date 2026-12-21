"""Checks over the vendored provider contracts under contracts/.

Each contract directory holds a vendor's published file at a pinned commit, a copy of its licence,
a provenance sidecar, the normalized form derived from it and a scope manifest. These tests keep the
derived and recorded parts honest: the normalized form is regenerated and compared byte for byte, the
recorded hashes match the bytes, the OpenAI extract names the extractor revision that made it, the
Deepgram credit required by CC-BY-4.0 is present, and every wire member named like a documentation
annotation survives normalization.
"""
import hashlib
import importlib.util
import json
import os
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPTS = os.path.abspath(os.path.join(_HERE, os.pardir))
_REPO_ROOT = os.path.abspath(os.path.join(_SCRIPTS, os.pardir))
_CONTRACTS = os.path.join(_REPO_ROOT, "contracts")


def _load(name, filename):
    spec = importlib.util.spec_from_file_location(name, os.path.join(_SCRIPTS, filename))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


NORMALIZE = _load("normalize_contract", "normalize-contract.py")
EXTRACT = _load("extract_openai_subtree", "extract-openai-subtree.py")

# The commits the shipped presence fences cite; a re-pin is a deliberate edit here too.
_PINS = {
    "deepgram": "0ccc6f4680b3fe5b8f9002be6a78cd50e5b32116",
    "speechmatics-stt": "517cdf9a215281bf48f4621e4bde33713d6a23fc",
    "google-stt": "40a6c833f32972556b52c9d2af3be1b8612b229e",
    "openai": "5532232eae061f5d8096fa347f98beae8b043082",
    "azure-openai-whisper": "be93aca8c35ada896dd7fd6c7f65b1a9f766e84c",
}

# Wire members the SDK reads or writes whose NAME is on the normalizer's strip list. Each must survive
# normalization in its contract, or a change to it would read as no drift.
_CENSUS = (
    ("deepgram", "/components/schemas/ListenV1_ListenV1Error/properties/description",
     "DeepgramResultMessage.Description"),
    ("deepgram", "/components/schemas/SpeakV1_SpeakV1Warning/properties/description",
     "DeepgramTtsServerMessage.Description"),
    ("openai", "/components/schemas/RealtimeFunctionTool/properties/description",
     "session.update tools[].description"),
)


def _sha256(path):
    with open(path, "rb") as handle:
        return hashlib.sha256(handle.read()).hexdigest()


def _json(path):
    with open(path, encoding="utf-8") as handle:
        return json.load(handle)


def _pointer(document, pointer):
    node = document
    for segment in pointer.lstrip("/").split("/"):
        node = node[segment.replace("~1", "/").replace("~0", "~")]
    return node


def _directories():
    return sorted(name for name in os.listdir(_CONTRACTS)
                  if os.path.isfile(os.path.join(_CONTRACTS, name, "scope.json")))


def _contract(slug):
    return os.path.join(_CONTRACTS, slug, _json(os.path.join(_CONTRACTS, slug, "scope.json"))["contract"])


def _sidecar(slug):
    stem = os.path.splitext(_contract(slug))[0]
    return _json(stem + ".provenance.json")


class VendoredContractTests(unittest.TestCase):
    def test_ShouldHoldTheFiveContracts_WhenTheTreeIsRead(self):
        self.assertEqual(_directories(), sorted(_PINS))
        for slug in _PINS:
            with self.subTest(slug=slug):
                for name in ("LICENSE", "normalized.json", "scope.json"):
                    self.assertTrue(os.path.isfile(os.path.join(_CONTRACTS, slug, name)), name)
                self.assertTrue(os.path.isfile(_contract(slug)))
        for name in ("README.md", "message-inventory.json", "coverage-exclusions.json"):
            self.assertTrue(os.path.isfile(os.path.join(_CONTRACTS, name)), name)

    def test_ShouldRegenerateEachNormalizedForm_ByteForByte(self):
        for slug in _PINS:
            with self.subTest(slug=slug):
                with open(os.path.join(_CONTRACTS, slug, "normalized.json"), encoding="utf-8") as handle:
                    checked_in = handle.read()
                self.assertEqual(NORMALIZE.normalize_file(_contract(slug)), checked_in,
                                 f"contracts/{slug}/normalized.json is stale; regenerate it with "
                                 f"scripts/normalize-contract.py")

    def test_ShouldPinTheCommitsTheFencesCite_WhenASidecarIsRead(self):
        for slug, commit in _PINS.items():
            with self.subTest(slug=slug):
                sidecar = _sidecar(slug)
                self.assertEqual(sidecar["spec_commit"], commit)
                self.assertEqual(sidecar["provider"], slug)
                self.assertIn(commit, sidecar["spec_url"])

    def test_ShouldMatchTheRecordedHashes_WhenTheBytesAreRead(self):
        for slug in _PINS:
            with self.subTest(slug=slug):
                sidecar = _sidecar(slug)
                self.assertEqual(_sha256(os.path.join(_CONTRACTS, slug, "LICENSE")), sidecar["license_sha256"])
                if slug != "openai":
                    self.assertEqual(_sha256(_contract(slug)), sidecar["spec_sha256"])

    def test_ShouldNameTheExtractorRevision_WhenTheOpenAiExtractIsVendored(self):
        extract = _sidecar("openai")["extract"]
        self.assertEqual(extract["script"], "scripts/extract-openai-subtree.py")
        self.assertEqual(extract["script_sha256"], _sha256(os.path.join(_SCRIPTS, "extract-openai-subtree.py")),
                         "the extractor changed: re-extract contracts/openai/openapi-realtime.json from the pinned "
                         "openapi.yaml and record the new script hash")
        self.assertEqual(tuple(extract["roots"]), EXTRACT.ROOTS)
        self.assertEqual(extract["output_sha256"], _sha256(_contract("openai")))
        self.assertEqual(extract["schemas_kept"], len(_json(_contract("openai"))["components"]["schemas"]))
        self.assertIn("modified", _sidecar("openai")["changes"])

    def test_ShouldCarryTheCcByCreditAndChangeIndication_WhenTheDeepgramContractIsVendored(self):
        sidecar = _sidecar("deepgram")
        self.assertEqual(sidecar["spec_license"], "CC-BY-4.0")
        for fragment in ("Deepgram", _PINS["deepgram"], "https://github.com/deepgram/deepgram-api-specs",
                         "https://creativecommons.org/licenses/by/4.0/"):
            self.assertIn(fragment, sidecar["attribution"])
        self.assertTrue(sidecar["changes"].startswith("unmodified"))
        self.assertIn("normalized.json", sidecar["changes"])

    def test_ShouldKeepEveryWireMemberNamedLikeAnAnnotation_WhenNormalized(self):
        for slug, pointer, member in _CENSUS:
            with self.subTest(member=member):
                normalized = _json(os.path.join(_CONTRACTS, slug, "normalized.json"))
                self.assertEqual(_pointer(normalized, pointer).get("type"), "string", member)


if __name__ == "__main__":
    unittest.main()
