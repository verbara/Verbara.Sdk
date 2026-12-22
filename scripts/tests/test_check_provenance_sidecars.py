"""Unit tests for check-provenance-sidecars.py (the provenance sidecar validator).

Builds temporary repository trees and runs the script as a subprocess, plus a
few in-process cases for the built-in canary. Stdlib unittest only -- no pip
dependencies, matching the other guard-script tests.
"""
import contextlib
import copy
import io
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "check-provenance-sidecars.py")
_REPO_ROOT = os.path.abspath(os.path.join(_HERE, os.pardir, os.pardir))

_VOICEAI = os.path.join("Tests", "Verbara.Sdk.VoiceAi.Stt.Tests", "Recordings")
_AGI = os.path.join("Tests", "Verbara.Sdk.Agi.Tests", "Recordings")
_AMI = os.path.join("Tests", "Verbara.Sdk.Sessions.FunctionalTests", "Recordings")

_COMMIT = "0ccc6f46a1b2c3d4e5f60718293a4b5c6d7e8f90"

# The three spellings of an omission the validator must reject.
_ABSENT_VALUES = (None, "", "   ")

_MIT_TEXT = (
    "MIT License\n\nCopyright (c) 2026 Example Vendor\n\n"
    "Permission is hereby granted, free of charge, to any person obtaining a copy\n"
    "of this software and associated documentation files (the \"Software\"), to deal\n"
    "in the Software without restriction.\n\n"
    "The above copyright notice and this permission notice shall be included in all\n"
    "copies or substantial portions of the Software.\n")
_APACHE_TEXT = (
    "\n                                 Apache License\n"
    "                           Version 2.0, January 2004\n"
    "                        http://www.apache.org/licenses/\n")
_CC_BY_TEXT = (
    "Attribution 4.0 International\n\n"
    "https://creativecommons.org/licenses/by/4.0/legalcode\n")


def _load_module():
    spec = importlib.util.spec_from_file_location("check_provenance_sidecars", _SCRIPT)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _recorded():
    return {
        "schema": "verbara.recording-provenance/1",
        "class": "recorded",
        "provider": "openai-whisper",
        "product": "Example product",
        "endpoint": "POST https://api.example.test/v1/audio",
        "api_version": "v1",
        "captured_utc": "2026-08-02",
        "source_audio": {
            "origin": "synthetic",
            "description": "Generated locally.",
            "license": "n/a",
        },
        "redaction": {"applied": [], "notes": "Nothing to redact."},
        "terms": {
            "verdict": "permitted",
            "basis": "the recording guide, section 7",
            "checked_utc": "2026-08-02",
        },
    }


def _synthetic():
    sidecar = _recorded()
    sidecar["class"] = "synthetic"
    sidecar["terms"]["verdict"] = "not-applicable"
    sidecar["source_schema"] = {
        "url": "https://docs.example.test/streaming",
        "revision": "undated",
        "read_utc": "2026-08-14",
        "method": "Field set read from the page; no example text copied.",
    }
    return sidecar


def _spec_derived(license_id="MIT"):
    sidecar = _recorded()
    sidecar["class"] = "spec-derived"
    sidecar["terms"]["verdict"] = "not-applicable"
    sidecar["spec_source"] = "https://github.com/example/specs"
    sidecar["spec_commit"] = _COMMIT
    sidecar["spec_license"] = license_id
    return sidecar


def _contract_sidecar(license_id="MIT", license_file="LICENSE"):
    return {
        "schema": "verbara.contract-provenance/1",
        "provider": "example",
        "spec_source": "https://github.com/example/specs",
        "spec_commit": _COMMIT,
        "spec_path": "asyncapi.yml",
        "spec_license": license_id,
        "license_file": license_file,
    }


