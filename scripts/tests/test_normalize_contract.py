"""Unit tests for normalize-contract.py (the normalized form of a vendored provider contract).

The normalized form is what the scope guard reads and what the drift job diffs, so these tests pin
what it keeps and what it strips: documentation annotations go, names never do. Inputs are small
documents in each landed format, written to temporary files and normalized in process and through
the command line. YAML inputs need PyYAML, which the script requires for YAML (stdlib json
otherwise); the tests do not skip without it, so a runner that lacks it fails loudly.
"""
import importlib.util
import json
import os
import subprocess
import sys
import tempfile
import textwrap
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "normalize-contract.py")


def _load_module():
    spec = importlib.util.spec_from_file_location("normalize_contract", _SCRIPT)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


NORMALIZE = _load_module()


class _TempFiles(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)

    def write(self, name, text):
        target = os.path.join(self._tmp.name, name)
        with open(target, "w", encoding="utf-8") as handle:
            handle.write(textwrap.dedent(text))
        return target

    def normalized(self, name, text):
        return json.loads(NORMALIZE.normalize_file(self.write(name, text)))


class GoldenPerFormatTests(_TempFiles):
    """One golden normalized output per landed format."""

    def test_ShouldMatchGolden_WhenInputIsAsyncApi26(self):
        actual = self.normalized("asyncapi.yml", """\
            asyncapi: 2.6.0
            info:
              title: Example
              version: '1'
              description: prose
            channels:
              /v1/speak:
                description: channel prose
                publish:
                  summary: Server messages
                  message:
                    oneOf:
                      - $ref: '#/components/messages/Warning'
            components:
              messages:
                Warning:
                  name: Warning
                  payload:
                    $ref: '#/components/schemas/Warning'
              schemas:
                Warning:
                  type: object
                  title: Warning
                  properties:
                    type:
                      type: string
                      enum: [Warning]
                      description: Message type identifier
                    description:
                      type: string
                      description: A description of the warning
                  required: [type, description]
            """)
        self.assertEqual(actual, {
            "asyncapi": "2.6.0",
            "info": {"version": "1"},
            "channels": {"/v1/speak": {"publish": {"message": {
                "oneOf": [{"$ref": "#/components/messages/Warning"}]}}}},
            "components": {
                "messages": {"Warning": {"name": "Warning",
                                         "payload": {"$ref": "#/components/schemas/Warning"}}},
                "schemas": {"Warning": {
                    "type": "object",
                    "properties": {"type": {"type": "string", "enum": ["Warning"]},
                                   "description": {"type": "string"}},
                    "required": ["type", "description"]}}},
        })

    def test_ShouldMatchGolden_WhenInputIsAsyncApi30(self):
        actual = self.normalized("realtime.yaml", """\
            asyncapi: 3.0.0
            info: {title: RT, version: '2'}
            channels:
              realtime:
                address: /
                title: Realtime transcription
                messages:
                  Error: {$ref: '#/components/messages/Error'}
            operations:
              sendServerMessages:
                action: send
                summary: server to client
                channel: {$ref: '#/channels/realtime'}
                messages:
                  - $ref: '#/channels/realtime/messages/Error'
            components:
              messages:
                Error:
                  summary: An error
                  payload: {$ref: '#/components/schemas/Error'}
                  examples:
                    - payload: {message: Error, reason: bad}
              schemas:
                Error:
                  type: object
                  properties:
                    message: {const: Error}
                    reason: {type: string, example: bad}
                  required: [message, reason]
            """)
        self.assertEqual(actual, {
            "asyncapi": "3.0.0",
            "info": {"version": "2"},
            "channels": {"realtime": {"address": "/", "messages": {
                "Error": {"$ref": "#/components/messages/Error"}}}},
            "operations": {"sendServerMessages": {
                "action": "send", "channel": {"$ref": "#/channels/realtime"},
                "messages": [{"$ref": "#/channels/realtime/messages/Error"}]}},
            "components": {
                "messages": {"Error": {"payload": {"$ref": "#/components/schemas/Error"}}},
                "schemas": {"Error": {"type": "object",
                                      "properties": {"message": {"const": "Error"},
                                                     "reason": {"type": "string"}},
                                      "required": ["message", "reason"]}}},
        })

    def test_ShouldMatchGolden_WhenInputIsTheOpenApiExtract(self):
        actual = self.normalized("openapi-realtime.json", json.dumps({
            "openapi": "3.1.0",
            "info": {"title": "OpenAI API", "version": "2.3.0",
                     "license": {"name": "MIT", "url": "https://github.com/openai/openai-openapi/blob/master/LICENSE"}},
            "components": {"schemas": {
                "RealtimeServerEventError": {
                    "type": "object",
                    "description": "Returned when an error occurs.",
                    "properties": {
                        "type": {"type": "string", "const": "error", "description": "The event type."},
                        "error": {"type": "object", "properties": {
                            "message": {"type": "string", "description": "A human-readable message."},
                            "code": {"anyOf": [{"type": "string"}, {"type": "null"}]}},
                            "required": ["message"]}},
                    "required": ["type", "error"],
                    "x-oaiMeta": {"name": "error", "example": "{}"}}}}}))
        self.assertEqual(actual, {
            "openapi": "3.1.0",
            "info": {"version": "2.3.0", "license": {
                "name": "MIT", "url": "https://github.com/openai/openai-openapi/blob/master/LICENSE"}},
            "components": {"schemas": {"RealtimeServerEventError": {
                "type": "object",
                "properties": {
                    "type": {"type": "string", "const": "error"},
                    "error": {"type": "object", "properties": {
                        "message": {"type": "string"},
                        "code": {"anyOf": [{"type": "string"}, {"type": "null"}]}},
                        "required": ["message"]}},
                "required": ["type", "error"]}}},
        })

    def test_ShouldMatchGolden_WhenInputIsDiscoveryJson(self):
        actual = self.normalized("speech.v1.json", json.dumps({
            "kind": "discovery#restDescription",
            "title": "Cloud Speech-to-Text API",
            "description": "Converts audio to text.",
            "revision": "20251201",
            "resources": {"speech": {"methods": {"recognize": {
                "id": "speech.speech.recognize", "path": "v1/speech:recognize",
                "description": "Performs synchronous speech recognition.",
                "request": {"$ref": "RecognizeRequest"},
                "response": {"$ref": "RecognizeResponse"}}}}},
            "schemas": {"RecognizeResponse": {
                "id": "RecognizeResponse", "type": "object",
                "description": "The only message returned.",
                "properties": {"results": {"type": "array", "items": {"$ref": "SpeechRecognitionResult"},
                                           "description": "Sequential list of results."}}}}}))
        self.assertEqual(actual, {
            "kind": "discovery#restDescription",
            "revision": "20251201",
            "resources": {"speech": {"methods": {"recognize": {
                "id": "speech.speech.recognize", "path": "v1/speech:recognize",
                "request": {"$ref": "RecognizeRequest"},
                "response": {"$ref": "RecognizeResponse"}}}}},
            "schemas": {"RecognizeResponse": {
                "id": "RecognizeResponse", "type": "object",
                "properties": {"results": {"type": "array",
                                           "items": {"$ref": "SpeechRecognitionResult"}}}}},
        })

    def test_ShouldMatchGolden_WhenInputIsOpenApi30Json(self):
        # Azure's inference.json for api-version 2024-02-01 is OpenAPI 3.0.0, not Swagger 2.0.
        actual = self.normalized("inference.json", json.dumps({
            "openapi": "3.0.0",
            "info": {"title": "Azure OpenAI Service API", "description": "prose", "version": "2024-02-01"},
            "servers": [{"url": "{endpoint}/openai", "variables": {"endpoint": {
                "default": "your-resource-name.openai.azure.com", "description": "prose"}}}],
            "paths": {"/deployments/{deployment-id}/audio/transcriptions": {"post": {
                "summary": "Transcribes audio.", "operationId": "Transcriptions_Create",
                "parameters": [{"in": "path", "name": "deployment-id", "required": True,
                                "schema": {"type": "string", "example": "whisper"}}],
                "responses": {"200": {"description": "OK", "content": {"application/json": {"schema": {
                    "oneOf": [{"$ref": "#/components/schemas/audioResponse"}]}}}}}}}},
            "components": {"schemas": {"audioResponse": {
                "title": "Transcription or translation response.", "type": "object",
                "properties": {"text": {"type": "string", "description": "Transcribed text."}},
                "required": ["text"]}}}}))
        self.assertEqual(actual, {
            "openapi": "3.0.0",
            "info": {"version": "2024-02-01"},
            "servers": [{"url": "{endpoint}/openai", "variables": {"endpoint": {
                "default": "your-resource-name.openai.azure.com"}}}],
            "paths": {"/deployments/{deployment-id}/audio/transcriptions": {"post": {
                "operationId": "Transcriptions_Create",
                "parameters": [{"in": "path", "name": "deployment-id", "required": True,
                                "schema": {"type": "string"}}],
                "responses": {"200": {"content": {"application/json": {"schema": {
                    "oneOf": [{"$ref": "#/components/schemas/audioResponse"}]}}}}}}}},
            "components": {"schemas": {"audioResponse": {
                "type": "object", "properties": {"text": {"type": "string"}},
                "required": ["text"]}}},
        })

    def test_ShouldMatchGolden_WhenInputIsSwagger20Json(self):
        actual = self.normalized("inference.json", json.dumps({
            "swagger": "2.0",
            "info": {"title": "Azure OpenAI Service API", "version": "2024-02-01"},
            "paths": {"/deployments/{deployment-id}/audio/transcriptions": {"post": {
                "summary": "Transcribes audio.", "operationId": "Transcriptions_Create",
                "parameters": [{"in": "path", "name": "deployment-id", "required": True,
                                "type": "string", "description": "Deployment id."}],
                "responses": {"200": {"description": "OK",
                                      "schema": {"$ref": "#/definitions/audioResponse"}}},
                "x-ms-examples": {"Create": {"$ref": "./examples/x.json"}}}}},
            "definitions": {"audioResponse": {
                "title": "Transcription or translation response.", "type": "object",
                "properties": {"text": {"type": "string", "description": "Transcribed text."}},
                "required": ["text"]}}}))
        self.assertEqual(actual, {
            "swagger": "2.0",
            "info": {"version": "2024-02-01"},
            "paths": {"/deployments/{deployment-id}/audio/transcriptions": {"post": {
                "operationId": "Transcriptions_Create",
                "parameters": [{"in": "path", "name": "deployment-id", "required": True,
                                "type": "string"}],
                "responses": {"200": {"schema": {"$ref": "#/definitions/audioResponse"}}}}}},
            "definitions": {"audioResponse": {
                "type": "object", "properties": {"text": {"type": "string"}},
                "required": ["text"]}},
        })


