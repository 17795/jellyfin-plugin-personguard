import hashlib
import json
import os
import re
from pathlib import Path
from zipfile import ZipFile


def update_manifest(manifest_path, release_dir, project, tag):
    release = json.loads((release_dir / "release.json").read_text(encoding="utf-8"))
    if release["tag_name"] != tag or release["draft"] or release["prerelease"]:
        raise ValueError(f"Expected a stable release for {tag}")

    package = release_dir / f"{project}-{tag}.zip"
    asset = next(a for a in release["assets"] if a["name"] == package.name)
    with ZipFile(package) as archive:
        archive.getinfo(f"{project}.dll")
        metadata = json.loads(archive.read("meta.json"))

    version = metadata["version"]
    if version != f"{tag}.0" or not re.fullmatch(r"[0-9]+(?:\.[0-9]+){3}", metadata["targetAbi"]):
        raise ValueError("Invalid plugin version or target ABI in meta.json")

    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    plugin = next((p for p in manifest if p["guid"] == metadata["guid"]), None)
    if plugin is None:
        raise ValueError("Plugin GUID does not match the catalog")

    versions = plugin["versions"]
    versions[:] = [v for v in versions if v["version"] != version]
    versions.append({
        "version": version,
        "changelog": (release["body"] or "").strip() or metadata.get("changelog", ""),
        "targetAbi": metadata["targetAbi"],
        "sourceUrl": asset["browser_download_url"],
        "checksum": hashlib.md5(package.read_bytes()).hexdigest(),
        "timestamp": release["published_at"],
    })
    versions.sort(key=lambda v: tuple(map(int, v["version"].split("."))), reverse=True)
    manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


if __name__ == "__main__":
    update_manifest(Path("manifest.json"), Path(os.environ["RUNNER_TEMP"]),
                    os.environ["PLUGIN_PROJECT"], os.environ["TAG"])
