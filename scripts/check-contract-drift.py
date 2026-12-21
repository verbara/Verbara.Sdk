#!/usr/bin/env python3
"""Wire identity of the messages a vendored provider contract lists, and its drift between two copies.

This is the identity half of the provider contract drift job: given a contract's normalized form
(`contracts/<slug>/normalized.json`) and the message inventory (`contracts/message-inventory.json`), it
resolves every member of each message list the inventory names to the discriminator values that travel on
the wire, and compares those values between a pinned copy and a head copy.

The identity rule, stated once:

- A message list is the subtree a surface's `server_messages` or `client_messages` names in the contract's
  `scope.json`: a channel's message list (AsyncAPI) or a union's member list (OpenAPI).
- A member's identity is the SET of strings its discriminator property allows: the member is followed
  through `$ref` to a message, then to its `payload` when it has one, then to the discriminator property
  (`type`, `message`, ...), following `$ref` at every hop; the property's `const` and every string of its
  `enum` form the set. A single-valued property gives a one-element set; Deepgram's shared enums give a
  three-element set to each of the messages that share them (Finalize, CloseStream and KeepAlive all allow
  `Finalize`, `CloseStream` and `KeepAlive`). This is the rule the governance scope guard applies.
- A member whose walk reaches no value is a binary frame when the surface's `non_text` list names it, and
  its identity is that name; otherwise the walk is a broken job, never "no drift".
- The message name a document gives a member is not its identity. A list's identity is the multiset of its
  members' identities, so renaming a message without changing its values is not drift, while removing a
  member is, even when another member's set still contains the removed value.
- Drift is any difference between the pin's and the head's multiset for the same list.

References resolve per format: a JSON-pointer reference (`#/...`) by RFC 6901, where a pointer segment may
stand for a key that holds an unescaped `/` (Deepgram); a Discovery document's bare schema name to
`/schemas/<name>`. Anything else is a broken job.

A reference that resolves in the pin and names nothing in the head is drift (the vendor removed what it
named); one that resolves in neither, or any other failure, is a broken job.

Exit codes of the command line: 0 no drift, 1 drift, 3 broken job, 2 usage.
"""
import argparse
import json
import os
import sys
from collections import Counter

FORMAT_POINTER = "pointer"
FORMAT_DISCOVERY = "discovery"


class BrokenJob(Exception):
    """The job cannot decide: a reference does not resolve, is ambiguous or is of an unknown form."""


class Unresolved(BrokenJob):
    """A well-formed local reference names nothing. On the head alone, with the pin resolving, it is drift."""


def contract_format(sidecar):
    """The reference form of a contract, read from its provenance sidecar's `format` text."""
    text = str(sidecar.get("format", ""))
    if text.startswith("Google API Discovery"):
        return FORMAT_DISCOVERY
    if text.startswith(("AsyncAPI", "OpenAPI")):
        return FORMAT_POINTER
    raise BrokenJob(f"unknown contract format {text!r}")


def _unescape(segment):
    return segment.replace("~1", "/").replace("~0", "~")


def _walk(node, segments, index):
    """Every node the remaining segments can reach, joining segments for a key that holds an unescaped '/'."""
    if index == len(segments):
        return [node]
    if isinstance(node, dict):
        found = []
        for end in range(index, len(segments)):
            key = "/".join(segments[index:end + 1])
            if key in node:
                found.extend(_walk(node[key], segments, end + 1))
        return found
    if isinstance(node, list):
        segment = segments[index]
        if segment.isdigit() and int(segment) < len(node):
            return _walk(node[int(segment)], segments, index + 1)
    return []


def resolve_pointer(document, pointer):
    """The single node a JSON Pointer (`/a/b` or `#/a/b`) names. None when it names nothing."""
    path = pointer[1:] if pointer.startswith("#") else pointer
    if path == "":
        return document
    if not path.startswith("/"):
        raise BrokenJob(f"not a local JSON pointer: {pointer!r}")
    segments = [_unescape(part) for part in path[1:].split("/")]
    found = _walk(document, segments, 0)
    if len(found) > 1:
        raise BrokenJob(f"reference {pointer!r} matches {len(found)} keys once '/' is joined")
    return found[0] if found else None


def resolve_reference(document, reference, fmt):
    """The node a `$ref` string names, in the contract's own reference form."""
    if not isinstance(reference, str) or reference == "":
        raise BrokenJob(f"reference {reference!r} is not a string")
    if fmt == FORMAT_DISCOVERY:
        if "/" in reference or "#" in reference or ":" in reference:
            raise BrokenJob(f"reference {reference!r} is not a Discovery schema name")
        target = document.get("schemas", {}).get(reference) if isinstance(document, dict) else None
    else:
        if not reference.startswith("#/"):
            raise BrokenJob(f"reference {reference!r} is not local to the document")
        target = resolve_pointer(document, reference)
    if target is None:
        raise Unresolved(f"reference {reference!r} does not resolve")
    return target


