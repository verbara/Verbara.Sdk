#!/usr/bin/env python3
"""Fail CI when a provider capture or a vendored contract has no valid provenance sidecar.

Usage: check-provenance-sidecars.py [repo-root]

A capture of third-party traffic, a fixture authored from a vendor's
documentation or contract, and a vendored copy of a vendor's published contract
are all third-party-shaped material in a PUBLIC repository. Each one carries a
sibling `<stem>.provenance.json` saying where its bytes came from, under which
terms or licence, and -- for a contract -- at which upstream commit. A file with
unrecorded provenance is a compliance defect whether or not any test reads it,
so the rule is enforced here rather than left to review.

Scope:

  * every directory named `Recordings` anywhere in the tree (build output and
    VCS metadata pruned -- the same discovery check-recording-redaction.py
    uses), MINUS the trees named in _EXCLUDED_TREES, each with its reason. The
    exclusion is by exact path, never by glob, so a new recording tree anywhere
    is in scope by default;
  * every file under `contracts/` except the locally authored files named in
    _CONTRACT_LOCAL_FILES and the licence copies.

What it checks: a sidecar exists, parses as a JSON object, carries the keys its
schema and class require (docs/guides/provider-recording-protocol.md section 5),
and, for a vendored contract, that `spec_license` matches the SPDX identifier of
the licence file the sidecar names. It checks that provenance is RECORDED, never
that it is TRUE: whether a capture really came from the endpoint it names is
review's job.

Self-checking: before the tree is scanned, a built-in positive canary (a valid
tree) must pass and a set of negative canaries (a capture with no sidecar, a
sidecar missing a key, a contract whose licence does not match) must each be
rejected. A validator edited into finding nothing fails the run loudly instead
of reporting a clean tree.

Dependency-free (stdlib only). Exit codes: 0 = clean, 1 = finding / self-check trip.
"""
import json
import os
import re
import shutil
import sys
import tempfile

# Directory names never scanned: build output, VCS metadata, tool caches.
_SKIP_DIRS = frozenset({
    ".git", ".vs", ".idea", "bin", "obj", "node_modules", "artifacts",
    "TestResults", "__pycache__",
})

_RECORDINGS_DIR = "Recordings"
_CONTRACTS_DIR = "contracts"
_SIDECAR_SUFFIX = ".provenance.json"

# Recording trees skipped by exact repository-relative path, each with its
# reason. Never add a glob here: a pattern would silently skip the next tree
# someone adds, which is the failure this validator exists to prevent.
_EXCLUDED_TREES = {
    "Tests/Verbara.Sdk.Agi.Tests/Recordings":
        "AGI exec-reply captures of a pinned Asterisk; their provenance is "
        "recorded once per directory in agi-exec-reply/README.md, not per file.",
    "Tests/Verbara.Sdk.Sessions.FunctionalTests/Recordings":
        "AMI captures of a pinned Asterisk; their provenance is recorded once "
        "per directory in asterisk-ami/README.md, not per file.",
}

# Files inside a recording tree that are documentation, never a capture.
_RECORDING_DOC_FILES = frozenset({"README.md"})

# Files under contracts/ that this repository authors (manifests, derived forms,
# pointers). They are not vendored material, so they carry no sidecar.
_CONTRACT_LOCAL_FILES = frozenset({
    "README.md", "normalized.json", "scope.json",
    "message-inventory.json", "coverage-exclusions.json", "required-authority.json",
})

# Licence copies sit beside the contract they cover; the sidecar points at one.
_LICENCE_FILE = re.compile(r"^(LICEN[CS]E|COPYING|NOTICE)([.-].*)?$", re.IGNORECASE)

_RECORDING_SCHEMA = "verbara.recording-provenance/1"
_CONTRACT_SCHEMA = "verbara.contract-provenance/1"

_CLASSES = ("recorded", "synthetic", "spec-derived")