class DeterminismTests(_TempFiles):
    _DOC = """\
        asyncapi: 2.6.0
        info: {version: '1', title: T}
        components:
          schemas:
            B: {type: object, properties: {z: {type: string}, a: {type: integer}}}
            A: {type: string}
        """

    def test_ShouldProduceByteIdenticalOutput_WhenRunTwice(self):
        path = self.write("doc.yml", self._DOC)
        self.assertEqual(NORMALIZE.normalize_file(path), NORMALIZE.normalize_file(path))

    def test_ShouldIgnoreKeyOrder_WhenTwoInputsDifferOnlyInOrder(self):
        reordered = """\
            components:
              schemas:
                A: {type: string}
                B: {properties: {a: {type: integer}, z: {type: string}}, type: object}
            info: {title: T, version: '1'}
            asyncapi: 2.6.0
            """
        self.assertEqual(NORMALIZE.normalize_file(self.write("a.yml", self._DOC)),
                         NORMALIZE.normalize_file(self.write("b.yml", reordered)))

    def test_ShouldSortKeysAndEndWithNewline_WhenSerialized(self):
        text = NORMALIZE.normalize_file(self.write("doc.yml", self._DOC))
        self.assertTrue(text.endswith("}\n"))
        self.assertLess(text.index('"A"'), text.index('"B"'))

    def test_ShouldWriteTheSameBytes_WhenRunThroughTheCommandLine(self):
        path = self.write("doc.yml", self._DOC)
        out = os.path.join(self._tmp.name, "out.json")
        result = subprocess.run([sys.executable, _SCRIPT, path, "-o", out],
                                capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 0, result.stderr)
        with open(out, encoding="utf-8") as handle:
            self.assertEqual(handle.read(), NORMALIZE.normalize_file(path))