def dereference(document, node, fmt, limit=32):
    """Follow `$ref` until a node without one; a chain longer than `limit` is a broken job (a cycle)."""
    for _ in range(limit):
        if isinstance(node, dict) and "$ref" in node:
            node = resolve_reference(document, node["$ref"], fmt)
        else:
            return node
    raise BrokenJob("reference chain does not end")


def discriminator_values(prop):
    """The strings a discriminator property allows: its `const` and every string of its `enum`."""
    values = set()
    if isinstance(prop, dict):
        if isinstance(prop.get("const"), str):
            values.add(prop["const"])
        if isinstance(prop.get("enum"), list):
            values.update(item for item in prop["enum"] if isinstance(item, str))
    return values


def member_identity(document, member, fmt, discriminator, non_text):
    """A list member's identity: the sorted tuple of its discriminator values, or ('non-text', name)."""
    message = dereference(document, member, fmt)
    payload = message.get("payload", message) if isinstance(message, dict) else message
    payload = dereference(document, payload, fmt)
    props = payload.get("properties") if isinstance(payload, dict) else None
    prop = dereference(document, props.get(discriminator), fmt) if isinstance(props, dict) else None
    values = discriminator_values(prop)
    if values:
        return tuple(sorted(values))
    name = message.get("name") if isinstance(message, dict) else None
    if name is None and isinstance(member, dict) and isinstance(member.get("$ref"), str):
        name = member["$ref"].split("/")[-1]
    if name in non_text:
        return ("non-text", name)
    raise BrokenJob(f"member {name or member!r} has no `{discriminator}` const or enum and is not a non_text frame")


def list_identity(document, pointer, fmt, discriminator, non_text):
    """The multiset of member identities of the message list at `pointer`, as a Counter."""
    members = resolve_pointer(document, pointer)
    if isinstance(members, dict):
        members = list(members.values())
    if not isinstance(members, list):
        raise BrokenJob(f"message list {pointer!r} does not resolve to a list")
    return Counter(member_identity(document, member, fmt, discriminator, set(non_text)) for member in members)


def contract_identities(document, fmt, scope, inventory, contract):
    """{(surface, list id): multiset} for every message list the inventory names in this contract."""
    pointers = {entry["id"]: entry["pointer"] for entry in scope.get("subtrees", [])}
    result = {}
    for surface, spec in sorted(inventory.get("surfaces", {}).items()):
        if spec.get("contract") != contract:
            continue
        for side in ("server_messages", "client_messages"):
            list_id = spec.get(side)
            if not list_id:
                continue
            if list_id not in pointers:
                raise BrokenJob(f"{surface}: {side} '{list_id}' is not declared in {contract}/scope.json")
            result[(surface, list_id)] = list_identity(
                document, pointers[list_id], fmt, spec["discriminator"], spec.get("non_text", []))
    return result


def diff_identities(pin, head):
    """Human-readable lines for every list whose multiset differs between pin and head."""
    lines = []
    for key in sorted(set(pin) | set(head)):
        before, after = pin.get(key, Counter()), head.get(key, Counter())
        if before == after:
            continue
        for identity, count in sorted((before - after).items()):
            lines.append(f"{key[0]} {key[1]}: removed {count} x {list(identity)}")
        for identity, count in sorted((after - before).items()):
            lines.append(f"{key[0]} {key[1]}: added {count} x {list(identity)}")
    return lines


def load_contract(contracts_root, slug, normalized_path=None):
    """(normalized document, format, scope) for contracts/<slug>; `normalized_path` overrides the document."""
    folder = os.path.join(contracts_root, slug)
    sidecars = [name for name in os.listdir(folder) if name.endswith(".provenance.json")]
    if len(sidecars) != 1:
        raise BrokenJob(f"{slug}: expected one contract sidecar, found {len(sidecars)}")
    with open(os.path.join(folder, sidecars[0]), encoding="utf-8") as handle:
        fmt = contract_format(json.load(handle))
    with open(normalized_path or os.path.join(folder, "normalized.json"), encoding="utf-8") as handle:
        document = json.load(handle)
    with open(os.path.join(folder, "scope.json"), encoding="utf-8") as handle:
        scope = json.load(handle)
    return document, fmt, scope


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    parser.add_argument("contracts_root")
    parser.add_argument("slug")
    parser.add_argument("head_normalized", help="normalized.json of the head copy")
    args = parser.parse_args(argv)
    try:
        with open(os.path.join(args.contracts_root, "message-inventory.json"), encoding="utf-8") as handle:
            inventory = json.load(handle)
        document, fmt, scope = load_contract(args.contracts_root, args.slug)
        with open(args.head_normalized, encoding="utf-8") as handle:
            head = json.load(handle)
        pinned = contract_identities(document, fmt, scope, inventory, args.slug)
        try:
            lines = diff_identities(pinned, contract_identities(head, fmt, scope, inventory, args.slug))
        except Unresolved as error:
            lines = [f"head: {error}; the pin resolves it"]
    except (BrokenJob, OSError, ValueError, KeyError) as error:
        print(f"broken job: {error}", file=sys.stderr)
        return 3
    for line in lines:
        print(line)
    print("drift" if lines else "no drift")
    return 1 if lines else 0


if __name__ == "__main__":
    sys.exit(main())