_RECORDING_KEYS = (
    "schema", "class", "provider", "product", "endpoint", "api_version",
    "captured_utc", "source_audio", "redaction", "terms",
)
_NESTED_KEYS = {
    "source_audio": ("origin", "description", "license"),
    "redaction": ("applied", "notes"),
    "terms": ("verdict", "basis", "checked_utc"),
}
_SOURCE_SCHEMA_KEYS = ("url", "revision", "read_utc", "method")

# Required when, and only when, class is "spec-derived".
_SPEC_KEYS = ("spec_source", "spec_commit", "spec_license")

_CONTRACT_KEYS = (
    "schema", "provider", "spec_source", "spec_commit", "spec_path",
    "spec_license", "license_file",
)

# Keys whose value names something (a schema, a provider, a source, a pin, a
# licence, a file): present but not a string is as unrecorded as absent.
_STRING_KEYS = frozenset({
    "schema", "provider", "spec_source", "spec_commit", "spec_path",
    "spec_license", "license_file",
})

# A spec-derived fixture is authored locally: it holds no Output, so no terms
# verdict on Output applies to it.
_SPEC_DERIVED_VERDICT = "not-applicable"

# Keys a Creative Commons Attribution licence obliges: the credit, and an
# indication of whether and how the material was changed.
_ATTRIBUTION_KEYS = ("attribution", "changes")

_COMMIT = re.compile(r"^[0-9a-f]{7,40}$")

_SPDX_LINE = re.compile(r"SPDX-License-Identifier:\s*([A-Za-z0-9.+-]+)")

# Licence fingerprints: every phrase of a row must appear in the licence file.
# A file that matches no row, or more than one, is not recognised; add an
# `SPDX-License-Identifier:` line to the copy or extend this table.
_LICENCE_FINGERPRINTS = (
    ("MIT", ("Permission is hereby granted, free of charge",
             "The above copyright notice and this permission notice shall be included")),
    ("Apache-2.0", ("Apache License", "Version 2.0, January 2004")),
    ("CC-BY-4.0", ("creativecommons.org/licenses/by/4.0",)),
    ("CC-BY-4.0", ("Attribution 4.0 International",)),
)


def fail(message):
    print(f"::error::provenance-sidecars: {message}")
    sys.exit(1)


# -- discovery -----------------------------------------------------------------

def _walk(top):
    for base, dirs, files in os.walk(top):
        dirs[:] = sorted(d for d in dirs if d not in _SKIP_DIRS)
        yield base, dirs, sorted(files)


def _relative(path, repo_root):
    return os.path.relpath(path, repo_root).replace(os.sep, "/")


def find_recording_dirs(repo_root):
    """Every directory named `Recordings`, build output pruned."""
    found = []
    for base, dirs, _files in _walk(repo_root):
        for name in dirs:
            if name == _RECORDINGS_DIR:
                found.append(os.path.join(base, name))
    return sorted(found)


def _sidecar_for(path):
    stem, _ext = os.path.splitext(path)
    return stem + _SIDECAR_SUFFIX


def _recording_captures(recordings_dir):
    for base, _dirs, files in _walk(recordings_dir):
        for name in files:
            if name.endswith(_SIDECAR_SUFFIX) or name in _RECORDING_DOC_FILES:
                continue
            yield os.path.join(base, name)


def _contract_files(contracts_dir):
    for base, _dirs, files in _walk(contracts_dir):
        for name in files:
            if (name.endswith(_SIDECAR_SUFFIX) or name in _CONTRACT_LOCAL_FILES
                    or _LICENCE_FILE.match(name)):
                continue
            yield os.path.join(base, name)


# -- checks ----------------------------------------------------------------------

def _absent(value):
    """A value that records nothing: null, or a string that is empty or blank."""
    return value is None or (isinstance(value, str) and not value.strip())


def _missing(sidecar, keys, prefix=""):
    """Keys that are absent, null or empty: an omission whichever way it is spelled."""
    return [f"{prefix}{key}" for key in keys if _absent(sidecar.get(key))]


