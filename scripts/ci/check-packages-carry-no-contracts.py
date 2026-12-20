#!/usr/bin/env python3
"""Fail when a package carries any of the repository-only contract material.

Usage: check-packages-carry-no-contracts.py <artifacts-dir> <contracts-dir>

contracts/ holds copies of vendors' published API contracts, each under its own
licence (CC-BY-4.0, MIT, Apache-2.0), plus files derived from them. It is
repository-only material: NOTICE and THIRD-PARTY-NOTICES.md say so, and every
package carries those two files, so a package that also carried a contract would
contradict its own notices. Only src/ projects are packable today; this check
proves the packs the pipeline produced agree.

It opens every .nupkg in <artifacts-dir> and fails on:
  * an entry with a `contracts` path segment, under any root;
  * an entry whose bytes equal a file under <contracts-dir>, whatever its name
    (a contract packed under another path). The licence copies are exempt from
    this byte comparison: they are standard licence texts a package may carry.
It also fails when no package was produced or the contracts tree is missing or
empty, so a broken pack step or path cannot pass by finding nothing.

Stdlib only. Exit codes: 0 = clean, 1 = a finding or nothing to judge.
"""
import hashlib
import os
import re
import sys
import zipfile

_LICENCE_FILE = re.compile(r"^(LICEN[CS]E|COPYING|NOTICE)([.-].*)?$", re.IGNORECASE)


def _digest(data):
    return hashlib.sha256(data).hexdigest()


def _contract_digests(contracts_dir):
    digests = {}
    for base, _dirs, files in os.walk(contracts_dir):
        for name in files:
            if _LICENCE_FILE.match(name):
                continue
            path = os.path.join(base, name)
            with open(path, "rb") as handle:
                digests.setdefault(_digest(handle.read()), os.path.relpath(path, contracts_dir))
    return digests


def main(argv):
    if len(argv) != 3:
        print(__doc__.splitlines()[2])
        return 1
    artifacts_dir, contracts_dir = argv[1], argv[2]
    if not os.path.isdir(contracts_dir):
        print(f"::error::package-contracts: the contracts tree '{contracts_dir}' does not exist; nothing to compare with.")
        return 1
    digests = _contract_digests(contracts_dir)
    if not digests:
        print(f"::error::package-contracts: the contracts tree '{contracts_dir}' holds no file to compare with.")
        return 1

    packages = sorted(name for name in (os.listdir(artifacts_dir) if os.path.isdir(artifacts_dir) else [])
                      if name.endswith(".nupkg"))
    if not packages:
        print(f"::error::package-contracts: no .nupkg in '{artifacts_dir}'; the pack step produced nothing to inspect.")
        return 1

    problems = []
    entries = 0
    for package in packages:
        try:
            with zipfile.ZipFile(os.path.join(artifacts_dir, package)) as archive:
                for info in archive.infolist():
                    if info.is_dir():
                        continue
                    entries += 1
                    if "contracts" in info.filename.replace("\\", "/").split("/"):
                        problems.append(f"{package}: carries '{info.filename}', a path under contracts/")
                        continue
                    if _LICENCE_FILE.match(os.path.basename(info.filename)):
                        continue
                    match = digests.get(_digest(archive.read(info)))
                    if match:
                        problems.append(f"{package}: '{info.filename}' has the same bytes as contracts/{match}")
        except (OSError, zipfile.BadZipFile) as exc:
            problems.append(f"{package}: cannot be read as a package: {exc}")

    print(f"Package contracts check: {len(packages)} package(s), {entries} entries, "
          f"{len(digests)} contract file(s) compared.")
    for problem in problems:
        print(f"::error::package-contracts: {problem}")
    if problems:
        print(f"::error::package-contracts: {len(problems)} problem(s). contracts/ is repository-only material "
              f"under third-party licences and must not ship in any package.")
        return 1
    print("Package contracts check OK: 0 contracts/ entries and no contract bytes in any package.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
