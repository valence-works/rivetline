"""Stage a synthetic application for tests of logical connections."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
import tempfile


REVISION = "9762c503069393554ee25f221f7d868c2df89912"


def sample(keelchart, work):
    # Exercise planning and archive assembly without distributing an application image.
    for name in ("application", "preset", "catalog", "mappings", "inventory"):
        shutil.copy(keelchart / "conformance/shared-persistence" / (name + ".json"), work)
    (work / "Dockerfile").write_text("FROM scratch\nCOPY marker /marker\n")
    (work / "marker").write_text("Synthetic example only")
    subprocess.run(["docker", "buildx", "build", "--platform=linux/arm64", "--provenance=false",
                    "--output=type=oci,dest=" + str(work / "image.tar"), str(work)], check=True)
    with tarfile.open(work / "image.tar") as archive:
        image = json.load(archive.extractfile("index.json"))["manifests"][0]["digest"]
    shell = {"CShells": {"Shells": {"default": {"Features": {"WorkflowStore": {}}}}}}
    return image, shell


def build_planner(checkout, folder):
    # Keep the planner bytes and the conformance fixtures on the same reviewed revision.
    keelchart = folder / "planner"
    archive = folder / "planner.zip"
    subprocess.run(["git", "-C", checkout, "archive", "-o", archive, "--format=zip", REVISION,
                    "src", "conformance/shared-persistence"], check=True)
    shutil.unpack_archive(archive, keelchart)
    subprocess.run(["dotnet", "build", keelchart / "src/Keelchart.Cli", "-c", "Release"], check=True)
    return keelchart


def add_planner(keelchart, root):
    shutil.copytree(keelchart / "src/Keelchart.Cli/bin/Release/net10.0", root / "cli")
    (root / "revision").write_text(REVISION)


def context_hash(folder):
    """Set portable file modes and return the hash that Rivetline computes for a build context."""
    tree = hashlib.sha256()

    def visit(path, name):
        path.chmod(0o755 if path.is_dir() else 0o644)
        tokens = ["directory", name, "493"] if path.is_dir() else \
            ["file", name, "420", "sha256:" + hashlib.sha256(path.read_bytes()).hexdigest()]
        for value in tokens:
            tree.update(len(value).to_bytes(4, "big") + value.encode())
        if path.is_dir():
            for child in sorted(path.iterdir(), key=lambda item: item.name):
                visit(child, name + "/" + child.name)

    visit(folder, ".")
    return tree.hexdigest()


def approvals_catalog(keelchart):
    """Workflows already needs persistence before the optional Decisions capability is selected."""
    catalog = json.loads((keelchart / "conformance/shared-persistence/catalog.json").read_bytes())
    catalog.update(id="trial.elsa/approvals", revision="1")
    catalog["capabilities"].append(dict(id="example/workflows-base", title="Run workflows",
                                        contributions=["example/workflows"]))
    return catalog


def stage(checkout, root, work):
    if root.exists():
        raise SystemExit("Choose a fresh output directory.")
    keelchart = build_planner(checkout, work.parent)
    work.mkdir()
    image, shell = sample(keelchart, work)
    root.mkdir(parents=True)
    add_planner(keelchart, root)
    profile = json.loads(Path(__file__).with_name("application.json").read_bytes())
    profile.update(name="Synthetic approvals", description="Test logical connections without an application runtime.")
    (root / "application.json").write_text(json.dumps(profile))
    layout = root / "bases/server"
    layout.mkdir(parents=True)
    with tarfile.open(work / "image.tar") as archive:
        for member in archive:
            if member.isfile() and re.fullmatch(r"oci-layout|index\.json|blobs/sha256/[0-9a-f]{64}", member.name):
                dest = layout / member.name
                dest.parent.mkdir(parents=True, exist_ok=True)
                with dest.open("xb") as target:
                    shutil.copyfileobj(archive.extractfile(member), target)
    if image not in [m["digest"] for m in json.loads((layout / "index.json").read_bytes())["manifests"]]:
        raise ValueError("Docker must preserve the pinned OCI index.")
    context = root / "server"
    context.mkdir()
    (context / "Dockerfile").write_text("FROM rivetline-base\nCOPY shells.json /app/profile/shells.json\n")
    (context / "shells.json").write_text(json.dumps(shell, sort_keys=True))

    def read(name):
        return json.loads((work / (name + ".json")).read_bytes())

    def write(name, data):
        raw = json.dumps(data, sort_keys=True, indent=2).encode()
        (root / (name + ".json")).write_bytes(raw)
        return hashlib.sha256(raw).hexdigest()

    base = "local/essentials@" + image
    write("recipe", dict(schemaVersion=1, source=dict(repository="https://github.com/valence-works/keelchart",
        revision=REVISION), targets=[dict(name="server", platform="linux/arm64", baseImage=base,
                                         baseLayout="bases/server", context="server")]))
    intent = read("application")["intent"]
    catalog, preset, mappings = approvals_catalog(keelchart), read("preset"), read("mappings")
    preset.update(revision=REVISION)
    preset["targets"][0].update(baseImage=base, packageSource="baked", contextSha256=context_hash(context))
    mappings.update(id="trial.elsa/studio-postgresql", revision="1", presetRevision=REVISION, catalogId=catalog["id"])
    for name, doc in [("catalog", catalog), ("preset", preset), ("mappings", mappings), ("inventory", read("inventory"))]:
        intent[name] = dict(id=doc["id"], revision=doc["revision"], sha256=write(name, doc))
    write("essentials", dict(intent, capabilities=["example/workflows-base"]))
    write("decisions", intent)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("keelchart", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as temp:
        stage(args.keelchart.resolve(), args.output.resolve(), Path(temp) / "work")