class AnnotationStripTests(_TempFiles):
    """Each strip-list key goes where it is an annotation, at depth."""

    def _deep(self, key, value):
        return {"openapi": "3.1.0", "components": {"schemas": {"S": {
            "type": "object", "properties": {"p": {"type": "object", "properties": {
                "q": {"type": "string", key: value}}}}}}}}

    def _q(self, document):
        return document["components"]["schemas"]["S"]["properties"]["p"]["properties"]["q"]

    def test_ShouldStripEachAnnotationKey_WhenItSitsInAnnotationPositionAtDepth(self):
        for key, value in (("description", "prose"), ("enumDescriptions", ["prose"]), ("example", "x"),
                           ("examples", ["x"]), ("summary", "prose"), ("title", "Q"),
                           ("x-vendor-meta", {"a": 1})):
            with self.subTest(key=key):
                actual = self.normalized("doc.json", json.dumps(self._deep(key, value)))
                self.assertEqual(self._q(actual), {"type": "string"})

    def test_ShouldListExactlyTheDesignStripKeys_WhenTheConstantIsRead(self):
        self.assertEqual(set(NORMALIZE.STRIP_KEYS),
                         {"description", "enumDescriptions", "example", "examples", "summary", "title"})
        self.assertEqual(NORMALIZE.STRIP_PREFIX, "x-")

    def test_ShouldStripEnumDescriptionsAndKeepTheEnum_WhenInputIsDiscoveryJson(self):
        # Discovery documents each enum value in a parallel `enumDescriptions` array of prose.
        actual = self.normalized("speech.v1.json", json.dumps({
            "kind": "discovery#restDescription",
            "enumDescriptions": ["top-level prose"],
            "schemas": {"RecognitionConfig": {"id": "RecognitionConfig", "type": "object", "properties": {
                "encoding": {"type": "string", "enum": ["ENCODING_UNSPECIFIED", "LINEAR16"],
                             "enumDescriptions": ["Not specified.", "Uncompressed 16-bit samples."]},
                "enumDescriptions": {"type": "string"}}}}}))
        self.assertEqual(actual, {
            "kind": "discovery#restDescription",
            "schemas": {"RecognitionConfig": {"id": "RecognitionConfig", "type": "object", "properties": {
                "encoding": {"type": "string", "enum": ["ENCODING_UNSPECIFIED", "LINEAR16"]},
                "enumDescriptions": {"type": "string"}}}},
        })

    def test_ShouldKeepAnUnlistedKey_WhenItLooksLikeProse(self):
        actual = self.normalized("doc.json", json.dumps(self._deep("format", "uuid")))
        self.assertEqual(self._q(actual), {"type": "string", "format": "uuid"})


