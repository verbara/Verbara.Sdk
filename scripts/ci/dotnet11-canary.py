#!/usr/bin/env python3
"""The .NET 11 canary's three steps that are more than one command (.github/workflows/dotnet11-canary.yml).

The canary answers one question before anyone decides on a `net11.0` target: does this tree build,
run and publish Native AOT on .NET 11 today? It is not a required check and never blocks a merge.
Each subcommand fails closed, because a canary that quietly measured .NET 10 reads exactly like a
canary that found nothing:

  pin-sdk          Require exactly one SDK and one Microsoft.NETCore.App runtime reachable, both of
                   major 11, and rewrite global.json to that SDK. The repository's global.json says
                   10.0.100 with `latestFeature`, which never crosses a major, so without the rewrite
                   the SDK 11 install is refused. Prints `sdk=` and `runtime=` for $GITHUB_OUTPUT.
  retarget TFM     Replace every `<TargetFramework>net10.0</TargetFramework>` in the tracked
                   *.csproj, *.props and *.targets files with TFM. Fails when it replaced nothing,
                   when one is left, or when a file uses `<TargetFrameworks>` (plural), which this
                   rewrite does not handle and would otherwise leave on .NET 10 unnoticed.
  extensions-band TFM
                   Raise the Microsoft.Extensions.* band in Directory.Packages.props
                   (`<MicrosoftExtensionsVersion>`) to the first stable release of TFM's major, e.g.
                   11.0.0 for net11.0. A dependency's netN.0 group declares Microsoft.Extensions.* >= N.0.0
                   (OpenTelemetry 1.21.0 does for net11.0), and with transitive pinning a band left on
                   10.0.x is a package downgrade (NU1109) once the projects target net11.0: restore fails
                   and nothing is published. A project that raises its own floor
                   (`<MicrosoftExtensionsFloorVersion>` in a tracked *.csproj, *.props or *.targets other
                   than Directory.Packages.props) is raised to the same release when it is below that
                   major: left on 10.0.x it sits below the 11.0.0 its project references declare, which is
                   the same NU1109 on that project and on everything that references it. The rewrite lives
                   in the canary's checkout only, like `retarget`; the packages' declared dependencies do
                   not change. Fails, changing nothing, when the band property is missing or appears more
                   than once, or when a floor override is not a literal version; leaves a band or override
                   already at that major or above.
  aot TFM          Publish tools/AotCanary for linux-x64 with ILC and judge the output the way
                   tools/verify-aot.sh does (ILC must have run; no "will always throw"), plus every
                   trim/AOT analysis warning (ILxxxx) fails. Other warnings are counted, not judged:
                   the build lane owns them. The published binary must run and exit 0.

Stdlib only (verbara-meta/ADR-0013). Exit codes: 0 pass, 1 the check failed, 2 usage or setup.
"""
import json
import os
import re
import shutil
import subprocess
import sys

_REPO = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), os.pardir, os.pardir))
_MAJOR = "11"
_AOT_PROJECT = "tools/AotCanary/AotCanary.csproj"
_RID = "linux-x64"

_SINGULAR = re.compile(r"<TargetFramework>net10\.0</TargetFramework>")
_ANY_NET10 = re.compile(r"<TargetFrameworks?>[^<]*\bnet10\.0\b[^<]*</TargetFrameworks?>")
_PLURAL = re.compile(r"<TargetFrameworks>")
_TFM = re.compile(r"^net[0-9]+\.[0-9]+$")
_BAND = re.compile(r"<MicrosoftExtensionsVersion>\s*([0-9]+)\.([0-9]+)\.([0-9]+)([^<]*)</MicrosoftExtensionsVersion>")
_BAND_ANY = re.compile(r"<MicrosoftExtensionsVersion>")
_PACKAGES_PROPS = "Directory.Packages.props"
_FLOOR = re.compile(r"<MicrosoftExtensionsFloorVersion>\s*([0-9]+)\.([0-9]+)\.([0-9]+)\s*</MicrosoftExtensionsFloorVersion>")
_FLOOR_ANY = re.compile(r"<MicrosoftExtensionsFloorVersion>")
_IL_WARNING = re.compile(r"\bwarning (IL[0-9]{4})\b")
_ANY_WARNING = re.compile(r"\bwarning ([A-Z]+[0-9]+)\b")


def fail(message, code=1):
    print(f"dotnet11-canary: {message}", file=sys.stderr)
    return code