class CheckProvenanceSidecarsTests(unittest.TestCase):
    def setUp(self):
        self._root = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self._root, ignore_errors=True)

    # -- helpers -------------------------------------------------------------

    def _write(self, relative, content):
        target = os.path.join(self._root, relative)
        os.makedirs(os.path.dirname(target), exist_ok=True)
        if isinstance(content, (dict, list)):
            content = json.dumps(content, indent=2) + "\n"
        mode = "wb" if isinstance(content, bytes) else "w"
        kwargs = {} if isinstance(content, bytes) else {"encoding": "utf-8"}
        with open(target, mode, **kwargs) as handle:
            handle.write(content)
        return target

    def _capture(self, tree, provider, stem, sidecar, ext=".json"):
        directory = os.path.join(tree, provider)
        self._write(os.path.join(directory, stem + ext), '{"type": "Results"}\n')
        if sidecar is not None:
            self._write(os.path.join(directory, stem + ".provenance.json"), sidecar)

    def _contract(self, slug="example", sidecar=None, license_text=_MIT_TEXT,
                  contract_name="asyncapi.yml"):
        directory = os.path.join("contracts", slug)
        self._write(os.path.join(directory, contract_name), "asyncapi: 2.6.0\n")
        if license_text is not None:
            self._write(os.path.join(directory, "LICENSE"), license_text)
        if sidecar is not None:
            stem = os.path.splitext(contract_name)[0]
            self._write(os.path.join(directory, stem + ".provenance.json"), sidecar)

    def _run(self, root=None):
        return subprocess.run(
            [sys.executable, _SCRIPT, root or self._root],
            capture_output=True, text=True,
        )

    def _assert_passes(self, result):
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("Provenance sidecars OK.", result.stdout)

    def _assert_fails(self, result, *fragments):
        output = result.stdout + result.stderr
        self.assertNotEqual(result.returncode, 0, output)
        for fragment in fragments:
            self.assertIn(fragment, output)

    # -- recording trees -----------------------------------------------------

    def test_ShouldPass_WhenNothingIsInScope(self):
        result = self._run()
        self._assert_passes(result)
        self.assertIn("nothing to check", result.stdout)

    def test_ShouldPass_WhenEveryCaptureHasAValidSidecar(self):
        self._capture(_VOICEAI, "openai-whisper", "transcribe", _recorded())
        self._capture(_VOICEAI, "assemblyai-stt", "begin-frame", _synthetic())
        self._capture(_VOICEAI, "deepgram-stt", "results-frame", _spec_derived())
        self._write(os.path.join(_VOICEAI, "README.md"), "Pointer to the guide.\n")
        result = self._run()
        self._assert_passes(result)
        self.assertIn("3 capture(s)", result.stdout)

    def test_ShouldFail_WhenACaptureHasNoSidecar(self):
        self._capture(_VOICEAI, "openai-whisper", "transcribe", None)
        self._assert_fails(self._run(), "transcribe.json", "no provenance sidecar")

    def test_ShouldFail_WhenABinaryCaptureHasNoSidecar(self):
        directory = os.path.join(_VOICEAI, "azure-tts")
        self._write(os.path.join(directory, "synthesize.raw"), b"\x00\x01\x02")
        self._assert_fails(self._run(), "synthesize.raw", "no provenance sidecar")

    def test_ShouldFail_WhenASidecarDoesNotParse(self):
        self._capture(_VOICEAI, "openai-whisper", "transcribe", "{not json\n")
        self._assert_fails(self._run(), "transcribe.provenance.json", "does not parse")

    def test_ShouldFail_WhenASidecarIsNotAnObject(self):
        self._capture(_VOICEAI, "openai-whisper", "transcribe", ["recorded"])
        self._assert_fails(self._run(), "transcribe.provenance.json", "JSON object")

    def test_ShouldFail_WhenTheSchemaIsUnknown(self):
        sidecar = _recorded()
        sidecar["schema"] = "verbara.recording-provenance/9"
        self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
        self._assert_fails(self._run(), "schema")

    def test_ShouldFail_WhenTheClassIsUnknown(self):
        sidecar = _recorded()
        sidecar["class"] = "documentation-derived"
        self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
        self._assert_fails(self._run(), "class", "documentation-derived")

    def test_ShouldFail_WhenARecordedSidecarMissesARequiredKey(self):
        for key in ("schema", "class", "provider", "product", "endpoint",
                    "api_version", "captured_utc", "source_audio", "redaction",
                    "terms"):
            with self.subTest(key=key):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                sidecar = _recorded()
                del sidecar[key]
                self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
                self._assert_fails(self._run(), key)

    def test_ShouldFail_WhenANestedRequiredKeyIsMissing(self):
        cases = (("source_audio", "license"), ("redaction", "applied"),
                 ("terms", "verdict"), ("terms", "checked_utc"))
        for parent, key in cases:
            with self.subTest(key=f"{parent}.{key}"):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                sidecar = _recorded()
                del sidecar[parent][key]
                self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
                self._assert_fails(self._run(), f"{parent}.{key}")

    def test_ShouldFail_WhenPublicDomainSourceAudioHasNoUrl(self):
        sidecar = _recorded()
        sidecar["source_audio"]["origin"] = "public-domain"
        self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
        self._assert_fails(self._run(), "source_audio.url")

    def test_ShouldFail_WhenADocumentationDerivedSyntheticHasNoSourceSchema(self):
        sidecar = _synthetic()
        del sidecar["source_schema"]
        self._capture(_VOICEAI, "assemblyai-stt", "begin-frame", sidecar)
        self._assert_fails(self._run(), "source_schema")

    def test_ShouldFail_WhenASourceSchemaKeyIsMissing(self):
        sidecar = _synthetic()
        del sidecar["source_schema"]["revision"]
        self._capture(_VOICEAI, "assemblyai-stt", "begin-frame", sidecar)
        self._assert_fails(self._run(), "source_schema.revision")

    def test_ShouldFail_WhenASpecDerivedSidecarMissesASpecKey(self):
        for key in ("spec_source", "spec_commit", "spec_license"):
            with self.subTest(key=key):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                sidecar = _spec_derived()
                del sidecar[key]
                self._capture(_VOICEAI, "deepgram-stt", "results-frame", sidecar)
                self._assert_fails(self._run(), key)

    def test_ShouldFail_WhenASpecCommitIsNotACommitHash(self):
        sidecar = _spec_derived()
        sidecar["spec_commit"] = "main"
        self._capture(_VOICEAI, "deepgram-stt", "results-frame", sidecar)
        self._assert_fails(self._run(), "spec_commit")

    def test_ShouldFail_WhenASpecDerivedSidecarRecordsASpecKeyAsNullOrEmpty(self):
        for key in ("spec_source", "spec_commit", "spec_license"):
            for value in (None, "", 5):
                with self.subTest(key=key, value=value):
                    shutil.rmtree(self._root, ignore_errors=True)
                    os.makedirs(self._root)
                    sidecar = _spec_derived()
                    sidecar[key] = value
                    self._capture(_VOICEAI, "deepgram-stt", "results-frame", sidecar)
                    self._assert_fails(self._run(), key)

    def test_ShouldFail_WhenASpecDerivedSidecarRecordsEverySpecKeyAsNull(self):
        sidecar = _spec_derived()
        for key in ("spec_source", "spec_commit", "spec_license"):
            sidecar[key] = None
        self._capture(_VOICEAI, "deepgram-stt", "results-frame", sidecar)
        self._assert_fails(self._run(), "spec_source", "spec_commit", "spec_license")

    def test_ShouldFail_WhenASpecDerivedSidecarClaimsATermsVerdictOnOutput(self):
        sidecar = _spec_derived()
        sidecar["terms"]["verdict"] = "permitted"
        self._capture(_VOICEAI, "deepgram-stt", "results-frame", sidecar)
        self._assert_fails(self._run(), "terms.verdict", "not-applicable")

    def test_ShouldFail_WhenARequiredRecordingKeyIsNullOrEmpty(self):
        for key in ("provider", "schema", "captured_utc"):
            for value in (None, ""):
                with self.subTest(key=key, value=value):
                    shutil.rmtree(self._root, ignore_errors=True)
                    os.makedirs(self._root)
                    sidecar = _recorded()
                    sidecar[key] = value
                    self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
                    self._assert_fails(self._run(), key)

    def test_ShouldFail_WhenANestedRequiredKeyIsNullOrEmpty(self):
        cases = (("source_audio", "license"), ("redaction", "notes"),
                 ("redaction", "applied"), ("terms", "verdict"), ("terms", "basis"),
                 ("terms", "checked_utc"))
        for parent, key in cases:
            for value in _ABSENT_VALUES:
                if key == "applied" and value is not None:
                    continue
                with self.subTest(key=f"{parent}.{key}", value=value):
                    shutil.rmtree(self._root, ignore_errors=True)
                    os.makedirs(self._root)
                    sidecar = _recorded()
                    sidecar[parent][key] = value
                    self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
                    self._assert_fails(self._run(), f"{parent}.{key}")

    def test_ShouldFail_WhenPublicDomainSourceAudioRecordsTheUrlAsNullOrEmpty(self):
        for value in _ABSENT_VALUES:
            with self.subTest(value=value):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                sidecar = _recorded()
                sidecar["source_audio"]["origin"] = "public-domain"
                sidecar["source_audio"]["url"] = value
                self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
                self._assert_fails(self._run(), "source_audio.url")

    def test_ShouldPass_WhenPublicDomainSourceAudioCarriesAUrl(self):
        sidecar = _recorded()
        sidecar["source_audio"]["origin"] = "public-domain"
        sidecar["source_audio"]["url"] = "https://archive.example.test/clip.wav"
        self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
        self._assert_passes(self._run())

    def test_ShouldFail_WhenASourceSchemaKeyIsNullOrEmpty(self):
        for key in ("url", "revision", "read_utc", "method"):
            for value in _ABSENT_VALUES:
                with self.subTest(key=key, value=value):
                    shutil.rmtree(self._root, ignore_errors=True)
                    os.makedirs(self._root)
                    sidecar = _synthetic()
                    sidecar["source_schema"][key] = value
                    self._capture(_VOICEAI, "assemblyai-stt", "begin-frame", sidecar)
                    self._assert_fails(self._run(), f"source_schema.{key}")

    def test_ShouldPass_WhenTheRedactionListIsEmpty(self):
        sidecar = _recorded()
        sidecar["redaction"]["applied"] = []
        self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
        self._assert_passes(self._run())

    def test_ShouldFail_WhenACcBySpecDerivedSidecarHasNoAttributionOrChanges(self):
        for key in ("attribution", "changes"):
            with self.subTest(key=key):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                sidecar = _spec_derived("CC-BY-4.0")
                sidecar["attribution"] = "Example Vendor, source at the pin, CC-BY-4.0"
                sidecar["changes"] = "derived: field set and optionality, values authored locally"
                del sidecar[key]
                self._capture(_VOICEAI, "deepgram-stt", "results-frame", sidecar)
                self._assert_fails(self._run(), key)

    def test_ShouldFail_WhenACcBySpecDerivedSidecarRecordsAttributionOrChangesAsNullOrEmpty(self):
        for key in ("attribution", "changes"):
            for value in _ABSENT_VALUES:
                with self.subTest(key=key, value=value):
                    shutil.rmtree(self._root, ignore_errors=True)
                    os.makedirs(self._root)
                    sidecar = _spec_derived("CC-BY-4.0")
                    sidecar["attribution"] = "Example Vendor, source at the pin, CC-BY-4.0"
                    sidecar["changes"] = "derived: field set and optionality, values authored locally"
                    sidecar[key] = value
                    self._capture(_VOICEAI, "deepgram-stt", "results-frame", sidecar)
                    self._assert_fails(self._run(), f"`{key}` is required", "CC-BY-4.0")

    def test_ShouldPass_WhenACcBySpecDerivedSidecarCarriesAttributionAndChanges(self):
        sidecar = _spec_derived("CC-BY-4.0")
        sidecar["attribution"] = "Example Vendor, source at the pin, CC-BY-4.0"
        sidecar["changes"] = "derived: field set and optionality, values authored locally"
        self._capture(_VOICEAI, "deepgram-stt", "results-frame", sidecar)
        self._assert_passes(self._run())

    def test_ShouldFail_WhenASpecKeyAppearsOutsideTheSpecDerivedClass(self):
        for make in (_recorded, _synthetic):
            with self.subTest(sidecar_class=make()["class"]):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                sidecar = make()
                sidecar["spec_commit"] = _COMMIT
                self._capture(_VOICEAI, "openai-whisper", "transcribe", sidecar)
                self._assert_fails(self._run(), "spec_commit", "spec-derived")

    def test_ShouldIgnoreBuildOutput_WhenACaptureSitsUnderBinOrObj(self):
        self._capture(os.path.join("Tests", "X.Tests", "bin", "Debug", "Recordings"),
                      "openai-whisper", "transcribe", None)
        self._capture(os.path.join("Tests", "X.Tests", "obj", "Recordings"),
                      "openai-whisper", "transcribe", None)
        self._assert_passes(self._run())

    # -- the by-name exclusion ------------------------------------------------

    def test_ShouldPass_WhenTheAgiAndAmiTreesHaveNoSidecars(self):
        self._write(os.path.join(_AGI, "agi-exec-reply", "get-data.txt"), "200 result=1\n")
        self._write(os.path.join(_AMI, "asterisk-ami", "originate.txt"), "Response: Success\n")
        result = self._run()
        self._assert_passes(result)
        self.assertIn("excluded by name", result.stdout)

    def test_ShouldFail_WhenTheSameTreeSitsUnderAnUnlistedName(self):
        for tree in (os.path.join("Tests", "Verbara.Sdk.Agi.Tests.Copy", "Recordings"),
                     os.path.join("Tests", "Verbara.Sdk.Agi.Tests", "Nested", "Recordings"),
                     os.path.join("Tests", "Verbara.Sdk.Agi.FunctionalTests", "Recordings")):
            with self.subTest(tree=tree):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                self._write(os.path.join(tree, "agi-exec-reply", "get-data.txt"),
                            "200 result=1\n")
                self._assert_fails(self._run(), "get-data.txt", "no provenance sidecar")

    def test_ShouldFail_WhenTheExcludedProjectNameSitsUnderAnotherParent(self):
        for tree in (os.path.join("Examples", "Verbara.Sdk.Agi.Tests", "Recordings"),
                     os.path.join("Tests", "Sub", "Verbara.Sdk.Agi.Tests", "Recordings"),
                     os.path.join("Examples", "Verbara.Sdk.Sessions.FunctionalTests",
                                  "Recordings")):
            with self.subTest(tree=tree):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                self._write(os.path.join(tree, "agi-exec-reply", "get-data.txt"),
                            "200 result=1\n")
                self._assert_fails(self._run(), "get-data.txt", "no provenance sidecar")

    def test_ShouldFail_WhenANewRecordingTreeOutsideVoiceAiLacksASidecar(self):
        tree = os.path.join("Tests", "Verbara.Sdk.Ari.Tests", "Recordings")
        self._capture(tree, "asterisk-ari", "channel-created", None)
        self._assert_fails(self._run(), "channel-created.json", "no provenance sidecar")

    # -- vendored contracts ---------------------------------------------------

    def test_ShouldPass_WhenAContractCarriesAMatchingSidecar(self):
        self._contract(sidecar=_contract_sidecar())
        self._write(os.path.join("contracts", "example", "normalized.json"), "{}\n")
        self._write(os.path.join("contracts", "example", "scope.json"), "{}\n")
        self._write(os.path.join("contracts", "message-inventory.json"), "{}\n")
        self._write(os.path.join("contracts", "coverage-exclusions.json"), "{}\n")
        self._write(os.path.join("contracts", "required-authority.json"), "{}\n")
        self._write(os.path.join("contracts", "README.md"), "Repository-only.\n")
        result = self._run()
        self._assert_passes(result)
        self.assertIn("1 contract(s)", result.stdout)

    def test_ShouldPass_ForEachRecognisedLicence(self):
        cases = (("MIT", _MIT_TEXT), ("Apache-2.0", _APACHE_TEXT),
                 ("CC-BY-4.0", _CC_BY_TEXT),
                 ("CC-BY-4.0", "https://creativecommons.org/licenses/by/4.0/\n"),
                 ("BSD-3-Clause", "SPDX-License-Identifier: BSD-3-Clause\n"))
        for license_id, text in cases:
            with self.subTest(license=license_id, text=text[:30]):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                sidecar = _contract_sidecar(license_id)
                if license_id.startswith("CC-BY"):
                    sidecar["attribution"] = "Example Vendor, source at the pin"
                    sidecar["changes"] = "unmodified"
                self._contract(sidecar=sidecar, license_text=text)
                self._assert_passes(self._run())

    def test_ShouldPass_WhenAKnownLicenceIsWrappedOrIndentedDifferently(self):
        # Speechmatics publishes MIT as Markdown, wrapped at 65 columns, so a fingerprint phrase
        # spans a line break. Whitespace differences must not hide a licence.
        wrapped = (
            "The MIT License (MIT)\n=====================\n\nCopyright 2025 Example Limited\n\n"
            "Permission is hereby granted, free of charge, to any person\nobtaining a copy of this software.\n\n"
            "The above copyright notice and this\n    permission notice shall be\n"
            "included in all copies or substantial portions of the Software.\n")
        self._contract(sidecar=_contract_sidecar("MIT"), license_text=wrapped)
        self._assert_passes(self._run())

    def test_ShouldFail_WhenAContractHasNoSidecar(self):
        self._contract(sidecar=None)
        self._assert_fails(self._run(), "asyncapi.yml", "no provenance sidecar")

    def test_ShouldFail_WhenAContractSidecarOmitsThePinOrTheLicence(self):
        for key in ("spec_source", "spec_commit", "spec_path", "spec_license",
                    "license_file", "provider", "schema"):
            with self.subTest(key=key):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                sidecar = _contract_sidecar()
                del sidecar[key]
                self._contract(sidecar=sidecar)
                self._assert_fails(self._run(), key)

    def test_ShouldFail_WhenAContractSidecarRecordsThePinOrTheLicenceAsNullOrEmpty(self):
        for key in ("spec_source", "spec_commit", "spec_path", "spec_license",
                    "license_file", "provider", "schema"):
            for value in (None, "", "   ", 5):
                with self.subTest(key=key, value=value):
                    shutil.rmtree(self._root, ignore_errors=True)
                    os.makedirs(self._root)
                    sidecar = _contract_sidecar()
                    sidecar[key] = value
                    self._contract(sidecar=sidecar)
                    self._assert_fails(self._run(), key)

    def test_ShouldFail_WhenAContractSidecarRecordsBothThePinAndTheLicenceAsNull(self):
        sidecar = _contract_sidecar()
        sidecar["spec_commit"] = None
        sidecar["spec_license"] = None
        self._contract(sidecar=sidecar)
        self._assert_fails(self._run(), "spec_commit", "spec_license")

    def test_ShouldFail_WhenAContractIsPinnedToABranch(self):
        sidecar = _contract_sidecar()
        sidecar["spec_commit"] = "main"
        self._contract(sidecar=sidecar)
        self._assert_fails(self._run(), "spec_commit", "commit hash")

    def test_ShouldFail_WhenTheSpecLicenceDoesNotMatchTheLicenceFile(self):
        self._contract(sidecar=_contract_sidecar("Apache-2.0"), license_text=_MIT_TEXT)
        self._assert_fails(self._run(), "spec_license", "Apache-2.0", "MIT")

    def test_ShouldFail_WhenTheLicenceFileIsMissing(self):
        self._contract(sidecar=_contract_sidecar(), license_text=None)
        self._assert_fails(self._run(), "license_file", "LICENSE")

    def test_ShouldFail_WhenTheLicenceFileEscapesTheContractDirectory(self):
        self._write("LICENSE", _MIT_TEXT)
        self._contract(sidecar=_contract_sidecar(license_file="../../LICENSE"))
        self._assert_fails(self._run(), "license_file")

    def test_ShouldFail_WhenTheLicenceIsNotRecognised(self):
        self._contract(sidecar=_contract_sidecar(), license_text="All rights reserved.\n")
        self._assert_fails(self._run(), "license_file", "not recognised")

    def test_ShouldFail_WhenTheLicenceFileMatchesTwoLicences(self):
        self._contract(sidecar=_contract_sidecar(), license_text=_MIT_TEXT + _APACHE_TEXT)
        self._assert_fails(self._run(), "license_file", "not recognised")

    def test_ShouldFail_WhenACcByContractHasNoAttributionOrChanges(self):
        for key in ("attribution", "changes"):
            with self.subTest(key=key):
                shutil.rmtree(self._root, ignore_errors=True)
                os.makedirs(self._root)
                sidecar = _contract_sidecar("CC-BY-4.0")
                sidecar["attribution"] = "Example Vendor, source at the pin"
                sidecar["changes"] = "unmodified"
                del sidecar[key]
                self._contract(sidecar=sidecar, license_text=_CC_BY_TEXT)
                self._assert_fails(self._run(), key)

    def test_ShouldFail_WhenACcByContractRecordsAttributionOrChangesAsNullOrEmpty(self):
        for key in ("attribution", "changes"):
            for value in _ABSENT_VALUES:
                with self.subTest(key=key, value=value):
                    shutil.rmtree(self._root, ignore_errors=True)
                    os.makedirs(self._root)
                    sidecar = _contract_sidecar("CC-BY-4.0")
                    sidecar["attribution"] = "Example Vendor, source at the pin"
                    sidecar["changes"] = "unmodified"
                    sidecar[key] = value
                    self._contract(sidecar=sidecar, license_text=_CC_BY_TEXT)
                    self._assert_fails(self._run(), f"`{key}` is required", "CC-BY-4.0")

    def test_ShouldFail_WhenAContractSidecarUsesTheRecordingSchema(self):
        sidecar = copy.deepcopy(_contract_sidecar())
        sidecar["schema"] = "verbara.recording-provenance/1"
        self._contract(sidecar=sidecar)
        self._assert_fails(self._run(), "schema")

    def test_ShouldFail_WhenAnUnlistedFileSitsAtTheContractsRoot(self):
        self._write(os.path.join("contracts", "openapi.yaml"), "openapi: 3.1.0\n")
        self._assert_fails(self._run(), "openapi.yaml", "no provenance sidecar")

    # -- the real tree and the built-in canary ---------------------------------

    def test_ShouldPass_OverTheRepository(self):
        self._assert_passes(self._run(_REPO_ROOT))

    def test_ShouldFailLoudly_WhenTheValidatorIsBrokenIntoVacuity(self):
        module = _load_module()
        module.check_sidecar = lambda *args, **kwargs: []
        captured = io.StringIO()
        with self.assertRaises(SystemExit) as raised, contextlib.redirect_stdout(captured):
            module.self_check()
        self.assertNotEqual(raised.exception.code, 0)
        self.assertIn("self-check FAILED", captured.getvalue())

    def test_ShouldFailLoudly_WhenDiscoveryIsBrokenIntoVacuity(self):
        module = _load_module()
        module.find_recording_dirs = lambda *args, **kwargs: []
        captured = io.StringIO()
        with self.assertRaises(SystemExit) as raised, contextlib.redirect_stdout(captured):
            module.self_check()
        self.assertNotEqual(raised.exception.code, 0)
        self.assertIn("self-check FAILED", captured.getvalue())

    def test_ShouldPassTheSelfCheck_WhenTheValidatorIsIntact(self):
        module = _load_module()
        module.self_check()


if __name__ == "__main__":
    unittest.main()