class NameCollisionTests(_TempFiles):
    """A strip-list word used as a NAME survives: a by-name strip would delete wire properties named `description`."""

    def test_ShouldKeepAProperty_WhenItIsNamedLikeAnAnnotation(self):
        for name in ("description", "title", "summary", "example", "examples", "x-trace"):
            with self.subTest(name=name):
                actual = self.normalized("doc.json", json.dumps({"components": {"schemas": {"W": {
                    "type": "object",
                    "properties": {name: {"type": "string", "description": "prose"}},
                    "required": [name]}}}}))
                schema = actual["components"]["schemas"]["W"]
                self.assertEqual(schema["properties"], {name: {"type": "string"}})
                self.assertEqual(schema["required"], [name])

    def test_ShouldKeepEveryKey_WhenItSitsInANameIndexedMap(self):
        for container in NORMALIZE.NAME_MAP_KEYS:
            with self.subTest(container=container):
                document = {"root": {container: {
                    "description": {"type": "string", "description": "prose"},
                    "title": {"type": "string"}}}}
                actual = self.normalized("doc.json", json.dumps(document))
                self.assertEqual(actual["root"][container], {
                    "description": {"type": "string"}, "title": {"type": "string"}})

    def test_ShouldListExactlyTheDesignNameMaps_WhenTheConstantIsRead(self):
        self.assertEqual(set(NORMALIZE.NAME_MAP_KEYS), {
            "properties", "patternProperties", "definitions", "$defs", "schemas", "messages",
            "channels", "operations", "paths", "parameters", "headers", "responses", "servers",
            "variables", "securitySchemes", "resources", "methods", "mapping"})

    def test_ShouldKeepADiscriminatorMappingKey_WhenItIsNamedLikeAnAnnotation(self):
        mapping = {"description": "#/components/schemas/D", "title": "#/components/schemas/T",
                   "x-kind": "#/components/schemas/X", "text": "#/components/schemas/Text"}
        actual = self.normalized("doc.json", json.dumps({"components": {"schemas": {"U": {
            "oneOf": [{"$ref": "#/components/schemas/D"}],
            "discriminator": {"propertyName": "type", "mapping": mapping}}}}}))
        self.assertEqual(actual["components"]["schemas"]["U"]["discriminator"],
                         {"propertyName": "type", "mapping": mapping})

    def test_ShouldTreatEveryMapUnderComponentsAsNameIndexed_WhenItIsNotInTheList(self):
        actual = self.normalized("doc.json", json.dumps({"components": {
            "messageTraits": {"summary": {"headers": {"type": "object"}}},
            "examples": {"title": {"value": 1, "summary": "prose"}}}}))
        self.assertEqual(actual["components"], {
            "messageTraits": {"summary": {"headers": {"type": "object"}}},
            "examples": {"title": {"value": 1}}})

    def test_ShouldWalkParametersAsObjects_WhenParametersIsAList(self):
        actual = self.normalized("doc.json", json.dumps({"paths": {"/a": {"get": {
            "parameters": [{"name": "description", "in": "query", "description": "prose"}]}}}}))
        self.assertEqual(actual["paths"]["/a"]["get"]["parameters"],
                         [{"name": "description", "in": "query"}])

    def test_ShouldKeepAnEnumValue_WhenItSpellsAnAnnotationKey(self):
        actual = self.normalized("doc.json", json.dumps({"components": {"schemas": {
            "K": {"type": "string", "enum": ["description", "title"]}}}}))
        self.assertEqual(actual["components"]["schemas"]["K"]["enum"], ["description", "title"])


