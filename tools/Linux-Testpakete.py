"""Erstellt aus dem geprüften portablen Linux-ZIP ein DEB und optional ein TAR.GZ."""

import argparse
import hashlib
import re
import shutil
import stat
import struct
import subprocess
import sys
import tarfile
import tempfile
import zipfile
from pathlib import Path, PurePosixPath


APP = "SaarOSS.Mail.Desktop.Avalonia"
START_FILES = {APP, "createdump"}
APP_DIR = Path("opt/saaross-mail-avalonia")
DESKTOP_NAME = "de.saaross.MailAvalonia"
ICON = (Path(__file__).resolve().parents[1]
        / "src/SaarOSS.Mail.Desktop.Avalonia/Assets/saaross-mail-windows.png")
DEPENDS = (
    "libc6, libgcc-s1, libstdc++6, libgssapi-krb5-2, "
    "libicu78 | libicu76 | libicu74 | libicu72 | libicu70, "
    "libssl3t64 | libssl3, ca-certificates, tzdata, zlib1g, "
    "libx11-6, libice6, libsm6, libfontconfig1, "
    "libglib2.0-0t64 | libglib2.0-0, libsecret-1-0"
)


def extract_program(source, top, target):
    """Übernimmt reguläre Dateien aus genau dem erwarteten ZIP-Hauptordner."""
    hashes = {}
    with zipfile.ZipFile(source) as bundle:
        for item in bundle.infolist():
            path = PurePosixPath(item.filename)
            kind = stat.S_IFMT(item.external_attr >> 16)
            if (not path.parts or path.parts[0] != top
                    or ".." in path.parts or "\\" in item.filename or ":" in item.filename
                    or kind not in {0, stat.S_IFDIR if item.is_dir() else stat.S_IFREG}):
                raise ValueError(f"Unzulässiger Archivpfad oder Dateityp: {item.filename}")
            if item.is_dir():
                continue
            rel = path.relative_to(top).as_posix()
            if rel == "." or rel in hashes:
                raise ValueError(f"Ungültiger oder doppelter Paketpfad: {rel}")
            destination = target / rel
            destination.parent.mkdir(parents=True, exist_ok=True)
            with bundle.open(item) as incoming, destination.open("xb") as output:
                shutil.copyfileobj(incoming, output)
            destination.chmod(0o755 if rel in START_FILES else 0o644)
            with destination.open("rb") as saved:
                hashes[rel] = hashlib.file_digest(saved, "sha256").digest()
    if not START_FILES <= hashes.keys():
        raise ValueError("Eine Linux-Startdatei fehlt.")
    if "Lizenzen/LICENSE" not in hashes or "Lizenzen/THIRD_PARTY_NOTICES.md" not in hashes:
        raise ValueError("Lizenzdateien fehlen.")
    return hashes


def add_desktop(root):
    applications = root / "usr/share/applications"
    applications.mkdir(parents=True)
    desktop = applications / (DESKTOP_NAME + ".desktop")
    desktop.write_text(
        "[Desktop Entry]\nType=Application\nName=SaarOSS Mail Avalonia\n"
        "Comment=Deutschsprachiger E-Mail-Client der SaarOSS-Testausgabe\n"
        f"Exec=/{APP_DIR.as_posix()}/{APP}\n"
        f"TryExec=/{APP_DIR.as_posix()}/{APP}\n"
        f"Icon={DESKTOP_NAME}\n"
        "Terminal=false\nCategories=Network;Email;\n",
        encoding="utf-8", newline="\n",
    )
    icon = ICON.read_bytes()
    if icon[:16] != b"\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR":
        raise ValueError("Das SaarOSS-Menüsymbol ist kein PNG.")
    width, height = struct.unpack_from(">II", icon, 16)
    icons = root / f"usr/share/icons/hicolor/{width}x{height}/apps"
    icons.mkdir(parents=True)
    (icons / (DESKTOP_NAME + ".png")).write_bytes(icon)


def payload_entries(root):
    return sorted(
        (path for path in root.rglob("*") if path.relative_to(root).parts[0] != "DEBIAN"),
        key=lambda path: path.relative_to(root).as_posix(),
    )