def _dotnet(*args):
    return subprocess.run(["dotnet", *args], cwd=_REPO, capture_output=True, text=True, check=False)


def _listed(output, column):
    """`dotnet --list-sdks` / `--list-runtimes` rows → the version column of the matching rows."""
    rows = []
    for line in output.splitlines():
        parts = line.split()
        if column is None and parts:
            rows.append(parts[0])
        elif column is not None and len(parts) >= 2 and parts[0] == column:
            rows.append(parts[1])
    return rows


def pin_sdk():
    sdks = _dotnet("--list-sdks")
    runtimes = _dotnet("--list-runtimes")
    if sdks.returncode != 0 or runtimes.returncode != 0:
        return fail("`dotnet --list-sdks` or `--list-runtimes` failed; is dotnet on PATH?", 2)
    sdk_versions = _listed(sdks.stdout, None)
    runtime_versions = _listed(runtimes.stdout, "Microsoft.NETCore.App")
    if len(sdk_versions) != 1 or not sdk_versions[0].startswith(_MAJOR + "."):
        return fail(f"reachable SDK(s) {sdk_versions}; the canary needs exactly one, of major {_MAJOR}")
    if len(runtime_versions) != 1 or not runtime_versions[0].startswith(_MAJOR + "."):
        return fail(f"reachable Microsoft.NETCore.App runtime(s) {runtime_versions}; "
                    f"the canary needs exactly one, of major {_MAJOR}")
    path = os.path.join(_REPO, "global.json")
    with open(path, encoding="utf-8") as handle:
        document = json.load(handle)
    document.setdefault("sdk", {})
    document["sdk"]["version"] = sdk_versions[0]
    document["sdk"]["rollForward"] = "disable"
    with open(path, "w", encoding="utf-8") as handle:
        json.dump(document, handle, indent=2)
        handle.write("\n")
    print(f"sdk={sdk_versions[0]}")
    print(f"runtime={runtime_versions[0]}")
    return 0


def _tracked_project_files():
    listed = subprocess.run(["git", "ls-files", "-z", "--", "*.csproj", "*.props", "*.targets"],
                            cwd=_REPO, capture_output=True, check=False)
    if listed.returncode != 0:
        return None
    return [name for name in listed.stdout.decode("utf-8").split("\0") if name]


def retarget(tfm):
    if not _TFM.match(tfm):
        return fail(f"'{tfm}' is not a target framework moniker like net11.0", 2)
    files = _tracked_project_files()
    if files is None:
        return fail("`git ls-files` failed; run from a git checkout", 2)
    replaced, plural = 0, []
    for name in files:
        path = os.path.join(_REPO, name)
        with open(path, encoding="utf-8-sig") as handle:
            text = handle.read()
        if _PLURAL.search(text):
            plural.append(name)
        new_text, count = _SINGULAR.subn(f"<TargetFramework>{tfm}</TargetFramework>", text)
        if count:
            with open(path, "w", encoding="utf-8") as handle:
                handle.write(new_text)
            replaced += count
    if plural:
        return fail(f"<TargetFrameworks> (plural) in {plural}; this rewrite handles the singular form only")
    if replaced == 0:
        return fail("no <TargetFramework>net10.0</TargetFramework> found to replace")
    left = []
    for name in files:
        with open(os.path.join(_REPO, name), encoding="utf-8-sig") as handle:
            if _ANY_NET10.search(handle.read()):
                left.append(name)
    if left:
        return fail(f"net10.0 still targeted in {left}")
    print(f"retargeted {replaced} <TargetFramework> element(s) in {len(files)} tracked file(s) to {tfm}")
    return 0