class YamlTests(_TempFiles):
    def test_ShouldStringifyADate_WhenYamlParsesOne(self):
        actual = self.normalized("doc.yaml", """\
            openapi: 3.1.0
            info: {version: 2025-12-01}
            components:
              schemas:
                D: {type: string, default: 2024-02-01, enum: [2024-02-01T10:00:00Z]}
            """)
        self.assertEqual(actual["info"]["version"], "2025-12-01")
        self.assertEqual(actual["components"]["schemas"]["D"]["default"], "2024-02-01")
        self.assertEqual(actual["components"]["schemas"]["D"]["enum"], ["2024-02-01T10:00:00+00:00"])

    def test_ShouldStringifyNonStringKeys_WhenYamlParsesThem(self):
        actual = self.normalized("doc.yaml", """\
            paths:
              /a:
                get:
                  responses:
                    200: {description: OK}
                    true: {description: odd}
            """)
        self.assertEqual(actual["paths"]["/a"]["get"]["responses"], {"200": {}, "true": {}})

    def test_ShouldRefuse_WhenYamlCarriesATagThatConstructsAnObject(self):
        path = self.write("evil.yaml", """\
            openapi: 3.1.0
            info: !!python/object/apply:os.system ["echo pwned"]
            """)
        with self.assertRaises(NORMALIZE.ContractError):
            NORMALIZE.normalize_file(path)
        result = subprocess.run([sys.executable, _SCRIPT, path], capture_output=True, text=True,
                                check=False)
        self.assertEqual(result.returncode, 2)
        self.assertNotIn("pwned", result.stdout)
        self.assertIn("cannot be parsed", result.stdout + result.stderr)

    def test_ShouldRefuse_WhenTheDocumentIsNotAMapping(self):
        path = self.write("list.yaml", "- a\n- b\n")
        with self.assertRaises(NORMALIZE.ContractError):
            NORMALIZE.normalize_file(path)

    def test_ShouldRefuse_WhenTheExtensionIsUnknown(self):
        path = self.write("doc.proto", "syntax = 'proto3';\n")
        result = subprocess.run([sys.executable, _SCRIPT, path], capture_output=True, text=True,
                                check=False)
        self.assertEqual(result.returncode, 2)
        self.assertIn("unsupported contract format", result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
