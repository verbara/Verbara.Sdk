"""Unit tests for check-coverage-assemblies.py (every shipped assembly measured, nothing else).

Runs the script as a subprocess against a tmp tree: `src/<Asm>/<Asm>.csproj` stubs, a
`coverlet.runsettings` and a merged Cobertura shaped like ReportGenerator's
(`<package name>` -> `<class>` -> `<lines>`). Asserts exit codes and that every failure
names the assembly. Stdlib unittest only, no pip dependencies.
"""
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "check-coverage-assemblies.py")

_EXCLUDE = (
    "[*.Tests]*,[*.Tests.*]*,[*.TestInfrastructure]*,[*.TestInfrastructure.*]*,"
    "[*.Benchmarks]*,[Verbara.Sdk.Data.Npgsql]*"
)

# The src/ projects of the default tree; Data.Npgsql is excluded by _EXCLUDE.
_SRC = [
    "Verbara.Sdk",
    "Verbara.Sdk.Push",
    "Verbara.Sdk.Push.AspNetCore",
    "Verbara.Sdk.VoiceAi",
    "Verbara.Sdk.Data.Npgsql",
]
_SHIPPED = [name for name in _SRC if name != "Verbara.Sdk.Data.Npgsql"]


def _runsettings(exclude=_EXCLUDE):
    exclude_xml = f"<Exclude>{exclude}</Exclude>" if exclude is not None else ""
    return (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        "<RunSettings>\n"
        "  <DataCollectionRunSettings>\n"
        "    <DataCollectors>\n"
        '      <DataCollector friendlyName="XPlat Code Coverage">\n'
        "        <Configuration>\n"
        "          <Format>cobertura</Format>\n"
        f"          {exclude_xml}\n"
        "        </Configuration>\n"
        "      </DataCollector>\n"
        "    </DataCollectors>\n"
        "  </DataCollectionRunSettings>\n"
        "</RunSettings>\n"
    )


def _package(name, lines):
    """lines: number of coverable lines in the package's single class. Each line is
    also repeated under <methods>, as ReportGenerator writes it, so a counter that
    walks every <line> would double-count."""
    line_xml = "".join(
        f'            <line number="{n}" hits="{n % 2}" branch="false" />\n'
        for n in range(1, lines + 1)
    )
    return (
        f'    <package name="{name}" line-rate="0.5" branch-rate="1" complexity="1">\n'
        "      <classes>\n"
        f'        <class name="{name}.Type" filename="/repo/src/{name}/Type.cs" '
        'line-rate="0.5" branch-rate="1" complexity="1">\n'
        "          <methods>\n"
        '            <method name="M" signature="()" line-rate="0.5" branch-rate="1" complexity="1">\n'
        f"              <lines>\n{line_xml}              </lines>\n"
        "            </method>\n"
        "          </methods>\n"
        f"          <lines>\n{line_xml}          </lines>\n"
        "        </class>\n"
        "      </classes>\n"
        "    </package>\n"
    )


def _cobertura(packages):
    """packages: dict name -> coverable line count."""
    body = "".join(_package(name, lines) for name, lines in packages.items())
    return (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<coverage line-rate="0.5" branch-rate="1" lines-covered="1" lines-valid="2" '
        'branches-covered="0" branches-valid="0" complexity="1" version="0" timestamp="0">\n'
        "  <sources><source>/repo/</source></sources>\n"
        f"  <packages>\n{body}  </packages>\n"
        "</coverage>\n"
    )


class CheckCoverageAssembliesTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.mkdtemp()
        self.src = os.path.join(self._tmp, "src")
        os.mkdir(self.src)
        for name in _SRC:
            self._add_project(name)
        self.runsettings = self._write("coverlet.runsettings", _runsettings())

    def tearDown(self):
        shutil.rmtree(self._tmp)

    def _add_project(self, name):
        project_dir = os.path.join(self.src, name)
        os.mkdir(project_dir)
        with open(os.path.join(project_dir, f"{name}.csproj"), "w", encoding="utf-8") as handle:
            handle.write('<Project Sdk="Microsoft.NET.Sdk" />\n')

    def _write(self, name, text):
        target = os.path.join(self._tmp, name)
        with open(target, "w", encoding="utf-8") as handle:
            handle.write(text)
        return target

    def _report(self, packages):
        return self._write("Cobertura.xml", _cobertura(packages))

    def _run(self, report, runsettings=None, src=None):
        return subprocess.run(
            [sys.executable, _SCRIPT, report, runsettings or self.runsettings, src or self.src],
            capture_output=True, text=True,
        )

    def _assert_fails_naming(self, result, *names):
        output = result.stdout + result.stderr
        self.assertEqual(result.returncode, 1, output)
        self.assertIn("::error::coverage-assemblies:", output)
        for name in names:
            self.assertIn(name, output)

    def test_ShouldPass_WhenEveryShippedAssemblyIsMeasured(self):
        result = self._run(self._report({name: 3 for name in _SHIPPED}))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("4 expected, 4 measured", result.stdout)

    def test_ShouldCountEachCoverableLineOnce_WhenItIsAlsoListedUnderMethods(self):
        # The fixture repeats every class line under <methods>; 4 packages x 3 lines = 12.
        result = self._run(self._report({name: 3 for name in _SHIPPED}))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("12 coverable lines", result.stdout)

    def test_ShouldPass_WhenAShippedAssemblyIsMeasuredAtZeroHits(self):
        # Coverable lines that no test runs are still measured; the band decides on them.
        packages = {name: 3 for name in _SHIPPED}
        packages["Verbara.Sdk.Push"] = 1  # a single line, number 1
        text = _cobertura(packages).replace(
            '<line number="1" hits="1"', '<line number="1" hits="0"')
        self.assertNotIn('hits="1"', text.split('name="Verbara.Sdk.Push"')[1].split("</package>")[0])
        result = self._run(self._write("Cobertura.xml", text))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_ShouldFailNamingIt_WhenAShippedAssemblyIsAbsent(self):
        packages = {name: 3 for name in _SHIPPED if name != "Verbara.Sdk.Push.AspNetCore"}
        result = self._run(self._report(packages))
        self._assert_fails_naming(result, "Verbara.Sdk.Push.AspNetCore")

    def test_ShouldFailNamingIt_WhenAShippedAssemblyHasNoCoverableLine(self):
        packages = {name: 3 for name in _SHIPPED}
        packages["Verbara.Sdk.VoiceAi"] = 0
        result = self._run(self._report(packages))
        self._assert_fails_naming(result, "Verbara.Sdk.VoiceAi")
        self.assertNotIn("Verbara.Sdk.Push.AspNetCore", result.stdout)

    def test_ShouldFailNamingItAsNotShipped_WhenATestHelperIsMeasured(self):
        packages = {name: 3 for name in _SHIPPED}
        packages["Verbara.Sdk.TestInfrastructure.Wire"] = 3
        result = self._run(self._report(packages))
        self._assert_fails_naming(result, "Verbara.Sdk.TestInfrastructure.Wire")
        self.assertIn("not a shipped", result.stdout)

    def test_ShouldFailNamingEach_WhenOneIsAbsentAndAnotherIsNotShipped(self):
        packages = {name: 3 for name in _SHIPPED if name != "Verbara.Sdk.Push.AspNetCore"}
        packages["Verbara.Sdk.TestInfrastructure.Wire"] = 3
        result = self._run(self._report(packages))
        self._assert_fails_naming(
            result, "Verbara.Sdk.Push.AspNetCore", "Verbara.Sdk.TestInfrastructure.Wire")

    def test_ShouldPass_WhenAnExcludedAssemblyIsAbsent(self):
        # Data.Npgsql is in src/ but excluded by the settings: absence is the expected shape.
        result = self._run(self._report({name: 3 for name in _SHIPPED}))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertNotIn("Verbara.Sdk.Data.Npgsql", result.stdout)

    def test_ShouldFailNamingIt_WhenAnExcludedAssemblyIsMeasured(self):
        # Measured although excluded means the settings did not apply to the run.
        packages = {name: 3 for name in _SHIPPED}
        packages["Verbara.Sdk.Data.Npgsql"] = 3
        result = self._run(self._report(packages))
        self._assert_fails_naming(result, "Verbara.Sdk.Data.Npgsql")
        self.assertIn("did not apply", result.stdout)
        self.assertNotIn("not a shipped", result.stdout)

    def test_ShouldStillExpectTheAssembly_WhenAnExcludeEntryNamesOnlySomeOfItsTypes(self):
        # Coverlet drops a whole module only for a `[module]*` entry; any other type part
        # excludes those types and leaves the assembly instrumented.
        settings = self._write(
            "types.runsettings",
            _runsettings(_EXCLUDE + ",[Verbara.Sdk.Push]Verbara.Sdk.Push.Internal.*"))
        packages = {name: 3 for name in _SHIPPED}
        result = self._run(self._report(packages), runsettings=settings)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("4 expected, 4 measured", result.stdout)

        packages.pop("Verbara.Sdk.Push")
        result = self._run(self._report(packages), runsettings=settings)
        self._assert_fails_naming(result, "Verbara.Sdk.Push")
        self.assertIn("does not measure it", result.stdout)

    def test_ShouldHonourAWildcardPattern_WhenAnAssemblyMatchesIt(self):
        # [Verbara.Sdk.Push.*]* excludes Push.AspNetCore but not Push itself.
        settings = self._write(
            "wild.runsettings", _runsettings(_EXCLUDE + ",[Verbara.Sdk.Push.*]*"))
        packages = {name: 3 for name in _SHIPPED if name != "Verbara.Sdk.Push.AspNetCore"}
        result = self._run(self._report(packages), runsettings=settings)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("3 expected, 3 measured", result.stdout)

        packages.pop("Verbara.Sdk.Push")
        result = self._run(self._report(packages), runsettings=settings)
        self._assert_fails_naming(result, "Verbara.Sdk.Push")

    def test_ShouldNotExpectATestHelperInSrc_WhenTheTestInfrastructureWildcardMatchesIt(self):
        self._add_project("Verbara.Sdk.TestInfrastructure.Wire")
        result = self._run(self._report({name: 3 for name in _SHIPPED}))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("4 expected, 4 measured", result.stdout)

    def test_ShouldFail_WhenTheReportIsMissing(self):
        result = self._run(os.path.join(self._tmp, "absent.xml"))
        self._assert_fails_naming(result)

    def test_ShouldFail_WhenTheReportIsUnparsable(self):
        report = self._write("Cobertura.xml", "<coverage><packages>")
        self._assert_fails_naming(self._run(report))

    def test_ShouldFail_WhenTheReportHasNoPackages(self):
        result = self._run(self._report({}))
        self._assert_fails_naming(result, *_SHIPPED)

    def test_ShouldFail_WhenTheRunsettingsIsMissing(self):
        report = self._report({name: 3 for name in _SHIPPED})
        result = self._run(report, runsettings=os.path.join(self._tmp, "absent.runsettings"))
        self._assert_fails_naming(result)

    def test_ShouldFail_WhenTheRunsettingsIsUnparsable(self):
        report = self._report({name: 3 for name in _SHIPPED})
        settings = self._write("broken.runsettings", "<RunSettings><DataCollectionRunSettings>")
        self._assert_fails_naming(self._run(report, runsettings=settings))

    def test_ShouldFail_WhenTheRunsettingsHasNoExclude(self):
        # The settings the lane reads always exclude test assemblies; none read means the
        # file is not the one coverage ran with.
        report = self._report({name: 3 for name in _SHIPPED})
        settings = self._write("bare.runsettings", _runsettings(exclude=None))
        result = self._run(report, runsettings=settings)
        self._assert_fails_naming(result)
        self.assertIn("no <Exclude>", result.stdout)

    def test_ShouldFail_WhenSrcHasNoProject(self):
        # Liveness: an empty expected set must not read as a pass.
        empty = os.path.join(self._tmp, "empty-src")
        os.mkdir(empty)
        # An empty report too, so only the liveness check can fail the run.
        result = self._run(self._report({}), src=empty)
        self._assert_fails_naming(result)
        self.assertIn("an empty set cannot pass", result.stdout)

    def test_ShouldFail_WhenTheReportIsNotCobertura(self):
        report = self._write("Cobertura.xml", _runsettings())
        result = self._run(report)
        self._assert_fails_naming(result)
        self.assertIn("not a Cobertura report", result.stdout)

    def test_ShouldFail_WhenAPackageHasNoName(self):
        text = _cobertura({name: 3 for name in _SHIPPED}).replace(
            '<package name="Verbara.Sdk.Push" ', "<package ", 1)
        result = self._run(self._write("Cobertura.xml", text))
        self._assert_fails_naming(result)
        self.assertIn("without a name", result.stdout)

    def test_ShouldFail_WhenSrcIsMissing(self):
        result = self._run(
            self._report({name: 3 for name in _SHIPPED}), src=os.path.join(self._tmp, "nope"))
        self._assert_fails_naming(result)


if __name__ == "__main__":
    unittest.main()
