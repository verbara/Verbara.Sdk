#!/usr/bin/env python3
"""Write the normalized form of a vendored provider contract.

Usage: normalize-contract.py <contract-file> [-o <output>]

A vendor's published contract (AsyncAPI, OpenAPI, Swagger or Discovery, as YAML or
JSON) is compared through one normalized form, built the same way for the pinned
copy and for a fetched head. The form is a JSON document with sorted keys, two-space
indentation and a final newline, so the same input bytes always give the same
output bytes. contracts/<slug>/normalized.json is this script's output for the
vendored file; a unit test regenerates it and requires byte equality.

What the form drops: documentation annotations -- `description`, `enumDescriptions`
(Discovery's per-value prose), `example`, `examples`, `summary`, `title` and every
`x-*` key -- because a vendor edits prose far more often than structure, and a diff
that fires on prose stops being read. An annotation is dropped only where it IS an
annotation. The keys of a name-indexed map (the values of `properties`, `schemas`,
`messages`, `paths`, a discriminator's `mapping` and the others in NAME_MAP_KEYS,
and every map directly under `components`) are names, never annotations: a wire
property called `description` survives with its schema, so a change to it is still
drift.

What the form converts: YAML dates and timestamps become ISO-8601 strings, and
non-string mapping keys become strings (`200` -> "200", `true` -> "true"), so the
result is plain JSON.

What it never does: execute what it reads. YAML goes through PyYAML's safe loader,
which refuses any tag that would construct an object; JSON through the stdlib. The
head the drift job fetches is untrusted third-party input.

Dependencies: stdlib, plus PyYAML for a YAML input (imported only then). Exit codes:
0 = written, 2 = the input cannot be read, parsed or normalized (never "no drift").
"""
import argparse
import datetime
import json
import os
import sys

# Documentation-only annotation keys. A key is added only together with a test.
# `enumDescriptions` is Google Discovery's per-value prose, parallel to `enum`.
STRIP_KEYS = ("description", "enumDescriptions", "example", "examples", "summary", "title")
STRIP_PREFIX = "x-"

# Keys whose object value is a map from NAMES to objects (or, for a discriminator's
# `mapping`, to reference strings). Its keys are kept; each value is walked again as
# an ordinary object. `parameters` is a name map only when
# it is an object (a list of parameter objects is walked element by element).
NAME_MAP_KEYS = (
    "properties", "patternProperties", "definitions", "$defs", "schemas", "messages",
    "channels", "operations", "paths", "parameters", "headers", "responses", "servers",
    "variables", "securitySchemes", "resources", "methods", "mapping",
)

# Every map directly under this key is a name map, listed or not.
_COMPONENTS = "components"

_JSON_EXTENSIONS = (".json",)
_YAML_EXTENSIONS = (".yml", ".yaml")


class ContractError(Exception):
    """The input cannot be read, parsed or normalized."""


def _key(key):
    if isinstance(key, bool):
        return "true" if key else "false"
    if isinstance(key, (datetime.date, datetime.datetime)):
        return key.isoformat()
    if key is None:
        return "null"
    return str(key)


def _scalar(value):
    if isinstance(value, (datetime.date, datetime.datetime)):
        return value.isoformat()
    if isinstance(value, float) and (value != value or value in (float("inf"), float("-inf"))):
        raise ContractError(f"non-finite number {value!r} has no JSON form")
    if value is None or isinstance(value, (bool, int, float, str)):
        return value
    raise ContractError(f"unsupported value of type {type(value).__name__}")


def _is_annotation(key):
    return key in STRIP_KEYS or key.startswith(STRIP_PREFIX)


def _walk_name_map(mapping):
    return {_key(name): _walk(value) for name, value in mapping.items()}


def _walk_object(mapping):
    result = {}
    for raw_key, value in mapping.items():
        key = _key(raw_key)
        if _is_annotation(key):
            continue
        if isinstance(value, dict) and key == _COMPONENTS:
            result[key] = {_key(k): (_walk_name_map(v) if isinstance(v, dict) else _walk(v))
                           for k, v in value.items()}
        elif isinstance(value, dict) and key in NAME_MAP_KEYS:
            result[key] = _walk_name_map(value)
        else:
            result[key] = _walk(value)
    return result


def _walk(value):
    if isinstance(value, dict):
        return _walk_object(value)
    if isinstance(value, list):
        return [_walk(item) for item in value]
    return _scalar(value)


def _load(path):
    extension = os.path.splitext(path)[1].lower()
    if extension not in _JSON_EXTENSIONS + _YAML_EXTENSIONS:
        raise ContractError(f"unsupported contract format '{extension}' (expected JSON or YAML)")
    try:
        with open(path, encoding="utf-8") as handle:
            text = handle.read()
    except (OSError, UnicodeDecodeError) as exc:
        raise ContractError(f"{path} cannot be read: {exc}") from exc
    if extension in _JSON_EXTENSIONS:
        try:
            return json.loads(text)
        except ValueError as exc:
            raise ContractError(f"{path} cannot be parsed as JSON: {exc}") from exc
    try:
        import yaml  # PyYAML, from the runner image; only YAML inputs need it.
    except ImportError as exc:
        raise ContractError("PyYAML is not importable, so a YAML contract cannot be read") from exc
    loader = getattr(yaml, "CSafeLoader", yaml.SafeLoader)
    try:
        return yaml.load(text, Loader=loader)  # nosec B506 -- a SafeLoader; refuses object tags
    except yaml.YAMLError as exc:
        raise ContractError(f"{path} cannot be parsed as YAML: {exc}") from exc


def normalize_document(document):
    """The normalized form of an already-parsed document, as a Python object."""
    if not isinstance(document, dict):
        raise ContractError("a contract document must be a mapping at its root")
    return _walk(document)


def dumps(document):
    """The canonical serialization: sorted keys, two-space indent, final newline."""
    return json.dumps(document, sort_keys=True, indent=2, ensure_ascii=False, allow_nan=False) + "\n"


def normalize_file(path):
    """The normalized form of the contract at `path`, as the text normalized.json holds."""
    return dumps(normalize_document(_load(path)))


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("contract")
    parser.add_argument("-o", "--output", help="write here instead of standard output")
    args = parser.parse_args(argv)
    try:
        text = normalize_file(args.contract)
    except ContractError as exc:
        print(f"::error::normalize-contract: {exc}")
        return 2
    if args.output:
        with open(args.output, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)
    else:
        sys.stdout.write(text)
    return 0


if __name__ == "__main__":
    sys.exit(main())