def _required(sidecar, keys, prefix=""):
    problems = [f"required key `{key}` is missing or empty"
                for key in _missing(sidecar, keys, prefix)]
    problems += [f"`{prefix}{key}` must be a string"
                 for key in keys
                 if key in _STRING_KEYS and not _absent(sidecar.get(key))
                 and not isinstance(sidecar.get(key), str)]
    return problems


def _check_attribution(sidecar):
    license_id = str(sidecar.get("spec_license", ""))
    if not license_id.upper().startswith("CC-BY"):
        return []
    return [f"`{key}` is required: the {license_id} licence obliges a credit and an "
            f"indication of changes" for key in _missing(sidecar, _ATTRIBUTION_KEYS)]


def _check_commit(sidecar):
    commit = sidecar.get("spec_commit")
    if _absent(commit) or (isinstance(commit, str) and _COMMIT.match(commit)):
        return []
    return ["`spec_commit` must be a commit hash (7-40 lower-case hex), not a branch or tag"]


def _check_recording(sidecar):
    problems = []
    if sidecar.get("schema") not in (None, _RECORDING_SCHEMA):
        problems.append(f"`schema` must be \"{_RECORDING_SCHEMA}\"")
    problems += _required(sidecar, _RECORDING_KEYS)

    for parent, keys in _NESTED_KEYS.items():
        block = sidecar.get(parent)
        if block is None:
            continue
        if not isinstance(block, dict):
            problems.append(f"`{parent}` must be an object")
            continue
        problems += _required(block, keys, prefix=f"{parent}.")

    audio = sidecar.get("source_audio")
    if (isinstance(audio, dict) and audio.get("origin") == "public-domain"
            and _absent(audio.get("url"))):
        problems.append("required key `source_audio.url` is missing "
                        "(origin is \"public-domain\")")

    sidecar_class = sidecar.get("class")
    if sidecar_class is not None and sidecar_class not in _CLASSES:
        problems.append(f"`class` is \"{sidecar_class}\"; it must be one of {', '.join(_CLASSES)}")

    terms = sidecar.get("terms")
    verdict = terms.get("verdict") if isinstance(terms, dict) else None
    if sidecar_class == "synthetic" and verdict == "not-applicable":
        schema_block = sidecar.get("source_schema")
        if schema_block is None:
            problems.append("required key `source_schema` is missing (a synthetic fixture "
                            "with terms.verdict \"not-applicable\" is documentation-derived)")
        elif not isinstance(schema_block, dict):
            problems.append("`source_schema` must be an object")
        else:
            problems += _required(schema_block, _SOURCE_SCHEMA_KEYS, prefix="source_schema.")

    if sidecar_class == "spec-derived":
        problems += _required(sidecar, _SPEC_KEYS)
        problems += _check_commit(sidecar)
        problems += _check_attribution(sidecar)
        if not _absent(verdict) and verdict != _SPEC_DERIVED_VERDICT:
            problems.append(f"`terms.verdict` is \"{verdict}\"; a spec-derived fixture holds "
                            f"no Output, so it must be \"{_SPEC_DERIVED_VERDICT}\"")
    elif sidecar_class in _CLASSES:
        problems += [f"`{key}` is allowed only when class is \"spec-derived\""
                     for key in _SPEC_KEYS if key in sidecar]
    return problems


def licence_spdx(text):
    """The SPDX identifier a licence file's text identifies, or None."""
    declared = _SPDX_LINE.search(text)
    if declared:
        return declared.group(1)
    # Licence texts are re-wrapped and re-indented by their publishers (Markdown
    # copies especially), so phrases are matched over whitespace-collapsed text.
    collapsed = " ".join(text.split())
    matches = set()
    for license_id, phrases in _LICENCE_FINGERPRINTS:
        if all(phrase in collapsed for phrase in phrases):
            matches.add(license_id)
    return matches.pop() if len(matches) == 1 else None


