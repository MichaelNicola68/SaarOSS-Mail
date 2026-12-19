"""Synthetische Prüfungen der Windows-Abgrenzung; kein Netzwerkzugriff."""
import csv
import hashlib
import json
import pathlib
import tempfile
import unittest
import zipfile

from NuGetManifest import APP, build_manifest

VERSION = "0.5.0-alpha2.12"

class ManifestTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = pathlib.Path(self.temp.name)
        self.project = self.root / "source"
        self.release = self.root / "release"
        self.output = self.root / "proof"
        self.release.mkdir()
        obj = self.project / "src" / APP / "obj"
        obj.mkdir(parents=True)
        self.assets = {
            "targets": {f"net10.0/{rid}": {"Example/1.0.0": {"type": "package"}}
                        for rid in ("win-x64", "linux-x64")},
            "project": {"frameworks": {"net10.0": {"dependencies": {"Example": {}}}}}}
        (obj / "project.assets.json").write_text(json.dumps(self.assets))
        self.checksums = {}
        self.make_package("win-x64")

    def make_package(self, rid, *, wrong_version=False, missing_hello=False, extra_package=False):
        name = f"SaarOSS-Mail-{VERSION}-Avalonia-{rid}"
        target = f".NETCoreApp,Version=v10.0/{rid}"
        libraries = {
            "Example/1.0.0": {"type": "package"},
            f"runtimepack.Microsoft.NETCore.App.Runtime.{rid}/10.0.16": {"type": "runtimepack"},
        }
        if rid == "win-x64":
            libraries["runtimepack.Microsoft.Windows.SDK.NET.Ref/10.0.19041.0"] = {"type": "runtimepack"}
        if extra_package:
            libraries["Unrestored/1.0.0"] = {"type": "package"}
        document = {"runtimeTarget": {"name": target}, "libraries": libraries,
                    "targets": {target: {f"{APP}/{'0.1.0' if wrong_version else VERSION}": {}}}}
        path = self.release / f"{name}.zip"
        with zipfile.ZipFile(path, "w") as archive:
            archive.writestr(f"{name}/{APP}.deps.json", json.dumps(document))
            if rid == "win-x64" and not missing_hello:
                archive.writestr(f"{name}/WindowsHello/SaarOSS.Mail.Platform.WindowsHello.deps.json",
                                 json.dumps({"runtimeTarget": {"name": ".NETCoreApp,Version=v10.0"},
                                             "libraries": {"Example/1.0.0": {"type": "package"}}}))
        self.checksums[path.name] = hashlib.sha256(path.read_bytes()).hexdigest()
        (self.release / "SHA256SUMS.txt").write_text(
            "".join(f"{h}  {n}\n" for n,h in self.checksums.items()))
        return path

    def build(self, only=True):
        build_manifest(self.project, self.output, VERSION, self.release, windows_only=only)
        with (self.output / "Abhaengigkeiten.tsv").open() as f:
            rows = list(csv.DictReader(f, delimiter="\t"))
        return json.loads((self.output / "Build-Nachweis.json").read_text()), rows

    def test_windows_only(self):
        evidence, rows = self.build()
        self.assertEqual(evidence["pruefumfang"], "windows-only")
        self.assertEqual(set(evidence["plattformen"]), {"win-x64"})
        self.assertEqual({row["Plattform"] for row in rows}, {"win-x64"})
        self.assertEqual(len(rows), 3)
        self.assertIn("Microsoft.NETCore.App.Runtime.win-x64", {r["Paket"] for r in rows})

    def test_combined_requires_linux(self):
        with self.assertRaises((KeyError, FileNotFoundError)):
            self.build(False)
        self.assertFalse((self.output / "Build-Nachweis.json").exists())

    def test_combined_still_works(self):
        self.make_package("linux-x64")
        evidence, rows = self.build(False)
        self.assertEqual(evidence["pruefumfang"], "windows-linux")
        self.assertEqual(set(evidence["plattformen"]), {"win-x64", "linux-x64"})
        self.assertEqual(len(rows), 5)

    def test_windows_only_does_not_open_linux(self):
        self.make_package("linux-x64").write_bytes(b"defektes Linux-Paket")
        evidence, rows = self.build()
        self.assertEqual(set(evidence["plattformen"]), {"win-x64"})

    def test_tampered_windows_archive_rejected(self):
        (self.release / f"SaarOSS-Mail-{VERSION}-Avalonia-win-x64.zip").write_bytes(b"tampered")
        with self.assertRaisesRegex(ValueError, "SHA-256"):
            self.build()

    def test_wrong_version_rejected(self):
        self.make_package("win-x64", wrong_version=True)
        with self.assertRaisesRegex(ValueError, "Laufzeitmetadaten"):
            self.build()

    def test_missing_hello_rejected(self):
        self.make_package("win-x64", missing_hello=True)
        with self.assertRaisesRegex(ValueError, "Laufzeitkomponenten"):
            self.build()

    def test_unrestored_dependency_rejected(self):
        self.make_package("win-x64", extra_package=True)
        with self.assertRaisesRegex(ValueError, "nicht konsistent"):
            self.build()

if __name__ == "__main__":
    unittest.main(verbosity=2)
