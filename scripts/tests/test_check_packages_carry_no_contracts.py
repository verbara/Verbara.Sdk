"""Unit tests for scripts/ci/check-packages-carry-no-contracts.py.

The vendored provider contracts under contracts/ are third-party material under their own licences
(one of them CC-BY-4.0) and must never ship in a package. The check opens every .nupkg the pack step
produced and fails on an entry under contracts/, or on any entry whose bytes equal a file under
contracts/ wherever it was packed. Packages are built here as small zip files.
"""
import os
import subprocess
import sys
import tempfile
import unittest
import zipfile

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "ci", "check-packages-carry-no-contracts.py")


class CheckPackagesCarryNoContractsTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.root = self._tmp.name
        self.contracts = os.path.join(self.root, "contracts")
        self.artifacts = os.path.join(self.root, "artifacts")
        os.makedirs(os.path.join(self.contracts, "acme"))
        os.makedirs(self.artifacts)
        self.write(os.path.join(self.contracts, "acme", "asyncapi.yml"), b"asyncapi: 2.6.0\n")
        self.write(os.path.join(self.contracts, "acme", "LICENSE"), b"Attribution 4.0 International\n")
        self.write(os.path.join(self.contracts, "README.md"), b"Repository-only material.\n")

    @staticmethod
    def write(path, data):
        with open(path, "wb") as handle:
            handle.write(data)

    def package(self, name, entries):
        with zipfile.ZipFile(os.path.join(self.artifacts, name), "w") as archive:
            for entry, data in entries.items():
                archive.writestr(entry, data)

    def run_check(self):
        return subprocess.run([sys.executable, _SCRIPT, self.artifacts, self.contracts],
                              capture_output=True, text=True, check=False)

    def test_ShouldPass_WhenNoPackageCarriesContractMaterial(self):
        self.package("Acme.Sdk.1.0.0.nupkg", {"lib/net10.0/Acme.Sdk.dll": b"MZ", "LICENSE": b"MIT License\n",
                                              "NOTICE": b"notice\n", "THIRD-PARTY-NOTICES.md": b"notices\n"})
        self.package("Acme.Sdk.Tts.1.0.0.nupkg", {"lib/net10.0/Acme.Sdk.Tts.dll": b"MZ"})
        result = self.run_check()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("2 package(s)", result.stdout)
        self.assertIn("0 contracts/ entries", result.stdout)

    def test_ShouldFail_WhenAPackageHasAnEntryUnderContracts(self):
        self.package("Acme.Sdk.1.0.0.nupkg", {"lib/net10.0/Acme.Sdk.dll": b"MZ",
                                              "contracts/acme/scope.json": b"{}\n"})
        result = self.run_check()
        self.assertEqual(result.returncode, 1)
        self.assertIn("Acme.Sdk.1.0.0.nupkg", result.stdout)
        self.assertIn("contracts/acme/scope.json", result.stdout)

    def test_ShouldFail_WhenAPackageHasAContractsEntryUnderAnotherRoot(self):
        self.package("Acme.Sdk.1.0.0.nupkg", {"content/contracts/acme/notes.txt": b"x\n"})
        result = self.run_check()
        self.assertEqual(result.returncode, 1)
        self.assertIn("content/contracts/acme/notes.txt", result.stdout)

    def test_ShouldFail_WhenAPackageCarriesAContractsFileUnderAnotherName(self):
        self.package("Acme.Sdk.1.0.0.nupkg", {"lib/net10.0/Acme.Sdk.dll": b"MZ",
                                              "build/spec.yml": b"asyncapi: 2.6.0\n"})
        result = self.run_check()
        self.assertEqual(result.returncode, 1)
        self.assertIn("build/spec.yml", result.stdout)
        self.assertIn(os.path.join("acme", "asyncapi.yml"), result.stdout)

    def test_ShouldFail_WhenNoPackageWasProduced(self):
        result = self.run_check()
        self.assertEqual(result.returncode, 1)
        self.assertIn("no .nupkg", result.stdout)

    def test_ShouldFail_WhenTheContractsTreeIsMissingOrEmpty(self):
        self.package("Acme.Sdk.1.0.0.nupkg", {"lib/net10.0/Acme.Sdk.dll": b"MZ"})
        empty = os.path.join(self.root, "empty")
        os.makedirs(empty)
        for contracts in (os.path.join(self.root, "absent"), empty):
            with self.subTest(contracts=contracts):
                result = subprocess.run([sys.executable, _SCRIPT, self.artifacts, contracts],
                                        capture_output=True, text=True, check=False)
                self.assertEqual(result.returncode, 1)
                self.assertIn("contracts", result.stdout)

    def test_ShouldFail_WhenAPackageIsNotAReadableArchive(self):
        self.write(os.path.join(self.artifacts, "Broken.1.0.0.nupkg"), b"not a zip")
        result = self.run_check()
        self.assertEqual(result.returncode, 1)
        self.assertIn("Broken.1.0.0.nupkg", result.stdout)

    def test_ShouldIgnoreTheLicenceCopies_WhenAPackageCarriesTheSameBytes(self):
        # A vendored LICENSE copy is a standard text a package may legitimately carry (MIT, Apache-2.0),
        # so identical bytes there are not contract material.
        self.package("Acme.Sdk.1.0.0.nupkg", {"LICENSE": b"Attribution 4.0 International\n"})
        result = self.run_check()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