def _check_contract(sidecar, sidecar_path):
    problems = []
    if sidecar.get("schema") not in (None, _CONTRACT_SCHEMA):
        problems.append(f"`schema` must be \"{_CONTRACT_SCHEMA}\"")
    problems += _required(sidecar, _CONTRACT_KEYS)
    problems += _check_commit(sidecar)
    problems += _check_attribution(sidecar)

    license_file = sidecar.get("license_file")
    declared = sidecar.get("spec_license")
    if _absent(license_file) or not isinstance(license_file, str):
        return problems

    directory = os.path.dirname(os.path.abspath(sidecar_path))
    target = os.path.normpath(os.path.join(directory, license_file))
    if os.path.isabs(license_file) or os.path.dirname(target) != directory:
        problems.append(f"`license_file` \"{license_file}\" must name a file beside the sidecar")
        return problems
    if not os.path.isfile(target):
        problems.append(f"`license_file` \"{license_file}\" does not exist")
        return problems
    try:
        with open(target, encoding="utf-8", errors="replace") as handle:
            identified = licence_spdx(handle.read())
    except OSError as exc:
        problems.append(f"`license_file` \"{license_file}\" cannot be read: {exc}")
        return problems
    if identified is None:
        problems.append(f"`license_file` \"{license_file}\" is not recognised as a licence; "
                        f"add an `SPDX-License-Identifier:` line to it")
    elif isinstance(declared, str) and not _absent(declared) and identified != declared:
        problems.append(f"`spec_license` is \"{declared}\" but `license_file` \"{license_file}\" "
                        f"is {identified}")
    return problems


def check_sidecar(subject_path, kind):
    """Problems with the sidecar of one capture or contract. `kind` is
    "recording" or "contract". An empty list means the sidecar is valid."""
    sidecar_path = _sidecar_for(subject_path)
    if not os.path.isfile(sidecar_path):
        return [f"no provenance sidecar (expected {os.path.basename(sidecar_path)})"]
    try:
        with open(sidecar_path, encoding="utf-8") as handle:
            sidecar = json.load(handle)
    except (OSError, ValueError) as exc:
        return [f"{os.path.basename(sidecar_path)} does not parse as JSON: {exc}"]
    if not isinstance(sidecar, dict):
        return [f"{os.path.basename(sidecar_path)} must hold a JSON object"]
    if kind == "contract":
        return _check_contract(sidecar, sidecar_path)
    return _check_recording(sidecar)


def scan(repo_root):
    """(findings, counts, excluded) for the tree. A finding is (relative path, problem)."""
    findings = []
    captures = contracts = 0
    excluded = []

    for recordings_dir in find_recording_dirs(repo_root):
        relative_tree = _relative(recordings_dir, repo_root)
        if relative_tree in _EXCLUDED_TREES:
            excluded.append(relative_tree)
            continue
        for capture in _recording_captures(recordings_dir):
            captures += 1
            for problem in check_sidecar(capture, "recording"):
                findings.append((_relative(capture, repo_root), problem))

    contracts_dir = os.path.join(repo_root, _CONTRACTS_DIR)
    if os.path.isdir(contracts_dir):
        for contract in _contract_files(contracts_dir):
            contracts += 1
            for problem in check_sidecar(contract, "contract"):
                findings.append((_relative(contract, repo_root), problem))

    return findings, captures, contracts, excluded


# -- self-check --------------------------------------------------------------------

_CANARY_COMMIT = "0" * 40
_CANARY_MIT = ("Permission is hereby granted, free of charge, to any person.\n"
               "The above copyright notice and this permission notice shall be included.\n")


def _canary_recording_sidecar():
    return {
        "schema": _RECORDING_SCHEMA, "class": "recorded", "provider": "canary",
        "product": "canary", "endpoint": "GET https://canary.invalid/", "api_version": "n/a",
        "captured_utc": "2026-01-01",
        "source_audio": {"origin": "not-applicable", "description": "canary", "license": "n/a"},
        "redaction": {"applied": [], "notes": "canary"},
        "terms": {"verdict": "permitted", "basis": "canary", "checked_utc": "2026-01-01"},
    }


def _canary_contract_sidecar():
    return {
        "schema": _CONTRACT_SCHEMA, "provider": "canary",
        "spec_source": "https://canary.invalid/specs", "spec_commit": _CANARY_COMMIT,
        "spec_path": "contract.yml", "spec_license": "MIT", "license_file": "LICENSE",
    }


