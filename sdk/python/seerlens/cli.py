"""`seerlens` command: fetches the matching collector build from the GitHub release and runs it."""
import hashlib
import io
import os
import platform
import stat
import subprocess
import sys
import urllib.request
import zipfile
from importlib.metadata import version as pkg_version
from pathlib import Path

REPO = "https://github.com/eladser/seerlens/releases/download"
ZIPS = {
    ("windows", "amd64"): "seerlens-win-x64.zip",
    ("linux", "x86_64"): "seerlens-linux-x64.zip",
    ("linux", "amd64"): "seerlens-linux-x64.zip",
    ("darwin", "arm64"): "seerlens-osx-arm64.zip",
}


def pick_zip():
    return ZIPS.get((platform.system().lower(), platform.machine().lower()))


def fetch(url):
    with urllib.request.urlopen(url, timeout=60) as r:
        return r.read()


def ensure(ver, name):
    exe = "seerlens.exe" if name.startswith("seerlens-win") else "seerlens"
    dest = Path.home() / ".seerlens" / "bin" / ver
    bin_path = dest / exe
    if bin_path.exists():
        return bin_path
    base = f"{REPO}/v{ver}"
    data = fetch(f"{base}/{name}")
    # ponytail: the checksum comes from the same release as the zip, so it catches corrupt
    # downloads, not a tampered release.
    want = None
    for line in fetch(f"{base}/SHA256SUMS").decode().splitlines():
        h, _, f = line.partition("  ")
        if f.strip().lstrip("*") == name:
            want = h.strip()
    got = hashlib.sha256(data).hexdigest()
    if want != got:
        raise SystemExit(f"seerlens: checksum mismatch for {name} (expected {want}, got {got})")
    dest.mkdir(parents=True, exist_ok=True)
    zipfile.ZipFile(io.BytesIO(data)).extractall(dest)
    if os.name != "nt":
        bin_path.chmod(bin_path.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)
    return bin_path


def main():
    name = pick_zip()
    if not name:
        sys.exit(f"seerlens: no prebuilt collector for {platform.system()} {platform.machine()}. "
                 "Use `dotnet tool install -g Seerlens` or `docker run ghcr.io/eladser/seerlens`.")
    bin_path = ensure(pkg_version("seerlens"), name)
    p = subprocess.Popen([str(bin_path), *sys.argv[1:]])
    try:
        sys.exit(p.wait())
    except KeyboardInterrupt:
        # Ctrl+C reaches the collector too; let it shut down instead of printing a traceback
        sys.exit(p.wait())


if __name__ == "__main__":
    main()
