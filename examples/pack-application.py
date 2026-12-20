"""Pack a reviewed application profile and selected host pairs, without the planner or workspace."""
import argparse
import hashlib
import json
from pathlib import Path
import tempfile
import zipfile


def pack(descriptor, profile, pairs, output):
    if output.exists():
        raise ValueError("Choose a new output file.")
    metadata = json.loads(descriptor.read_bytes())
    files = {}

    def add(source, name):
        if source.is_symlink() or source.name.startswith("."):
            raise ValueError(f"Unexpected hidden file or link: {source}")
        if source.is_dir():
            children = sorted(source.iterdir())
            if not children:
                raise ValueError(f"Empty directory in application inputs: {source}")
            for child in children:
                add(child, name + "/" + child.name)
        elif source.is_file() and name not in files:
            files[name] = source
        else:
            raise ValueError(f"Missing or duplicate input: {source}")

    app = json.loads((profile / "application.json").read_bytes())
    add(profile / "application.json", "profile/application.json")
    for folder, prefix in [(profile, "profile"), *((pair, "pairs/" + pair.name) for pair in pairs)]:
        if folder != profile:
            add(folder / "name", prefix + "/name")
        for key in ("recipe", "preset", "inventory", "catalog", "mappings", app["baseline"], app["reference"]):
            add(folder / (key + ".json"), prefix + "/" + key + ".json")
        for target in json.loads((folder / "recipe.json").read_bytes())["targets"]:
            for key in ("context", "packageFeed", "baseLayout"):
                if key not in target:
                    continue
                path = target[key]
                if any(part in ("", ".", "..", "cli") for part in path.split("/")) or ":" in path or "\\" in path:
                    raise ValueError("Use relative input paths.")
                source = folder / path
                if key == "packageFeed" and not source.exists():
                    continue  # A host may provide all its features without any package archives.
                add(source, prefix + "/" + path)

    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as temp:
        archive = Path(temp) / "application.zip"
        with zipfile.ZipFile(archive, "w") as bundle:
            entries = []
            for name, path in sorted(files.items()):
                digest = hashlib.sha256()
                with path.open("rb") as source, bundle.open(name, "w") as dest:
                    while chunk := source.read(1024 * 1024):
                        digest.update(chunk)
                        dest.write(chunk)
                entries.append(dict(path=name, sha256=digest.hexdigest(), mode=path.stat().st_mode & 0o777))
            manifest = dict(metadata, schema="rivetline/application-1", files=entries,
                            plannerRevision=(profile / "revision").read_text().strip())
            bundle.writestr(zipfile.ZipInfo("bundle.json"), json.dumps(manifest, indent=2, sort_keys=True))
        archive.rename(output)
    print(f"{output} ({len(files)} inputs)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("descriptor", type=Path)
    parser.add_argument("profile", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--pair", dest="pairs", type=Path, action="append", default=[])
    pack(**vars(parser.parse_args()))
