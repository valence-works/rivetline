"""Verify a Rivetline archive and add Docker import metadata to a copy."""

import hashlib
import io
import json
from pathlib import Path
import shutil
import sys
import tarfile


def prepare(receipt: Path, original: Path, loadable: Path, tag: str) -> dict:
    target, = json.loads(receipt.read_text())["targets"]
    sha256 = hashlib.sha256()
    with original.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            sha256.update(chunk)
    if "sha256:" + sha256.hexdigest() != target["archiveSha256"]:
        raise ValueError(f"{original.name} does not match the recorded archive digest.")

    def path(digest: str) -> str:
        return "blobs/sha256/" + digest.split(":")[1]

    with tarfile.open(original, "r") as source:
        manifest = json.load(source.extractfile(path(target["imageManifestDigest"])))
    shutil.copyfile(original, loadable)
    with tarfile.open(loadable, "a") as archive:
        data = json.dumps([{
            "Config": path(target["configDigest"]),
            "RepoTags": [tag],
            "Layers": [path(layer["digest"]) for layer in manifest["layers"]],
        }]).encode()
        entry = tarfile.TarInfo("manifest.json")
        entry.size = len(data)
        archive.addfile(entry, io.BytesIO(data))
    return target


if __name__ == "__main__":
    receipt, original, loadable, tag = sys.argv[1:]
    prepare(Path(receipt), Path(original), Path(loadable), tag)
