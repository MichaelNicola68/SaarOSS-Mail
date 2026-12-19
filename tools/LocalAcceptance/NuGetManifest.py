"""Erstellt die versionsgebundene NuGet-Prüfliste aus verifizierten Release-Paketen."""

import argparse
import csv
import hashlib
import json
import pathlib
import zipfile


VERSION = "0.5.0-alpha2.1"
APP = "SaarOSS.Mail.Desktop.Avalonia"
ARCHIVES = {
    "win-x64": "dbc559c3008c1c137cd48f15346fd87e703fd2da6b5c4995c086efcc0dff466a",
    "linux-x64": "7516e73dbb31a3f430b817285371c5da0028c63f70fe5b31f910e77dcce01abf",
}


def build_manifest(project: pathlib.Path, output: pathlib.Path, version: str, release: pathlib.Path,
                   windows_only: bool = False) -> None:
    assets = json.loads((project / "src" / APP / "obj" / "project.assets.json").read_bytes())
    if version == VERSION:
        old_inventory = release / "Pruefpaket-Arbeit/SaarOSS-Mail-Windows-Pruefung/Pruefdaten/NuGet-Paketbestand.tsv"
        prior = {line.replace("\t", "/") for line in old_inventory.read_text("utf-8-sig").splitlines()}
        checksums = {f"SaarOSS-Mail-{version}-Avalonia-{rid}.zip": digest for rid, digest in ARCHIVES.items()}
    else:
        prior = None
        checksums = {}
        for line in (release / "SHA256SUMS.txt").read_text("utf-8-sig").splitlines():
            digest, name = line.split("  ", 1)
            if name in checksums:
                raise ValueError(f"Doppelte Prüfsumme für {name}.")
            checksums[name] = digest.lower()

    records = []
    evidence = {}
    platforms = ("win-x64",) if windows_only else tuple(ARCHIVES)
    for rid in platforms:
        archive = release / f"SaarOSS-Mail-{version}-Avalonia-{rid}.zip"
        checksum = checksums[archive.name]
        with archive.open("rb") as file:
            if hashlib.file_digest(file, "sha256").hexdigest() != checksum:
                raise ValueError(f"{archive.name} stimmt nicht mit der freigegebenen SHA-256-Prüfsumme überein.")
        products, runtime, documents = set(), set(), {}
        with zipfile.ZipFile(archive) as package:
            paths = [name for name in package.namelist() if name.endswith(".deps.json")]
            names = {pathlib.PurePosixPath(name).name for name in paths}
            expected = {f"{APP}.deps.json"}
            if rid == "win-x64":
                expected.add("SaarOSS.Mail.Platform.WindowsHello.deps.json")
            if len(paths) != len(expected) or names != expected:
                raise ValueError(f"Unerwartete Laufzeitkomponenten für {rid}.")
            for path in paths:
                contents = package.read(path)
                documents[path] = hashlib.sha256(contents).hexdigest()
                deps = json.loads(contents)
                target = deps["runtimeTarget"]["name"]
                for package_version, library in deps["libraries"].items():
                    if library["type"] == "package":
                        products.add(package_version)
                    if library["type"] == "runtimepack":
                        runtime.add(package_version.removeprefix("runtimepack."))
                if pathlib.PurePosixPath(path).name == f"{APP}.deps.json":
                    if target.split("/")[-1] != rid or f"{APP}/{version}" not in deps["targets"][target]:
                        raise ValueError(f"Die Laufzeitmetadaten gehören nicht zu {version} für {rid}.")
        restored = {name for name, metadata in assets["targets"][f"net10.0/{rid}"].items()
                    if metadata["type"] == "package"}
        runtime_prefix = f"Microsoft.NETCore.App.Runtime.{rid}/"
        runtime_versions = [row[len(runtime_prefix):] for row in runtime if row.startswith(runtime_prefix)]
        if len(runtime_versions) != 1 or len(runtime) != (2 if rid == "win-x64" else 1):
            raise ValueError(f"Die Laufzeitpakete für {rid} konnten nicht eindeutig ermittelt werden.")
        if (prior is not None and restored != prior) or products - restored:
            raise ValueError(f"Der gelieferte Bestand und die archivierte Auflösung sind nicht konsistent für {rid}.")
        direct = assets["project"]["frameworks"]["net10.0"]["dependencies"]
        for item in sorted(restored | runtime, key=str.casefold):
            name, package_version = item.split("/")
            origin = "Laufzeit" if item in runtime else "Ausgeliefert" if item in products else "Aufloesung"
            records.append((rid, "Direkt" if name in direct else "Transitiv", origin, name, package_version))
        evidence[rid] = {"archiv": archive.name, "sha256": checksum, "laufzeitmetadaten": documents,
                         "geprueftePaketversionen": len(restored | runtime),
                         "ausgelieferteNuGetPakete": len(products), "zusaetzlicheAufloesungspakete": len(restored - products),
                         "eingebundeneLaufzeitUndSdkPakete": sorted(runtime)}

    output.mkdir(parents=True, exist_ok=True)
    with (output / "Abhaengigkeiten.tsv").open("w", encoding="ascii", newline="") as file:
        writer = csv.writer(file, delimiter="\t", lineterminator="\n")
        writer.writerow(("Plattform", "Bezug", "Herkunft", "Paket", "Version"))
        writer.writerows(records)
    (output / "Build-Nachweis.json").write_text(json.dumps({"version": version, "pruefumfang": "windows-only" if windows_only else "windows-linux",
                                                           "plattformen": evidence},
                                                         indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("project", type=pathlib.Path)
    parser.add_argument("output", type=pathlib.Path)
    parser.add_argument("--version", default=VERSION)
    parser.add_argument("--release", type=pathlib.Path)
    parser.add_argument("--windows-only", action="store_true", help="Nur die Windows-Ausgabe prüfen.")
    args = parser.parse_args()
    release = args.release or args.project / "artifacts" / f"Avalonia-{args.version}"
    build_manifest(args.project, args.output, args.version, release, windows_only=args.windows_only)
