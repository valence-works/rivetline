"""Restore a populated Studio workspace into an isolated container."""

import io
import json
import os
from pathlib import Path
import subprocess
import sys
import zipfile

from test_studio import api, build, docker, request, wait_for_studio
from test_studio_resolution import reject


def snapshot(origin):
    return {path: api(origin, "/" + path) for path in ("bases", "package-sources", "editions", "dependency-source-rules")}


def backup(origin):
    with request(origin, "/api/workspace-backup") as response:
        assert "rivetline-workspace-" in response.headers["Content-Disposition"]
        assert response.headers["Cache-Control"] == "no-store"
        return response.read()


def modify(archive, change):
    result = io.BytesIO()
    with zipfile.ZipFile(io.BytesIO(archive)) as original, zipfile.ZipFile(result, "w") as updated:
        for name in original.namelist():
            updated.writestr(name, change(name, original.read(name)))
    return result.getvalue()


def normalized(snapshot):
    return {key: sorted(json.dumps(item, sort_keys=True) for item in values) for key, values in snapshot.items()}


def verify(origin, worker, proof):
    proof.mkdir()
    original = snapshot(origin)
    data = backup(origin)
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        manifest = json.loads(archive.read("workspace.json"))
        assert manifest["bases"] and manifest["sources"] and manifest["recipes"] and manifest["sourceRules"]
        assert manifest["reviews"] and any(item["kind"] == "Source" for item in manifest["archives"])
        assert any(source["deletedPackages"] for source in manifest["sources"])
        assert any(recipe["startup"] for recipe in manifest["recipes"])
        assert "fixture-read-token" not in archive.read("workspace.json").decode()
        assert "deploy-read-token" not in archive.read("workspace.json").decode()
        assert len(archive.namelist()) == len(manifest["archives"]) + 1
        tampered = next(name for name in archive.namelist() if name.endswith(".nupkg"))

    worker_info, = json.loads(docker("inspect", worker, capture_output=True).stdout)
    socket = next(mount["Source"] for mount in worker_info["Mounts"] if mount["Destination"] == "/var/run/docker.sock")
    name = f"rivetline-backup-proof-{os.getpid()}"
    container = docker("run", "-d", "--name", name, "-p", "127.0.0.1::8080", "--env", f"BUILDX_BUILDER={name}",
                       "--volume", f"{socket}:/var/run/docker.sock", worker_info["Config"]["Image"],
                       capture_output=True).stdout.strip()
    try:
        port = docker("port", container, "8080/tcp", capture_output=True).stdout.strip().rsplit(":", 1)[1]
        target = f"http://127.0.0.1:{port}"
        wait_for_studio(target)
        empty = snapshot(target)
        assert not empty["editions"] and len(empty["bases"]) == len(empty["package-sources"]) == 1

        reject(target, "/workspace-backup", b"This is not a zip.", "Choose a valid Rivetline workspace backup")
        corrupt = modify(data, lambda name, content: content + b"bad" if name == tampered else content)
        reject(target, "/workspace-backup", corrupt, "failed verification")
        assert snapshot(target) == empty

        result = api(target, "/workspace-backup", data)
        assert result["bases"] == len(manifest["bases"]) and result["sources"] == len(manifest["sources"])
        assert result["recipes"] == len(manifest["recipes"]) and result["archives"] == len(manifest["archives"])
        assert result["copies"] == 0 and result["credentialsRequired"] > 0 and not result["keptSourceRules"]
        assert normalized(snapshot(target)) == normalized(original)
        assert api(target, "/builds") == []

        approved = next(recipe for recipe in original["editions"] if recipe["dependencyReviewId"] and not recipe["archived"])
        restored_build = build(target, approved)
        original_build = next(item for item in api(origin, f"/editions/{approved['id']}/builds") if item["status"] == "Verified")
        assert restored_build["receipt"]["targets"][0]["packages"] == original_build["receipt"]["targets"][0]["packages"]
        assert restored_build["receipt"]["lockSha256"] == original_build["receipt"]["lockSha256"]

        again = api(target, "/workspace-backup", data)
        assert not any(again[field] for field in ("bases", "sources", "recipes", "archives", "copies"))
        assert normalized(snapshot(target)) == normalized(original)

        # A conflicting source and its linked recipes are copied once, leaving the current catalog and routing intact.
        item = manifest["sources"][0]
        api(target, f"/package-sources/{item['id']}/archive", {"archived": not item["archived"]})
        # Select a referenced source to exercise both review provenance and startup feed references when present.
        recipe = next(recipe for recipe in manifest["recipes"] if recipe["sourceId"] != "00000000-0000-0000-0000-000000000000")
        source = next(source for source in manifest["sources"] if source["id"] == recipe["sourceId"])
        api(target, f"/package-sources/{source['id']}/archive", {"archived": not source["archived"]})
        rules = [{"sourceId": "00000000-0000-0000-0000-000000000000", "pattern": "Backup.TestOnly"}]
        assert api(target, "/dependency-source-rules", rules) == rules
        changes = snapshot(target)
        result = api(target, "/workspace-backup", data)
        assert result["sources"] >= 1 and result["recipes"] >= 1 and result["copies"] >= 2
        assert result["keptSourceRules"]
        after = snapshot(target)
        assert after["dependency-source-rules"] == rules
        for group in ("bases", "package-sources", "editions"):
            assert all(item in after[group] for item in changes[group])
        imported = next(item for item in after["editions"] if item["name"] == recipe["name"] + " (imported)")
        copied_source = next(item for item in after["package-sources"] if item["id"] == imported["sourceId"])
        assert copied_source["id"] != source["id"] and copied_source["archived"] == source["archived"]
        again = api(target, "/workspace-backup", data)
        assert not any(again[field] for field in ("bases", "sources", "recipes", "archives", "copies"))
        assert snapshot(target) == after
    finally:
        docker("rm", "-f", container, stdout=subprocess.DEVNULL)
        subprocess.run(["docker", "rm", "-f", f"buildx_buildkit_{name}0"], capture_output=True)
        subprocess.run(["docker", "volume", "rm", f"buildx_buildkit_{name}0_state"], capture_output=True)

    (proof / "result.txt").write_text(
        "A fresh worker restored the workspace catalog, recipes, source rules, uploaded archives, approved graph, "
        "and startup policy. The restored approved recipe built with the feeds stopped and produced the original lock. "
        "Invalid and tampered backups were rejected without changes. Conflicting records were copied once, "
        "and reimporting added no duplicates. Private feed credentials and build history stayed outside the ZIP.\n")
    print((proof / "result.txt").read_text(), flush=True)


if __name__ == "__main__":
    origin, worker, evidence = sys.argv[1:]
    verify(origin, worker, Path(evidence).resolve())
