"""Builds a release: artifacts/filmodex-<version>.zip and its entry in manifest.json.

    python3 tools/release.py          build the ZIP and update the manifest
    python3 tools/release.py --check  build again and compare with the manifest, change nothing

The version comes from the plugin's .csproj, the changelog from CHANGELOG.md.
The same source and the same .NET SDK always give the same ZIP.
"""
import hashlib, json, re, subprocess, sys, tempfile, zipfile
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "src/Jellyfin.Plugin.Filmodex/Jellyfin.Plugin.Filmodex.csproj"
MANIFEST = ROOT / "manifest.json"
DLL = "Jellyfin.Plugin.Filmodex.dll"
RELEASES = "https://github.com/0jarek/filmodex-plugin/releases/download"


def tag(name):
    return re.search(f"<{name}>(.+?)</{name}>", PROJECT.read_text())[1]


def number(version):
    """0.10.0.0 is newer than 0.9.2.0: compare numbers, not text."""
    return tuple(int(part) for part in version.split("."))


def changelog(version):
    """Heading and body of the section '## 0.10.0-beta' (or '## 0.10.0')."""
    found = re.search(rf"^## ({re.escape(version)}(?:-[a-z0-9.]+)?)\b[^\n]*\n(.*?)(?=^## |\Z)", (ROOT / "CHANGELOG.md").read_text(), re.S | re.M)
    if not found:
        sys.exit(f"CHANGELOG.md has no section for {version}")
    return found[1], found[2].strip()


def build(folder):
    """Compiles from scratch, so that nothing left from an earlier build gets into the file."""
    subprocess.run(["dotnet", "build", PROJECT, "-c", "Release", "-o", folder, "--no-incremental", "--nologo", "-v", "q"], check=True, stdout=sys.stderr)
    return (Path(folder) / DLL).read_bytes()


def pack(dll, target):
    # A fixed date and no compression: the ZIP depends only on the DLL.
    entry = zipfile.ZipInfo(DLL, (1980, 1, 1, 0, 0, 0))
    entry.external_attr = 0o644 << 16
    entry.create_system = 3
    with zipfile.ZipFile(target, "w", zipfile.ZIP_STORED) as z:
        z.writestr(entry, dll)


def main():
    check = sys.argv[1:] == ["--check"]
    if sys.argv[1:] and not check:
        sys.exit(__doc__)
    version = tag("Version")
    release, notes = changelog(version)
    name = f"filmodex-{version}.zip"
    with tempfile.TemporaryDirectory() as folder:
        dll = build(folder)
        for word in (str(ROOT), str(Path.home()), Path.home().name):
            if len(word) > 3 and (word.encode() in dll or word.encode("utf-16-le") in dll):
                sys.exit("The DLL contains a path or an account name from this computer")
        fresh = Path(folder) / name
        pack(dll, fresh)
        data = fresh.read_bytes()
    manifest = json.loads(MANIFEST.read_text())
    versions = manifest[0]["versions"]
    old = next((v for v in versions if v["version"] == tag("AssemblyVersion")), None)
    checksum = hashlib.md5(data).hexdigest()  # Jellyfin requires MD5
    entry = {
        "version": tag("AssemblyVersion"),
        "changelog": notes,
        "targetAbi": re.search(r'"Jellyfin\.Controller" Version="([0-9.]+)"', PROJECT.read_text())[1] + ".0",
        "sourceUrl": f"{RELEASES}/v{release}/{name}",
        "checksum": checksum,
        # Unchanged file, unchanged date.
        "timestamp": old["timestamp"] if old and old["checksum"] == checksum else datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }
    if check:
        sys.exit(0 if entry == old else f"manifest.json differs: {json.dumps(entry, ensure_ascii=False, indent=2)}")
    manifest[0]["versions"] = sorted([entry] + [v for v in versions if v is not old], key=lambda v: number(v["version"]), reverse=True)
    MANIFEST.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n")
    (ROOT / "artifacts").mkdir(exist_ok=True)
    (ROOT / "artifacts" / name).write_bytes(data)
    print(f"artifacts/{name}\nMD5     {checksum}\nSHA-256 {hashlib.sha256(data).hexdigest()}\ntag     v{release}")


main()
