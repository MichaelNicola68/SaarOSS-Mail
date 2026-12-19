"""Erstellt das Linux-Mint-USB-Paket aus einem Release-ZIP oder verifizierten Paketen."""

import argparse
import hashlib
import shutil
import stat
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def existing_packages(source, output, version):
    hashes = {}
    for line in (source / "SHA256SUMS.txt").read_text(encoding="utf-8-sig").splitlines():
        value, name = line.split("  ", 1)
        if name in hashes:
            raise ValueError(f"Doppelte Prüfsumme für {name}")
        hashes[name] = value.lower()
    prefix = f"SaarOSS-Mail-{version}-Avalonia-linux-x64"
    debs = list(source.glob(prefix + "-pkg*.deb"))
    if len(debs) != 1:
        raise ValueError("Für dieses Release muss genau ein korrigiertes DEB vorliegen.")
    for path in [*debs, source / (prefix + ".tar.gz")]:
        if digest(path) != hashes.get(path.name):
            raise ValueError(f"Ungeprüftes Linux-Paket: {path.name}")
        shutil.copyfile(path, output / path.name)


def package_usb(source, version, destination):
    tools = Path(__file__).resolve().parent
    destination.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=destination.parent) as temp:
        temporary = Path(temp)
        root = temporary / "SaarOSS-Mail-Linux"
        shutil.copytree(tools / "linux-usb", root)
        if source.is_dir():
            existing_packages(source, root, version)
        else:
            subprocess.run(
                [sys.executable, str(tools / "Linux-Testpakete.py"), str(source),
                 version, "--output-dir", str(root)],
                check=True,
            )
        files = sorted(root.iterdir(), key=lambda path: path.name)
        hashes = {path.name: digest(path) for path in files}
        manifest = root / "SHA256SUMS.txt"
        manifest.write_text("".join(f"{value}  {name}\n" for name, value in hashes.items()),
                            encoding="ascii", newline="\n")
        archive = temporary / destination.name
        with zipfile.ZipFile(archive, "x") as bundle:
            bundle.write(root, root.name)
            for path in [*files, manifest]:
                entry = zipfile.ZipInfo.from_file(path, f"{root.name}/{path.name}")
                entry.create_system = 3
                mode = 0o755 if path.suffix == ".sh" else 0o644
                entry.external_attr = (stat.S_IFREG | mode) << 16
                with path.open("rb") as source_file, bundle.open(entry, "w") as member:
                    shutil.copyfileobj(source_file, member)
        with zipfile.ZipFile(archive) as verify:
            expected = {root.name + "/"} | {f"{root.name}/{path.name}" for path in [*files, manifest]}
            if len(verify.namelist()) != len(expected) or set(verify.namelist()) != expected:
                raise ValueError("Das USB-ZIP enthält unerwartete Pfade.")
            if verify.read(f"{root.name}/{manifest.name}") != manifest.read_bytes():
                raise ValueError("Die archivierte Prüfsummenliste weicht ab.")
            for name, value in hashes.items():
                if name.endswith(".sh") and stat.S_IMODE(verify.getinfo(f"{root.name}/{name}").external_attr >> 16) != 0o755:
                    raise ValueError(f"Ausführungsberechtigung fehlt: {name}")
                with verify.open(f"{root.name}/{name}") as entry:
                    if hashlib.file_digest(entry, "sha256").hexdigest() != value:
                        raise ValueError(f"Abweichender ZIP-Inhalt: {name}")
        archive.replace(destination)
    print(f"{destination.name}: ein Hauptordner und {len(files) + 1} geprüfte Dateien.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="Portables Linux-ZIP oder Ordner mit geprüften DEB- und TAR.GZ-Paketen")
    parser.add_argument("version")
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    package_usb(args.source.resolve(), args.version, args.destination.resolve())