def extensions_band(tfm):
    if not _TFM.match(tfm):
        return fail(f"'{tfm}' is not a target framework moniker like net11.0", 2)
    major = int(tfm[3:].split(".", 1)[0])
    target = f"{major}.0.0"
    props = os.path.join(_REPO, _PACKAGES_PROPS)
    try:
        with open(props, encoding="utf-8-sig") as handle:
            text = handle.read()
    except OSError:
        return fail(f"{_PACKAGES_PROPS} not found", 2)
    found = _BAND.findall(text)
    if len(_BAND_ANY.findall(text)) != 1 or len(found) != 1:
        return fail(f"expected exactly one <MicrosoftExtensionsVersion>major.minor.patch</MicrosoftExtensionsVersion>"
                    f" in {_PACKAGES_PROPS}")
    files = _tracked_project_files()
    if files is None:
        return fail("`git ls-files` failed; run from a git checkout", 2)
    # Every override is judged before anything is written, so a failure leaves the checkout as it was.
    overrides, computed = [], []
    for name in files:
        if name == _PACKAGES_PROPS:
            continue  # holds the derived floor expression, which follows the band by itself
        with open(os.path.join(_REPO, name), encoding="utf-8-sig") as handle:
            project = handle.read()
        literal = _FLOOR.findall(project)
        if len(_FLOOR_ANY.findall(project)) != len(literal):
            computed.append(name)
        elif any(int(version[0]) < major for version in literal):
            overrides.append((name, project, literal))
    if computed:
        return fail(f"<MicrosoftExtensionsFloorVersion> that is not a literal major.minor.patch in {computed}")
    current = ".".join(found[0][:3]) + found[0][3]
    if int(found[0][0]) >= major:
        print(f"Microsoft.Extensions.* band {current} already at major {major} or above; left as is")
    else:
        with open(props, "w", encoding="utf-8") as handle:
            handle.write(_BAND.sub(f"<MicrosoftExtensionsVersion>{target}</MicrosoftExtensionsVersion>", text))
        print(f"Microsoft.Extensions.* band {current} -> {target} for {tfm}")
    for name, project, literal in overrides:
        def raise_floor(match):
            if int(match.group(1)) >= major:
                return match.group(0)
            return f"<MicrosoftExtensionsFloorVersion>{target}</MicrosoftExtensionsFloorVersion>"
        with open(os.path.join(_REPO, name), "w", encoding="utf-8") as handle:
            handle.write(_FLOOR.sub(raise_floor, project))
        for version in literal:
            if int(version[0]) < major:
                print(f"Microsoft.Extensions.* floor {'.'.join(version)} -> {target} in {name}")
    return 0


def aot(tfm):
    if not _TFM.match(tfm):
        return fail(f"'{tfm}' is not a target framework moniker like net11.0", 2)
    # ILC is incremental: with its intermediates present and nothing changed it prints nothing.
    shutil.rmtree(os.path.join(_REPO, "tools", "AotCanary", "obj", "Release", tfm, _RID, "native"),
                  ignore_errors=True)
    published = _dotnet("publish", _AOT_PROJECT, "-c", "Release", "-r", _RID, "--self-contained",
                        "--nologo", "-p:TreatWarningsAsErrors=false")
    log = published.stdout + published.stderr
    print(log)
    if published.returncode != 0:
        return fail(f"dotnet publish exited {published.returncode}")
    if "Generating native code" not in log:
        return fail("ILC did not run (no 'Generating native code' line), so the publish proves nothing")
    if "will always throw" in log:
        return fail("ILC compiled a method that will always throw")
    il_warnings = sorted(set(_IL_WARNING.findall(log)))
    if il_warnings:
        return fail(f"trim/AOT analysis warning(s): {', '.join(il_warnings)}")
    others = {}
    for code in _ANY_WARNING.findall(log):
        others[code] = others.get(code, 0) + 1
    binary = os.path.join(_REPO, "tools", "AotCanary", "bin", "Release", tfm, _RID, "publish", "AotCanary")
    if not os.access(binary, os.X_OK):
        return fail(f"published binary not found at {os.path.relpath(binary, _REPO)}")
    smoke = subprocess.run([binary], cwd=_REPO, capture_output=True, text=True, check=False)
    print(smoke.stdout + smoke.stderr)
    if smoke.returncode != 0:
        return fail(f"the published binary exited {smoke.returncode}")
    counted = ", ".join(f"{code}×{n}" for code, n in sorted(others.items())) or "none"
    print(f"aot {tfm}: ILC ran, 0 trim/AOT warnings, smoke run exit 0; other warnings: {counted}")
    return 0


def main(argv):
    if argv[:1] == ["pin-sdk"] and len(argv) == 1:
        return pin_sdk()
    if argv[:1] == ["retarget"] and len(argv) == 2:
        return retarget(argv[1])
    if argv[:1] == ["extensions-band"] and len(argv) == 2:
        return extensions_band(argv[1])
    if argv[:1] == ["aot"] and len(argv) == 2:
        return aot(argv[1])
    return fail("usage: dotnet11-canary.py pin-sdk | retarget <tfm> | extensions-band <tfm> | aot <tfm>", 2)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
