#!/usr/bin/env python3
"""Coverage-lane guard: the merged report measures every shipped assembly, and nothing else.

Usage: check-coverage-assemblies.py <merged Cobertura.xml> <coverlet.runsettings> <src dir>

The band check (check-coverage-floor.py) reads only aggregate rates and a minimum
lines-valid, so any one assembly smaller than the slack above that minimum can drop out
of the measurement with the check still green, and a test helper measured as shipped code
inflates the figure it gates. This guard closes both sides:

  expected = the basename of every <src dir>/*/*.csproj, minus every assembly matched by
             an `[assembly]*` entry of the runsettings' <Exclude> (shell-style wildcards
             on the assembly part). As in coverlet, only an entry whose type part is `*`
             drops the whole assembly; one naming some types leaves it instrumented
  measured = every <package name> of the merged report

and fails, naming the assembly, when:

  * an expected assembly is absent from the report, or carries no coverable line
    (counted from its classes' <lines>, since the package element has no lines-valid);
  * the report carries an assembly that is not expected: a test helper the patterns
    miss, or an excluded assembly measured anyway (the settings did not apply).

A missing or unparsable input, a runsettings with no <Exclude>, or an empty expected set
fails too: a guard that cannot read what it checks never reads as a pass.

Dependency-free (stdlib only). Exit codes: 0 = pass, 1 = any finding or unreadable input.
"""
import fnmatch
import os
import sys
import xml.etree.ElementTree as ET

_PREFIX = "::error::coverage-assemblies:"


def fail(message):
    print(f"{_PREFIX} {message}")
    sys.exit(1)


def parse(path, what):
    if not os.path.isfile(path):
        fail(f"{what} not found: {path}")
    try:
        return ET.parse(path).getroot()
    except ET.ParseError as error:
        fail(f"cannot parse the {what} {path}: {error}")
    return None  # unreachable; fail() exits


def exclude_patterns(runsettings_path):
    """Assembly globs of every whole-assembly `[assembly]*` entry of every <Exclude> element.

    An entry with any other type part excludes only those types: coverlet still
    instruments the assembly, so it stays expected."""
    root = parse(runsettings_path, "coverage settings")
    texts = [element.text or "" for element in root.iter("Exclude")]
    if not texts:
        fail(f"no <Exclude> in {runsettings_path}: not the settings the lane collects with")
    patterns = []
    for text in texts:
        for entry in text.split(","):
            entry = entry.strip()
            if not entry:
                continue
            if not entry.startswith("[") or "]" not in entry:
                fail(f"unreadable <Exclude> entry '{entry}' in {runsettings_path}")
            close = entry.index("]")
            if entry[close + 1:] == "*":
                patterns.append(entry[1:close])
    return patterns


def is_excluded(assembly, patterns):
    return any(fnmatch.fnmatchcase(assembly, pattern) for pattern in patterns)


def shipped_assemblies(src_dir):
    if not os.path.isdir(src_dir):
        fail(f"source directory not found: {src_dir}")
    found = set()
    for project in sorted(os.listdir(src_dir)):
        project_dir = os.path.join(src_dir, project)
        if not os.path.isdir(project_dir):
            continue
        for name in os.listdir(project_dir):
            if name.endswith(".csproj"):
                found.add(name[: -len(".csproj")])
    return found


def measured_assemblies(report_path):
    """Package name -> number of distinct coverable lines in its classes."""
    root = parse(report_path, "coverage report")
    if root.tag != "coverage":
        fail(f"{report_path} is not a Cobertura report (root <{root.tag}>)")
    measured = {}
    for package in root.iter("package"):
        name = package.get("name")
        if not name:
            fail(f"a <package> without a name in {report_path}")
        lines = set()
        for cls in package.iter("class"):
            class_lines = cls.find("lines")
            if class_lines is None:
                continue
            for line in class_lines.iter("line"):
                lines.add((cls.get("filename"), line.get("number")))
        measured[name] = measured.get(name, 0) + len(lines)
    return measured


def main(argv):
    if len(argv) != 4:
        print(__doc__)
        fail("usage: check-coverage-assemblies.py <Cobertura.xml> <coverlet.runsettings> <src dir>")
    report_path, runsettings_path, src_dir = argv[1], argv[2], argv[3]

    patterns = exclude_patterns(runsettings_path)
    shipped = shipped_assemblies(src_dir)
    expected = {name for name in shipped if not is_excluded(name, patterns)}
    if not expected:
        fail(f"no shipped assembly expected under {src_dir}: an empty set cannot pass")
    measured = measured_assemblies(report_path)

    findings = []
    for name in sorted(expected):
        if name not in measured:
            findings.append(
                f"{name} is a shipped assembly the coverage settings do not exclude, but the "
                "report does not measure it (not instrumented, or no unit test loads it)")
        elif measured[name] == 0:
            findings.append(
                f"{name} is in the report with no coverable line (instrumentation came back empty)")
    for name in sorted(set(measured) - expected):
        if name in shipped:
            findings.append(
                f"{name} is excluded by the coverage settings but the report measures it "
                "(the settings did not apply to the run)")
        else:
            findings.append(
                f"{name} is measured but is not a shipped assembly under {src_dir} "
                "(exclude it in the coverage settings)")

    if findings:
        for finding in findings:
            print(f"{_PREFIX} {finding}")
        print(f"Coverage assemblies FAILED: {len(findings)} finding(s); "
              f"{len(expected)} expected, {len(measured)} measured.")
        return 1

    print(f"Coverage assemblies OK: {len(expected)} expected, {len(measured)} measured, "
          f"{sum(measured.values())} coverable lines.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