def installed_size(entries):
    # Debian Policy 5.6.20: jede Datei einzeln auf KiB runden, je Verzeichnis 1 KiB.
    # Das Wurzelverzeichnis ist ebenfalls ein TAR-Eintrag.
    return 1 + sum(1 if path.is_dir() else (path.stat().st_size + 1023) // 1024
                   for path in entries)


def write_control(root, entries, version, revision):
    metadata = root / "DEBIAN"
    metadata.mkdir(mode=0o755)
    size = installed_size(entries)
    (metadata / "control").write_text(
        "Package: saaross-mail-avalonia\n"
        f"Version: {version.replace('-', '~', 1)}-{revision}\n"
        "Architecture: amd64\nSection: mail\nPriority: optional\n"
        "Maintainer: SaarOSS-Testpaket <test@example.invalid>\n"
        f"Installed-Size: {size}\nDepends: {DEPENDS}\n"
        "Recommends: gnome-keyring\nHomepage: https://saaross.de\n"
        "Description: SaarOSS Mail Avalonia für isolierte persönliche Tests\n",
        encoding="utf-8", newline="\n",
    )
    with (metadata / "md5sums").open("w", encoding="utf-8", newline="\n") as checksums:
        for path in entries:
            if path.is_file():
                with path.open("rb") as content:
                    digest = hashlib.file_digest(
                        content, lambda: hashlib.md5(usedforsecurity=False)
                    ).hexdigest()
                checksums.write(f"{digest}  {path.relative_to(root).as_posix()}\n")
    return size


def write_tar(destination, root, entries, prefix, executable):
    """Schreibt Standard-TAR-Einträge mit expliziten POSIX-Rechten und root:root."""
    # dpkg supports POSIX ustar, including prefix fields for long paths.
    with tarfile.open(destination, "w:gz", format=tarfile.USTAR_FORMAT, compresslevel=5) as archive:
        for path in [root, *entries]:
            rel = path.relative_to(root).as_posix()
            name = prefix if rel == "." else f"{prefix}/{rel}"
            entry = tarfile.TarInfo(name)
            entry.uname = entry.gname = "root"
            if path.is_dir():
                entry.type = tarfile.DIRTYPE
                entry.mode = 0o755
                archive.addfile(entry)
            else:
                entry.mode = 0o755 if rel in executable else 0o644
                entry.size = path.stat().st_size
                with path.open("rb") as incoming:
                    archive.addfile(entry, incoming)


def ar_member(archive, name, data):
    header = f"{name+'/':<16}{0:<12}{0:<6}{0:<6}{'100644':<8}{len(data):<10}\x60\n"
    archive.write(header.encode("ascii"))
    archive.write(data)
    if len(data) % 2:
        archive.write(b"\n")


def write_deb(temporary, package, root, entries, executable):
    native = shutil.which("dpkg-deb") if sys.platform.startswith("linux") else None
    if native:
        subprocess.run(
            [native, "--root-owner-group", "-Zgzip", "--build", str(root), str(package)],
            check=True,
        )
        return "dpkg-deb --root-owner-group"

    control = temporary / "control.tar.gz"
    data = temporary / "data.tar.gz"
    write_tar(control, root / "DEBIAN", sorted((root / "DEBIAN").iterdir()), ".", set())
    write_tar(data, root, entries, ".", executable)
    with package.open("xb") as archive:
        archive.write(b"!<arch>\n")
        ar_member(archive, "debian-binary", b"2.0\n")
        ar_member(archive, control.name, control.read_bytes())
        ar_member(archive, data.name, data.read_bytes())
    return "AR/TAR-Erstellung aus der vollständigen Verzeichnisstruktur"


def verify_tar(archive, expected, executable, prefix):
    known = set()
    found = set()
    with tarfile.open(fileobj=archive, mode="r|*") as items:
        for entry in items:
            path = PurePosixPath(entry.name)
            if path in known or path in found or (path != prefix and path.parent not in known):
                raise ValueError(f"Doppelter Pfad oder fehlender Elterneintrag: {entry.name}")
            if not path.is_relative_to(prefix) or ".." in path.parts or entry.uid or entry.gid:
                raise ValueError(f"Falscher Archivpfad oder Eigentümer: {entry.name}")
            if entry.isdir():
                if entry.mode != 0o755 or path in expected:
                    raise ValueError(f"Falscher Verzeichniseintrag: {entry.name}")
                known.add(path)
                continue
            if (not entry.isfile() or path not in expected
                    or entry.mode != (0o755 if path in executable else 0o644)):
                raise ValueError(f"Unerwartete Datei oder Rechte: {entry.name}")
            with items.extractfile(entry) as incoming:
                if hashlib.file_digest(incoming, "sha256").digest() != expected[path]:
                    raise ValueError(f"Paketinhalt weicht ab: {entry.name}")
            found.add(path)
    if found != expected.keys():
        raise ValueError("Unvollständiges Paket.")
    return len(known)


