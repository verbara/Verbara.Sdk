"""Unit tests for extract-openai-subtree.py (the part of OpenAI's published OpenAPI the SDK models).

OpenAI publishes one document of several megabytes for every API it offers. The SDK speaks two
surfaces of it: the Realtime socket and the transcription response. The extractor keeps the schemas
reachable from a fixed set of roots, byte-for-byte as published apart from the JSON encoding, so a
change anywhere else in the document never reaches the vendored copy or the drift diff.
"""
import importlib.util
import json
import os
import subprocess
import sys
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "extract-openai-subtree.py")


def _load_module():
    spec = importlib.util.spec_from_file_location("extract_openai_subtree", _SCRIPT)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


EXTRACT = _load_module()


def _document(extra_schemas=None):
    schemas = {
        "RealtimeServerEvent": {"discriminator": {"propertyName": "type"}, "anyOf": [
            {"$ref": "#/components/schemas/RealtimeServerEventError"}]},
        "RealtimeServerEventError": {"type": "object", "description": "Returned on error.",
                                     "properties": {"type": {"const": "error"},
                                                    "error": {"$ref": "#/components/schemas/RealtimeError"}},
                                     "required": ["type", "error"]},
        "RealtimeError": {"type": "object", "properties": {
            "message": {"type": "string"},
            "nested": {"items": {"$ref": "#/components/schemas/RealtimeError"}}}},
        "RealtimeClientEvent": {"anyOf": [{"$ref": "#/components/schemas/RealtimeClientEventSessionUpdate"}]},
        "RealtimeClientEventSessionUpdate": {"type": "object", "properties": {
            "type": {"const": "session.update"},
            "session": {"$ref": "#/components/schemas/RealtimeSession"}}},
        "RealtimeSession": {"type": "object", "properties": {"tools": {"type": "array", "items": {
            "$ref": "#/components/schemas/RealtimeFunctionTool"}}}},
        "RealtimeFunctionTool": {"type": "object", "properties": {"description": {"type": "string"}}},
        "CreateTranscriptionResponseJson": {"type": "object", "properties": {"text": {"type": "string"}},
                                            "required": ["text"]},
        "Unrelated": {"type": "object", "properties": {"x": {"type": "string"}}},
    }
    schemas.update(extra_schemas or {})
    return {
        "openapi": "3.1.0",
        "info": {"title": "OpenAI API", "version": "2.3.0", "description": "long prose",
                 "license": {"name": "MIT"}},
        "paths": {"/audio/transcriptions": {"post": {"operationId": "createTranscription"}}},
        "components": {"schemas": schemas},
    }


class ExtractTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)

    def write(self, document, name="openapi.json"):
        target = os.path.join(self._tmp.name, name)
        with open(target, "w", encoding="utf-8") as handle:
            json.dump(document, handle)
        return target

    def test_ShouldKeepTheClosureOfTheRoots_WhenOtherSchemasExist(self):
        extract = json.loads(EXTRACT.extract_file(self.write(_document())))
        self.assertEqual(sorted(extract["components"]["schemas"]), [
            "CreateTranscriptionResponseJson", "RealtimeClientEvent", "RealtimeClientEventSessionUpdate",
            "RealtimeError", "RealtimeFunctionTool", "RealtimeServerEvent", "RealtimeServerEventError",
            "RealtimeSession"])

    def test_ShouldKeepEachSchemaVerbatim_WhenItIsExtracted(self):
        document = _document()
        extract = json.loads(EXTRACT.extract_file(self.write(document)))
        for name, schema in extract["components"]["schemas"].items():
            with self.subTest(name=name):
                self.assertEqual(schema, document["components"]["schemas"][name])

    def test_ShouldKeepTheHeaderAndDropPaths_WhenExtracting(self):
        extract = json.loads(EXTRACT.extract_file(self.write(_document())))
        self.assertEqual(extract["openapi"], "3.1.0")
        self.assertEqual(extract["info"], _document()["info"])
        self.assertNotIn("paths", extract)

    def test_ShouldNameTheFixedRoots_WhenTheConstantIsRead(self):
        self.assertEqual(EXTRACT.ROOTS, ("CreateTranscriptionResponseJson", "RealtimeClientEvent",
                                         "RealtimeServerEvent"))

    def test_ShouldFail_WhenARootIsMissing(self):
        document = _document()
        del document["components"]["schemas"]["RealtimeServerEvent"]
        with self.assertRaises(EXTRACT.ExtractError) as raised:
            EXTRACT.extract_file(self.write(document))
        self.assertIn("RealtimeServerEvent", str(raised.exception))

    def test_ShouldFail_WhenAReferencedSchemaIsMissing(self):
        document = _document()
        del document["components"]["schemas"]["RealtimeError"]
        with self.assertRaises(EXTRACT.ExtractError) as raised:
            EXTRACT.extract_file(self.write(document))
        self.assertIn("RealtimeError", str(raised.exception))

    def test_ShouldFail_WhenAReferenceLeavesComponentsSchemas(self):
        document = _document({"RealtimeFunctionTool": {"$ref": "#/paths/~1audio~1transcriptions"}})
        with self.assertRaises(EXTRACT.ExtractError):
            EXTRACT.extract_file(self.write(document))

    def test_ShouldBeByteIdentical_WhenRunTwiceOrThroughTheCommandLine(self):
        path = self.write(_document())
        first = EXTRACT.extract_file(path)
        self.assertEqual(first, EXTRACT.extract_file(path))
        out = os.path.join(self._tmp.name, "extract.json")
        result = subprocess.run([sys.executable, _SCRIPT, path, "-o", out], capture_output=True,
                                text=True, check=False)
        self.assertEqual(result.returncode, 0, result.stderr)
        with open(out, encoding="utf-8") as handle:
            self.assertEqual(handle.read(), first)

    def test_ShouldReadYaml_WhenTheInputIsTheUpstreamYaml(self):
        target = os.path.join(self._tmp.name, "openapi.yaml")
        with open(target, "w", encoding="utf-8") as handle:
            handle.write("openapi: 3.1.0\ninfo: {title: T, version: '1', license: {name: MIT}}\n"
                         "components:\n  schemas:\n"
                         "    RealtimeServerEvent: {anyOf: []}\n"
                         "    RealtimeClientEvent: {anyOf: []}\n"
                         "    CreateTranscriptionResponseJson:\n"
                         "      type: object\n      properties: {created: {default: 2025-01-01}}\n")
        extract = json.loads(EXTRACT.extract_file(target))
        self.assertEqual(
            extract["components"]["schemas"]["CreateTranscriptionResponseJson"]["properties"]["created"],
            {"default": "2025-01-01"})

    def test_ShouldExitTwo_WhenTheInputCannotBeRead(self):
        result = subprocess.run([sys.executable, _SCRIPT, os.path.join(self._tmp.name, "absent.json")],
                                capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 2)


if __name__ == "__main__":
    unittest.main()
