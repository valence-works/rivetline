"""Stage the opt-in native Essentials profile from a trusted Keelchart checkout and local OCI image."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile


REVISION = "99e131e10df2d28ffadc818c596f488a955723f1"


def native(keelchart, work):
    trial = keelchart / "conformance/essentials-postgresql"
    sys.path.insert(0, str(trial))
    from projection import enrollment, review
    from qualify import docker

    receipt = json.loads((trial / "native-receipt.json").read_bytes())
    image = receipt["imageIndex"]
    facts = enrollment(docker, work, "Host=localhost;Database=metadata", receipt)
    review(work, facts, False, receipt)
    # Retain the original OCI index, Nuplane package set and lock. Only overlay shell selections.
    docker("image", "save", "-o", str(work / "image.tar"), image)
    container = docker("create", "--pull=never", "--network", "none", image)
    try:
        docker("cp", container + ":/app/profile/shells.json", str(work / "shells.json"))
    finally:
        docker("rm", "-v", container)
    shell = json.loads((work / "shells.json").read_bytes())
    features = shell["CShells"]["Shells"]["default"]["Features"]
    for key in ("ActorDecisionsWorkflows", "DecisionsEntityFrameworkCore"):
        del features[key]
    return image, shell, "elsa-workflows/elsa-foundation", receipt["elsaChange"]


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
    return image, shell, "valence-works/keelchart", REVISION


def stage(checkout, root, work, synthetic):
    if root.exists():
        raise SystemExit("Choose a fresh output directory.")
    # Keep the planner bytes and the conformance fixtures on the same reviewed revision.
    keelchart = work.parent / "planner"
    archive = work.parent / "planner.zip"
    subprocess.run(["git", "-C", checkout, "archive", "-o", archive, "--format=zip", REVISION,
                    "src", "conformance/shared-persistence", "conformance/essentials-postgresql"], check=True)
    shutil.unpack_archive(archive, keelchart)
    subprocess.run(["dotnet", "build", keelchart / "src/Keelchart.Cli", "-c", "Release"], check=True)
    work.mkdir()
    image, shell, repository, revision = (sample if synthetic else native)(keelchart, work)
    root.mkdir(parents=True)
    shutil.copytree(keelchart / "src/Keelchart.Cli/bin/Release/net10.0", root / "cli")
    (root / "revision").write_text(REVISION)
    profile = json.loads(Path(__file__).with_name("application.json").read_bytes())
    if synthetic:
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
    context.chmod(0o755)
    (context / "Dockerfile").write_text("FROM rivetline-base\nCOPY shells.json /app/profile/shells.json\n")
    (context / "shells.json").write_text(json.dumps(shell, sort_keys=True))
    tree = hashlib.sha256()
    tokens = ["directory", ".", "493"]
    for file in sorted(context.iterdir()):
        file.chmod(0o644)
        tokens.extend(["file", "./" + file.name, "420", "sha256:" + hashlib.sha256(file.read_bytes()).hexdigest()])
    for value in tokens:
        tree.update(len(value).to_bytes(4, "big") + value.encode())

    def read(name):
        return json.loads((work / (name + ".json")).read_bytes())

    def write(name, data):
        raw = json.dumps(data, sort_keys=True, indent=2).encode()
        (root / (name + ".json")).write_bytes(raw)
        return hashlib.sha256(raw).hexdigest()

    base = "local/essentials@" + image
    write("recipe", dict(schemaVersion=1, source=dict(repository="https://github.com/" + repository,
        revision=revision), targets=[dict(name="server", platform="linux/arm64", baseImage=base,
                                         baseLayout="bases/server", context="server")]))
    intent = read("application")["intent"]
    catalog, preset, mappings = read("catalog"), read("preset"), read("mappings")
    # Workflows already needs persistence before the optional Decisions capability is selected.
    catalog.update(id="trial.elsa/approvals", revision="1")
    catalog["capabilities"].append(dict(id="example/workflows-base", title="Run workflows",
                                        contributions=["example/workflows"]))
    preset.update(revision=revision)
    preset["targets"][0].update(baseImage=base, packageSource="baked", contextSha256=tree.hexdigest())
    mappings.update(id="trial.elsa/studio-postgresql", revision="1", presetRevision=revision, catalogId=catalog["id"])
    for name, doc in [("catalog", catalog), ("preset", preset), ("mappings", mappings), ("inventory", read("inventory"))]:
        intent[name] = dict(id=doc["id"], revision=doc["revision"], sha256=write(name, doc))
    write("essentials", dict(intent, capabilities=["example/workflows-base"]))
    write("decisions", intent)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("keelchart", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--sample", action="store_true", help="Use a synthetic scratch base for archive tests.")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as temp:
        stage(args.keelchart.resolve(), args.output.resolve(), Path(temp) / "work", args.sample)
