"""Rebind the existing ACS Scheduling capability to the published Foundation example."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import stat
import struct
import tempfile
import zipfile


def read(path):
    return json.loads(path.read_bytes())


def write(path, data):
    path.write_text(json.dumps(data, indent=2) + "\n")


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def context_hash(folder):
    digest = hashlib.sha256()

    def append(*parts):
        for part in parts:
            encoded = part.encode()
            digest.update(struct.pack(">I", len(encoded)))
            digest.update(encoded)

    def visit(path, name):
        if path.is_symlink():
            raise ValueError(f"{path} is a symbolic link")
        mode = str(stat.S_IMODE(path.stat().st_mode) & 0o777)
        if path.is_dir():
            append("directory", name, mode)
            for child in sorted(path.iterdir(), key=lambda item: item.name):
                visit(child, name + "/" + child.name)
        else:
            append("file", name, mode, "sha256:" + sha256(path.read_bytes()))

    visit(folder, ".")
    return digest.hexdigest()


def stage(pilot, example, output, hosted=False):
    if output.exists():
        raise SystemExit("Choose a new host pair directory.")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as temp:
        folder = Path(temp) / "pair"
        folder.mkdir()
        (folder / "name").write_text("Elsa Foundation · Backend and Studio\n")
        recipe = read(example / "distribution.recipe.json")
        if hosted:
            # Use only the published AMD64 targets, with the same contexts and pinned inventories.
            recipe = read(example / "distribution.multi-platform.recipe.json")
            recipe["targets"] = [t for t in recipe["targets"] if t["platform"] == "linux/amd64"]
            contract = read(Path(__file__).parent / "host-contracts/foundation/contract.json")
            if (recipe["source"] != contract["source"] or
                    [t["context"] for t in recipe["targets"]] != ["backend", "studio"] or
                    [t["baseImage"] for t in recipe["targets"]] != [h["image"] for h in contract["hosts"]]):
                raise ValueError("Use the reviewed Foundation example matching the host contract.")
            if (pilot / "revision").read_text().strip() != "4a983cc25de987364993d1dc23cd019b575ccc88":
                raise ValueError("Stage the reviewed Keelchart revision first.")
            shutil.copyfile(pilot / "revision", folder / "revision")
            shutil.copytree(pilot / "cli", folder / "cli", ignore=shutil.ignore_patterns("*.pdb"))
            app = read(Path(__file__).with_name("application.json"))
            app.update(name="Elsa 4 Foundation", targets={"server": "Backend", "studio": "Studio"},
                       description="Build Elsa Core with JavaScript, workflow design and management. Add Scheduling if needed.",
                       readiness=None)
            write(folder / "application.json", app)
        revision = recipe["source"]["revision"]
        preset = read(pilot / "preset.json")
        inventory = read(pilot / "inventory.json")
        mappings = read(pilot / "mappings.json")
        preset["revision"] = inventory["revision"] = mappings["presetRevision"] = revision
        mappings["revision"] = revision
        addon, = {pkg["id"] for rule in mappings["rules"] for pkg in rule["packages"]}
        if len(recipe["targets"]) != 2 or len(preset["targets"]) != 2:
            raise ValueError("Both inputs must describe exactly two hosts.")
        for role, spec, target in zip(("backend", "studio"), recipe["targets"], preset["targets"]):
            key = target["id"]
            context = folder / key
            shutil.copytree(example / role, context)
            feed = "archives/" + key + "/" + target["packageSource"]
            shutil.copytree(example / "archives" / role, folder / feed)
            lock = read(example / spec["packageInventory"])
            if role == "backend":
                selected, = (pkg for pkg in lock["packages"] if pkg["id"] == addon)
                pin = {"id": addon, "version": selected["version"], "sha512": selected["hash"].removeprefix("sha512:")}
                archive = folder / feed / f'{addon}.{pin["version"]}.nupkg'.lower()
                host, = (host for host in inventory["hosts"] if host["id"] == target["host"])
                host["available"] = [pin]
                for rule in mappings["rules"]:
                    rule["packages"] = [pin]
                    for asset in rule["assets"]:
                        with zipfile.ZipFile(archive) as package:
                            asset["sha256"] = sha256(package.read(asset["entry"]))
                        (context / "profile-activities" / Path(asset["destination"]).name).unlink()
                (context / "app").mkdir()
                (context / "profile-activities").rename(context / "app/profile-activities")
                dockerfile = context / "Dockerfile"
                dockerfile.write_text(dockerfile.read_text().replace("app:app profile-activities/", "app:app app/profile-activities/"))
                shell = read(context / "shells.json")
                features = shell["CShells"]["Shells"]["default"]["Features"]
                features.pop("KernelActivitiesScheduling")
                for feature in target["disabled"]:
                    features[feature] = False
                features["WorkflowsRuntimeKernelOptionalHttpHosting"]["PreparedStandaloneStarts"] = False
                write(context / "shells.json", shell)
                lock["packages"].remove(selected)
            else:
                (context / "profile").mkdir()
            profile = "app" if key == "server" else "profile"
            write(context / profile / "nuplane.lock.json", lock)
            if hosted:
                # The worker extracts ZIP directories with the default Unix directory mode.
                for path in [context, *context.rglob("*")]:
                    if path.is_symlink():
                        raise ValueError("Unexpected symbolic link in the build context.")
                    path.chmod(0o755 if path.is_dir() else 0o644)
            target.update(platform=spec["platform"], baseImage=spec["baseImage"], contextSha256=context_hash(context),
                          packages=[{"id": pkg["id"], "version": pkg["version"],
                                     "sha512": pkg["hash"].removeprefix("sha512:")} for pkg in lock["packages"]])
            spec.update(name=key, context=key, packageFeed=feed, packageInventory=f"{key}/{profile}/nuplane.lock.json")

        write(folder / "recipe.json", recipe)
        shutil.copyfile(pilot / "catalog.json", folder / "catalog.json")
        for key, document in (("preset", preset), ("inventory", inventory), ("mappings", mappings)):
            write(folder / (key + ".json"), document)
        for key in ("core", "scheduling"):
            intent = read(pilot / (key + ".json"))
            for name in ("preset", "inventory", "mappings"):
                path = folder / (name + ".json")
                intent[name].update(revision=read(path)["revision"], sha256=sha256(path.read_bytes()))
            write(folder / (key + ".json"), intent)
        folder.rename(output)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for argument in ("pilot", "example", "output"):
        parser.add_argument(argument, type=Path)
    parser.add_argument("--hosted", action="store_true", help="Stage a standalone operator profile for Linux AMD64.")
    stage(**vars(parser.parse_args()))