def _write_canary(root, relative, content):
    target = os.path.join(root, *relative.split("/"))
    os.makedirs(os.path.dirname(target), exist_ok=True)
    with open(target, "w", encoding="utf-8") as handle:
        handle.write(content if isinstance(content, str) else json.dumps(content))


def _canary_findings(build):
    root = tempfile.mkdtemp(prefix="provenance-canary-")
    try:
        build(root)
        findings, _captures, _contracts, _excluded = scan(root)
        return findings
    finally:
        shutil.rmtree(root, ignore_errors=True)


def self_check():
    """Run the scanner over built-in trees BEFORE the real one.

    A validator broken into vacuity -- discovery that finds nothing, a checker
    that accepts anything -- would otherwise report a clean tree. The positive
    canary must pass; every negative canary must be rejected.
    """
    tree = "Tests/Canary.Tests/Recordings/canary"

    def positive(root):
        _write_canary(root, f"{tree}/frame.json", "{}")
        _write_canary(root, f"{tree}/frame.provenance.json", _canary_recording_sidecar())
        _write_canary(root, "contracts/canary/contract.yml", "canary: 1\n")
        _write_canary(root, "contracts/canary/contract.provenance.json", _canary_contract_sidecar())
        _write_canary(root, "contracts/canary/LICENSE", _CANARY_MIT)

    def no_sidecar(root):
        _write_canary(root, f"{tree}/frame.json", "{}")

    def missing_key(root):
        sidecar = _canary_recording_sidecar()
        del sidecar["terms"]
        _write_canary(root, f"{tree}/frame.json", "{}")
        _write_canary(root, f"{tree}/frame.provenance.json", sidecar)

    def licence_mismatch(root):
        sidecar = _canary_contract_sidecar()
        sidecar["spec_license"] = "Apache-2.0"
        _write_canary(root, "contracts/canary/contract.yml", "canary: 1\n")
        _write_canary(root, "contracts/canary/contract.provenance.json", sidecar)
        _write_canary(root, "contracts/canary/LICENSE", _CANARY_MIT)

    findings = _canary_findings(positive)
    if findings:
        fail(f"self-check FAILED: the built-in valid tree was rejected ({findings[0][1]}). "
             f"The validator would fail every correct sidecar.")
    for name, build in (("a capture with no sidecar", no_sidecar),
                        ("a sidecar missing `terms`", missing_key),
                        ("a contract whose licence does not match", licence_mismatch)):
        if not _canary_findings(build):
            fail(f"self-check FAILED: the built-in negative canary ({name}) was accepted. "
                 f"The validator is broken -- refusing to report a clean tree.")


def main():
    if len(sys.argv) > 2:
        fail("usage: check-provenance-sidecars.py [repo-root]")

    repo_root = sys.argv[1] if len(sys.argv) == 2 else "."
    if not os.path.isdir(repo_root):
        fail(f"repo-root '{repo_root}' is not a directory.")

    self_check()

    findings, captures, contracts, excluded = scan(repo_root)
    for relative_tree in excluded:
        print(f"Provenance sidecars: {relative_tree} excluded by name -- "
              f"{_EXCLUDED_TREES[relative_tree]}")

    if captures == 0 and contracts == 0:
        print(f"Provenance sidecars: no capture or contract under '{repo_root}' -- "
              f"nothing to check.")
    else:
        print(f"Provenance sidecars: checked {captures} capture(s) and "
              f"{contracts} contract(s).")

    for relative, problem in findings:
        print(f"::error file={relative}::provenance-sidecars: '{relative}': {problem}")

    if findings:
        fail(f"{len(findings)} provenance problem(s). Every capture and every vendored "
             f"contract carries a sibling *{_SIDECAR_SUFFIX} with the keys its class requires "
             f"(docs/guides/provider-recording-protocol.md section 5).")

    print("Provenance sidecars OK.")


if __name__ == "__main__":
    main()