def verify_deb(package, expected, executable):
    with package.open("rb") as archive:
        if archive.read(8) != b"!<arch>\n":
            raise ValueError("DEB hat keinen gültigen AR-Header.")
        for name in ("debian-binary", "control.tar.gz", "data.tar.gz"):
            header = archive.read(60)
            if (len(header) != 60 or header[58:] != b"\x60\n"
                    or header[:16].decode("ascii").strip().rstrip("/") != name):
                raise ValueError(f"Unerwarteter DEB-Eintrag: {name}")
            size = int(header[48:58])
            if name == "debian-binary":
                if size != 4 or archive.read(size) != b"2.0\n":
                    raise ValueError("Ungültige DEB-Formatversion.")
            elif name == "control.tar.gz":
                archive.seek(size + size % 2, 1)
            else:
                return verify_tar(archive, expected, executable, PurePosixPath("."))
    raise ValueError("DEB-Nutzdaten fehlen.")


def build(source, version, revision, output, only_deb):
    top = f"SaarOSS-Mail-{version}-Avalonia-linux-x64"
    deb = output / f"{top}-pkg{revision}.deb"
    output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output) as temp:
        temporary = Path(temp)
        root = temporary / "paket"
        hashes = extract_program(source, top, root / APP_DIR)
        add_desktop(root)
        entries = payload_entries(root)
        executable = {f"{APP_DIR.as_posix()}/{name}" for name in START_FILES}
        expected = {PurePosixPath(APP_DIR.as_posix()) / rel: value for rel, value in hashes.items()}
        for path in [root, *entries]:
            rel = path.relative_to(root).as_posix()
            if path.is_dir():
                path.chmod(0o755)
            else:
                path.chmod(0o755 if rel in executable else 0o644)
                if PurePosixPath(rel) not in expected:
                    with path.open("rb") as incoming:
                        expected[PurePosixPath(rel)] = hashlib.file_digest(incoming, "sha256").digest()
        size = write_control(root, entries, version, revision)
        for path in (root / "DEBIAN").iterdir():
            path.chmod(0o644)
        package = temporary / deb.name
        method = write_deb(temporary, package, root, entries, executable)
        directories = verify_deb(package, expected, set(map(PurePosixPath, executable)))

        if not only_deb:
            portable = temporary / f"{top}.tar.gz"
            app_root = root / APP_DIR
            write_tar(portable, app_root, sorted(app_root.rglob("*")), top, START_FILES)
            with portable.open("rb") as archive:
                verify_tar(archive, {PurePosixPath(top) / rel: value for rel, value in hashes.items()},
                           {PurePosixPath(top) / name for name in START_FILES}, PurePosixPath(top))
            portable.replace(output / portable.name)
        package.replace(deb)
    print(f"{deb.name}: {method}.")
    print(f"{len(hashes)} Programmdateien, {directories} Verzeichniseinträge inklusive Wurzel, "
          f"Installed-Size {size} KiB; Daten und Startrechte geprüft.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("zip", type=Path)
    parser.add_argument("version")
    parser.add_argument("--debian-revision", type=int, default=1)
    parser.add_argument("--output-dir", type=Path)
    parser.add_argument("--nur-deb", action="store_true")
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+-(?:alpha[0-9]+(?:\.[0-9]+)?|beta[0-9]+)", args.version):
        parser.error("Die Version muss eine numerische Alpha- oder Beta-Versionskennung sein.")
    if args.debian_revision < 1:
        parser.error("Die Debian-Revision muss mindestens 1 sein.")
    source = args.zip.resolve()
    build(source, args.version, args.debian_revision,
          args.output_dir.resolve() if args.output_dir else source.parent, args.nur_deb)
