#!/usr/bin/env python3
"""Extract the part of OpenAI's published OpenAPI document that the SDK models.

Usage: extract-openai-subtree.py <openapi.yaml|openapi.json> [-o <output>]

OpenAI publishes one OpenAPI document of several megabytes, changed several times a
day, for every API it offers. The SDK speaks two of its surfaces: the Realtime
socket (every client and server event, and the schemas they reference) and the
transcription response. This script keeps the schemas reachable through `$ref`
from the fixed ROOTS, plus the document's `openapi` and `info` header, and nothing
else: no paths, no other schemas. Each kept schema is copied as published; the
only change is the encoding (YAML in, JSON out: sorted keys, two-space indent,
final newline, YAML dates as ISO-8601 strings).

The output is a modification of OpenAI's MIT-licensed file, so the vendored copy's
provenance sidecar records the roots, the source file's SHA-256 and this script's
SHA-256. The drift job extracts the pin and the fetched head with the same script
revision before either is normalized.

It never executes what it reads (PyYAML's safe loader, or stdlib json). Exit codes:
0 = written, 2 = the input cannot be read or a root or reference does not resolve.
"""
import argparse
import datetime
import json
import os
import sys

# The schemas the SDK models, by name under components/schemas. Everything they
# reference is kept with them.
ROOTS = ("CreateTranscriptionResponseJson", "RealtimeClientEvent", "RealtimeServerEvent")

_SCHEMA_REF_PREFIX = "#/components/schemas/"


class ExtractError(Exception):
    """The input cannot be read, or the closure of the roots does not resolve."""


def _plain(value):
    if isinstance(value, dict):
        return {(k if isinstance(k, str) else str(k)): _plain(v) for k, v in value.items()}
    if isinstance(value, list):
        return [_plain(item) for item in value]
    if isinstance(value, (datetime.date, datetime.datetime)):
        return value.isoformat()
    return value


def _load(path):
    try:
        with open(path, encoding="utf-8") as handle:
            text = handle.read()
    except (OSError, UnicodeDecodeError) as exc:
        raise ExtractError(f"{path} cannot be read: {exc}") from exc
    if os.path.splitext(path)[1].lower() == ".json":
        try:
            return json.loads(text)
        except ValueError as exc:
            raise ExtractError(f"{path} cannot be parsed as JSON: {exc}") from exc
    try:
        import yaml  # PyYAML, from the runner image.
    except ImportError as exc:
        raise ExtractError("PyYAML is not importable, so a YAML document cannot be read") from exc
    loader = getattr(yaml, "CSafeLoader", yaml.SafeLoader)
    try:
        return yaml.load(text, Loader=loader)  # nosec B506 -- a SafeLoader; refuses object tags
    except yaml.YAMLError as exc:
        raise ExtractError(f"{path} cannot be parsed as YAML: {exc}") from exc


def _refs(node):
    if isinstance(node, dict):
        for key, value in node.items():
            if key == "$ref" and isinstance(value, str):
                yield value
            else:
                yield from _refs(value)
    elif isinstance(node, list):
        for item in node:
            yield from _refs(item)


def extract_document(document):
    """The extract of an already-parsed OpenAPI document, as a Python object."""
    if not isinstance(document, dict):
        raise ExtractError("an OpenAPI document must be a mapping at its root")
    schemas = (document.get("components") or {}).get("schemas")
    if not isinstance(schemas, dict):
        raise ExtractError("the document has no components/schemas map")
    kept = {}
    pending = [(root, "root") for root in ROOTS]
    while pending:
        name, referrer = pending.pop()
        if name in kept:
            continue
        if name not in schemas:
            raise ExtractError(f"schema '{name}' (referenced from {referrer}) is not in components/schemas")
        kept[name] = schemas[name]
        for ref in _refs(schemas[name]):
            if not ref.startswith(_SCHEMA_REF_PREFIX) or "/" in ref[len(_SCHEMA_REF_PREFIX):]:
                raise ExtractError(f"schema '{name}' references '{ref}', outside components/schemas")
            pending.append((ref[len(_SCHEMA_REF_PREFIX):], name))
    extract = {"components": {"schemas": kept}}
    for key in ("openapi", "info"):
        if key in document:
            extract[key] = document[key]
    return _plain(extract)


def extract_file(path):
    """The extract of the document at `path`, as the text the vendored copy holds."""
    return json.dumps(extract_document(_load(path)), sort_keys=True, indent=2,
                      ensure_ascii=False, allow_nan=False) + "\n"


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("document")
    parser.add_argument("-o", "--output", help="write here instead of standard output")
    args = parser.parse_args(argv)
    try:
        text = extract_file(args.document)
    except ExtractError as exc:
        print(f"::error::extract-openai-subtree: {exc}")
        return 2
    if args.output:
        with open(args.output, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)
    else:
        sys.stdout.write(text)
    return 0


if __name__ == "__main__":
    sys.exit(main())
