#!/usr/bin/env python3
"""Erstellt und verifiziert ein lokales SaarOSS-Prüfarchiv."""
import argparse
import hashlib
import pathlib
import re
import shutil
import stat
import zipfile


SAFE_NAME = re.compile(r"[A-Za-z0-9._/-]+\Z")
EXECUTABLES = {"pruefung.sh", "start.sh", "Laufzeit/LinuxPruefer", "Laufzeit/TlsPruefer", "Laufzeit/SaarOSS.Mail.Desktop.Avalonia"}


def has_link(path: pathlib.Path) -> bool:
    data = path.lstat()
    return stat.S_ISLNK(data.st_mode) or bool(getattr(data, "st_file_attributes", 0) & 0x400)


def hashes(root: pathlib.Path) -> dict[str, str]:
    result: dict[str, str] = {}
    seen: set[str] = set()
    for path in sorted(root.rglob("*")):
        if has_link(path):
            raise ValueError(f"Umleitung im Prüfarchiv: {path.name}")
        if not path.is_file():
            continue
        name = path.relative_to(root).as_posix()
        if name == "SHA256SUMS.txt":
            continue
        if not SAFE_NAME.fullmatch(name) or name.casefold() in seen:
            raise ValueError(f"Unerwarteter Archivname: {name}")
        seen.add(name.casefold())
        with path.open("rb") as item:
            result[name] = hashlib.file_digest(item, "sha256").hexdigest()
    return result


def manifest_text(items: dict[str, str]) -> str:
    return "".join(f"{digest}  {name}\n" for name, digest in items.items())


def verify(archive: pathlib.Path, root: pathlib.Path) -> int:
    released = hashes(root)
    prefix = root.name + "/"
    expected = {prefix + name for name in released} | {prefix + "SHA256SUMS.txt"}
    with zipfile.ZipFile(archive) as package:
        if set(package.namelist()) != expected or len(package.namelist()) != len(expected):
            raise ValueError("Archivstruktur oder Anzahl der Dateien weicht ab.")
        if package.read(prefix + "SHA256SUMS.txt").decode("ascii") != manifest_text(released):
            raise ValueError("Das Manifest im Archiv weicht ab.")
        for name, sha256 in released.items():
            info = package.getinfo(prefix + name)
            mode = (info.external_attr >> 16) & 0o777
            if mode != (0o755 if name in EXECUTABLES else 0o644):
                raise ValueError(f"Unerwartete Dateirechte: {name}")
            with package.open(info) as item:
                if hashlib.file_digest(item, "sha256").hexdigest() != sha256:
                    raise ValueError(f"Abweichende Datei: {name}")
    return len(expected)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=pathlib.Path)
    parser.add_argument("archive", type=pathlib.Path)
    parser.add_argument("--nur-pruefen", action="store_true")
    parser.add_argument("--manifest", action="store_true")
    args = parser.parse_args()
    if args.root.name not in {
        "SaarOSS-Mail-Windows-Pruefung", "SaarOSS-Mail-Linux-Pruefung", "SaarOSS-Mail-NuGet-Sicherheitspruefung",
        "SaarOSS-Mail-0.5.0-alpha2.2-Abschlusspruefung", "SaarOSS-Mail-Linux-Komplettpruefung", "SaarOSS-Mail-Linux-TLS-Pruefung"
    }:
        raise ValueError("Der einzige Hauptordner muss seinen vorgesehenen Namen tragen.")
    if not args.root.is_dir() or has_link(args.root):
        raise ValueError("Ungueltiger Hauptordner")
    if args.manifest or not args.nur_pruefen:
        path = args.root / "SHA256SUMS.txt"
        if path.exists() and has_link(path):
            raise ValueError("Umgeleitete Prüfsummenliste")
        path.write_text(manifest_text(hashes(args.root)), encoding="ascii", newline="\n")
    if args.manifest:
        return
    if not args.nur_pruefen:
        with zipfile.ZipFile(args.archive, "x", zipfile.ZIP_DEFLATED, compresslevel=5) as package:
            names = list(hashes(args.root)) + ["SHA256SUMS.txt"]
            for name in names:
                source = args.root / name
                entry = zipfile.ZipInfo.from_file(source, args.root.name + "/" + name)
                entry.create_system = 3
                entry.external_attr = (stat.S_IFREG | (0o755 if name in EXECUTABLES else 0o644)) << 16
                entry.compress_type = zipfile.ZIP_DEFLATED
                with source.open("rb") as data, package.open(entry, "w") as member:
                    shutil.copyfileobj(data, member)
    count = verify(args.archive, args.root)
    with args.archive.open("rb") as source:
        digest = hashlib.file_digest(source, "sha256").hexdigest()
    sidecar = args.archive.with_suffix(args.archive.suffix + ".sha256")
    line = f"{digest}  {args.archive.name}\n"
    if args.nur_pruefen:
        if sidecar.read_text(encoding="ascii") != line:
            raise ValueError("SHA-256-Datei des ZIP weicht ab.")
    else:
        sidecar.write_text(line, encoding="ascii", newline="\n")
    print(f"{count} verifizierte Dateien unter {args.root.name} · SHA-256 {digest}")


if __name__ == "__main__":
    main()
