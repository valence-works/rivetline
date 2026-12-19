"""Create a one-target, review-only Keelchart fixture without the example application."""
import hashlib
import json
from pathlib import Path
import shutil
import sys


def stage(planner, folder):
    folder.mkdir()
    shutil.copytree(planner, folder / "cli")
    (folder / "revision").write_text("fixture")

    def write(path, value):
        file = folder / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(json.dumps(value))
        return hashlib.sha256(file.read_bytes()).hexdigest()

    write("application.json", dict(
        preset="reports", name="Reports", description="Prepare reports.", primary="worker",
        targets={"worker": "Report processor"}, baseline="starter", reference="export",
        capability="Export", descriptionOfCapability="Write a spreadsheet.", configuration="Select a destination.",
        labels={"reports/csv": {"title": "CSV files"}}, manifest="reports.json", runtimeKind="reports.worker",
        assetDirectory="data/plugins", localCatalog="local.reports"))
    shell = write("worker/shells.json", {"CShells": {"Shells": {"default": {"Features": {}}}}})
    (folder / "worker").chmod(0o755)
    (folder / "worker/shells.json").chmod(0o644)
    tree = hashlib.sha256()
    for item in ["directory", ".", "493", "file", "./shells.json", "420", "sha256:" + shell]:
        tree.update(len(item).to_bytes(4, "big") + item.encode())
    # Only the pinned index is needed to review. This fixture cannot produce a runnable image.
    digest = write("index.json", {"schemaVersion": 2, "manifests": []})
    blobs = folder / "bases/worker/blobs/sha256"
    blobs.mkdir(parents=True)
    (folder / "index.json").rename(blobs / digest)
    image = "example.invalid/reports@sha256:" + digest
    platform = "linux/amd64"
    write("recipe.json", dict(schemaVersion=1, source=dict(repository="https://example.invalid/reports", revision="1"),
         targets=[dict(name="worker", platform=platform, baseImage=image, baseLayout="bases/worker",
                       context="worker", packageFeed="archives/worker/data/packages",
                       packageInventory="worker/data/nuplane.lock.json")]))
    intent = dict(schema="keelchart/pilot-1", capabilities=[], enable=[], remove=[], settings=[])

    def pin(kind, **fields):
        data = dict(id="reports/" + kind, revision="1")
        intent[kind] = dict(data, sha256=write(kind + ".json", dict(data, **fields)))

    pin("catalog", capabilities=[dict(id="reports/export", title="Export reports", contributions=["reports/csv"])],
        contributions=[dict(id="reports/csv", revision="1", requires=[])])
    pin("preset", targets=[dict(id="worker", host="reports", platform=platform, baseImage=image,
        contextSha256=tree.hexdigest(), packageSource="data/packages", packages=[], enabled=[], disabled=[])])
    pin("inventory", hosts=[dict(id="reports", available=[], features=[
        dict(id="CsvWriter", manifestId=None, packageId=None, requires=[], publicBooleanSettings=[])])])
    pin("mappings", catalogId="reports/catalog", catalogRevision="1", presetId="reports/preset", presetRevision="1",
        rules=[dict(contribution="reports/csv", target="worker", host="reports", packages=[],
                    features=["CsvWriter"], settings=[], assets=[])])
    write("starter.json", intent)
    write("export.json", dict(intent, capabilities=["reports/export"]))


if __name__ == "__main__":
    stage(Path(sys.argv[1]), Path(sys.argv[2]))
