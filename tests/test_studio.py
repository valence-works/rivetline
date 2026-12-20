"""Verify two Studio editions and replay a downloaded lock through the CLI."""

import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile

from prepare_docker_archive import prepare

STOCK = "00000000-0000-0000-0000-000000000000"


def request(origin, path, body=None):
    headers = {"X-Rivetline-Studio": "1", "Content-Type": "application/octet-stream" if isinstance(body, bytes) else "application/json"}
    data = body if isinstance(body, bytes) or body is None else json.dumps(body).encode()
    try:
        return urllib.request.urlopen(urllib.request.Request(origin + path, data=data, headers=headers), timeout=30)
    except urllib.error.HTTPError as error:
        if error.code == 503:
            raise
        raise RuntimeError(f"{path}: HTTP {error.code} {error.read().decode()}") from error


def api(origin, path, body=None):
    with request(origin, "/api" + path, body) as response:
        return json.load(response)


def wait_for_studio(origin):
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        try:
            return api(origin, "/settings")
        except (urllib.error.URLError, ConnectionError, TimeoutError):
            time.sleep(1)
    raise TimeoutError("The Studio worker did not become available.")


def build(origin, edition):
    return wait_for_build(origin, api(origin, f"/editions/{edition['id']}/builds", {}))


def wait_for_build(origin, job):
    deadline = time.monotonic() + 180
    while time.monotonic() < deadline:
        job = api(origin, "/builds/" + job["id"])
        if job["status"] == "Verified":
            print(f"{job['edition']['name']} verified: {job['receipt']['targets'][0]['imageManifestDigest']}", flush=True)
            return job
        if job["status"] not in ("Queued", "Running"):
            raise AssertionError(job)
        time.sleep(1)
    raise TimeoutError(f"Still waiting for {job['edition']['name']}: {job}")


def expect_error(origin, path, body, expected):
    try:
        api(origin, path, body)
    except RuntimeError as error:
        assert expected in str(error), error
    else:
        raise AssertionError(f"{path} accepted an unavailable item.")


def package_fixture(id, dependency=None):
    data = io.BytesIO()
    requires = f'<dependencies><dependency id="{dependency}" version="[1.0.0]" /></dependencies>' if dependency else ""
    with zipfile.ZipFile(data, "w") as archive:
        archive.writestr(f"{id}.nuspec", f"<package><metadata><id>{id}</id><version>1.0.0</version>"
                         f"<authors>Fixture</authors><description>Trash regression</description>{requires}</metadata></package>")
        archive.writestr("lib/net10.0/_._", "")
    return data.getvalue()


def verify_deleted_dependency(origin, settings, source, source_path, archive_path):
    dependency = "Rivetline.Trash.Dependency"
    leaf = api(origin, source_path + "/packages", package_fixture(dependency))
    root = api(origin, source_path + "/packages", package_fixture("Rivetline.Trash.Root", dependency))
    rules = api(origin, "/dependency-source-rules")
    api(origin, "/dependency-source-rules", [{"sourceId": source["id"], "pattern": "*"}])
    review_request = {"baseId": STOCK, "sourceId": source["id"], "platform": settings["defaultPlatform"], "packages": [root]}
    try:
        api(origin, archive_path, {"package": leaf, "archived": True})
        expect_error(origin, "/dependency-reviews", review_request, dependency)
        api(origin, archive_path, {"package": leaf, "archived": False})
        review = api(origin, "/dependency-reviews", review_request)
        assert {item["id"] for item in review["packages"]} == {root["id"], dependency}
    finally:
        api(origin, "/dependency-source-rules", rules)


def verify_trash_deletion(origin, settings, package_bytes, build):
    preview = "/trash/delete-preview"
    delete = "/trash/delete"
    source = api(origin, "/package-sources", {"name": "Temporary purge source"})
    source_path = "/package-sources/" + source["id"]
    package = api(origin, source_path + "/packages", package_bytes)
    recipe = api(origin, "/editions", {"name": "Temporary purge recipe", "platform": settings["defaultPlatform"],
                                     "sourceId": source["id"], "packages": [package]})
    source_item = {"kind": "PackageSource", "id": source["id"]}
    recipe_item = {"kind": "Recipe", "id": recipe["id"]}
    version_item = {"kind": "PackageVersion", "id": source["id"], "package": package}
    build_item = {"kind": "Build", "id": build["id"]}
    expect_error(origin, preview, {"items": [source_item]}, "Trash changed")

    api(origin, source_path + "/packages/archive", {"package": package, "archived": True})
    api(origin, source_path + "/archive", {"archived": True})
    blocked = api(origin, preview, {"items": [source_item, version_item]})
    assert len(blocked["entries"]) == 2
    assert all(recipe["name"] in entry["blockedBy"] for entry in blocked["entries"])
    expect_error(origin, delete, {"items": [source_item, version_item], "fingerprint": blocked["fingerprint"]},
                 "no items ready")

    api(origin, "/editions/" + recipe["id"] + "/archive", {"archived": True})
    api(origin, "/builds/" + build["id"] + "/archive", {"archived": True})
    selected = {"items": [source_item, recipe_item, build_item]}
    plan = api(origin, preview, selected)
    assert {entry["item"]["kind"] for entry in plan["entries"]} == {"Recipe", "PackageSource", "Build"}
    assert all(entry["blockedBy"] is None for entry in plan["entries"])
    assert any("Studio package archive" in detail for entry in plan["entries"] for detail in entry["details"])

    api(origin, "/editions/" + recipe["id"] + "/archive", {"archived": False})
    expect_error(origin, delete, selected | {"fingerprint": plan["fingerprint"]}, "Trash changed")
    assert any(item["id"] == source["id"] for item in api(origin, "/package-sources"))
    assert api(origin, "/builds/" + build["id"])["archived"]

    api(origin, "/editions/" + recipe["id"] + "/archive", {"archived": True})
    whole_trash = api(origin, preview, {"all": True})
    assert len(whole_trash["entries"]) > len(selected["items"])
    plan = api(origin, preview, selected)
    result = api(origin, delete, selected | {"fingerprint": plan["fingerprint"]})
    assert {item["id"] for item in result["deleted"]} == {source["id"], recipe["id"], build["id"]}
    assert not result["cleanupPending"]
    expect_error(origin, "/builds/" + build["id"], None, "HTTP 404")
    expect_error(origin, source_path + "/packages", None, "HTTP 404")
    assert all(item["id"] != recipe["id"] for item in api(origin, "/editions"))


def download(origin, job, kind, output):
    with request(origin, f"/api/builds/{job['id']}/downloads/{kind}") as response, output.open("wb") as stream:
        shutil.copyfileobj(response, stream)


def docker(*args, **options):
    return subprocess.run(["docker", *args], check=True, text=True, **options)


def run_image(receipt, original, expected_status, proof):
    tag = f"rivetline-studio-proof:{os.getpid()}-{expected_status}"
    loadable = proof / f"loadable-{expected_status}.tar"
    target = prepare(receipt, original, loadable, tag)
    docker("load", "--input", str(loadable))
    loadable.unlink()
    # Docker's classic store identifies the image by config. Its OCI store uses the manifest.
    for digest in (target["imageManifestDigest"], target["configDigest"]):
        found = subprocess.run(["docker", "image", "inspect", digest], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        if found.returncode == 0:
            docker("tag", digest, tag)
            break
    else:
        raise AssertionError("Docker did not load the verified image.")

    container = docker("run", "-d", "--network", "none", "--pull", "never", tag, capture_output=True).stdout.strip()
    try:
        deadline = time.monotonic() + 35
        while time.monotonic() < deadline:
            ready = subprocess.run(["docker", "exec", container, "dotnet", "CShells.Host.dll", "--health-probe"],
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            if ready.returncode == 0:
                try:
                    response = docker(
                        "exec", container, "bash", "-ec",
                        "exec 3<>/dev/tcp/127.0.0.1/8080; "
                        "printf 'GET /demo/hello HTTP/1.1\\r\\nHost: localhost\\r\\nConnection: close\\r\\n\\r\\n' >&3; cat <&3",
                        capture_output=True, timeout=10,
                    ).stdout
                except subprocess.CalledProcessError:
                    docker("logs", container)
                    raise
                assert re.match(rf"HTTP/1\.1 {expected_status} ", response), response
                if expected_status == 200:
                    assert "Hello from a NuGet feature." in response, response
                print(f"{tag}: /demo/hello returned HTTP {expected_status} with networking disabled.", flush=True)
                return
            time.sleep(1)
        docker("logs", container)
        raise TimeoutError("The stock CShells host did not become ready.")
    finally:
        docker("rm", "-f", container, stdout=subprocess.DEVNULL)
        subprocess.run(["docker", "image", "rm", tag], stdout=subprocess.DEVNULL, check=False)


def verify(origin, cli, proof):
    proof.mkdir()
    settings = wait_for_studio(origin)
    assert api(origin, "/editions") == [], "Start this test against a fresh Compose workspace."
    assert api(origin, "/package-sources") == [], "The Hello package is private to the sample workflow."
    hello = api(origin, "/editions", {"name": "Hello", "platform": settings["defaultPlatform"], "helloEnabled": True})
    original = build(origin, hello)
    assert original["receipt"].get("source") is None
    identity = original["receipt"]["application"]
    assert identity["id"] == hello["id"]
    assert identity["version"] == "0.0.0+sha256." + identity["contentSha256"][7:19]
    assert not api(origin, "/builds")[0].get("output")
    events = original["output"]
    assert events[0]["step"] == "Queued"
    assert [entry["step"] for entry in events[-3:]] == ["Assembly", "ArtifactVerification", "Verified"]
    assert events[-2]["target"] == "hello" and sum(line["step"] == "Verified" for line in events) == 1
    sample_bundle = proof / "hello.zip"
    download(origin, original, "bundle", sample_bundle)
    with zipfile.ZipFile(sample_bundle) as archive:
        package_bytes = archive.read("feed/nuplane.imagebuilder.examples.hello.0.1.0-preview.2.nupkg")
    image = api(origin, "/bases", {"name": "Approved Hello Host", "reference": settings["baseImage"],
                                     "platforms": [settings["defaultPlatform"]]})
    source = api(origin, "/package-sources", {"name": "Release packages"})
    package = api(origin, f"/package-sources/{source['id']}/packages", package_bytes)

    base = api(origin, f"/editions/{hello['id']}/duplicate", {"name": "Hello Base"})
    assert base["helloEnabled"] is True
    base = api(origin, f"/editions/{base['id']}", {
        **base, "helloEnabled": False, "baseId": image["id"], "sourceId": source["id"], "packages": [package]
    })
    source_path = f"/package-sources/{source['id']}"
    archive_path = source_path + "/packages/archive"
    verify_deleted_dependency(origin, settings, source, source_path, archive_path)
    deleted = {"package": package, "archived": True}
    assert api(origin, archive_path, deleted)["deletedPackages"] == [package]
    assert package not in api(origin, source_path + "/packages")
    assert api(origin, source_path + "/versions?package=" + package["id"] + "&prerelease=true") == []
    expect_error(origin, "/editions", base | {"name": "Cannot select deleted version"}, "Restore deleted versions")
    expect_error(origin, source_path + "/packages", package_bytes, "This version is in Trash")
    assert api(origin, f"/editions/{base['id']}", base)["packages"] == [package]
    api(origin, archive_path, deleted | {"archived": False})
    assert package in api(origin, source_path + "/packages")
    api(origin, archive_path, deleted)

    base_ids = [image["id"], STOCK]
    assert api(origin, "/bases/trash", {"ids": base_ids}) == {"moved": base_ids, "notMoved": []}
    another_source = api(origin, "/package-sources", {"name": "Second upload source"})
    source_ids = [source["id"], another_source["id"]]
    assert api(origin, "/package-sources/trash", {"ids": source_ids + [STOCK, source["id"]]}) == {
        "moved": source_ids, "notMoved": [STOCK]
    }
    assert {item["id"] for item in api(origin, "/package-sources") if item["archived"]} == set(source_ids)
    assert api(origin, f"/package-sources/{STOCK}/archive", {"archived": True})["archived"]
    expect_error(origin, "/editions", {"name": "Stock unavailable", "platform": settings["defaultPlatform"]}, "available base image")
    assert not api(origin, f"/bases/{STOCK}/archive", {"archived": False})["archived"]
    assert not api(origin, f"/package-sources/{STOCK}/archive", {"archived": False})["archived"]

    job = api(origin, f"/editions/{base['id']}/builds", {})
    build_path = f"/builds/{job['id']}"
    build_ids = [job["id"], original["id"]]
    assert api(origin, "/builds/trash", {"ids": build_ids}) == {"moved": build_ids, "notMoved": []}
    edition = wait_for_build(origin, job)
    assert edition["archived"], "Progress updates must preserve Trash state."
    expect_error(origin, build_path + "/downloads/receipt", None, "HTTP 404")
    recipe_ids = [base["id"], hello["id"]]
    assert api(origin, "/editions/trash", {"ids": recipe_ids}) == {"moved": recipe_ids, "notMoved": []}
    assert all(item["archived"] for item in api(origin, "/editions"))
    expect_error(origin, f"/editions/{base['id']}/builds", {}, "Restore this recipe")
    missing = {"kind": "Recipe", "id": STOCK, "package": None}
    selections = [
        {"kind": "Recipe", "id": base["id"]}, {"kind": "Recipe", "id": hello["id"]},
        {"kind": "BaseImage", "id": image["id"]}, {"kind": "PackageSource", "id": source["id"]},
        {"kind": "PackageVersion", "id": source["id"], "package": package},
        {"kind": "Build", "id": job["id"]}, {"kind": "Build", "id": original["id"]},
    ]
    restored_items = api(origin, "/trash/restore", {"items": [missing, *selections, selections[0]]})
    assert restored_items == {"restored": [{"package": None} | item for item in selections], "notRestored": [missing]}
    restored = api(origin, build_path)
    assert not restored["archived"] and restored["receipt"] == edition["receipt"]
    assert not api(origin, f"/builds/{original['id']}")["archived"]
    assert all(not item["archived"] for item in api(origin, "/editions"))
    assert not next(item for item in api(origin, "/bases") if item["id"] == image["id"])["archived"]
    assert not next(item for item in api(origin, "/package-sources") if item["id"] == source["id"])["archived"]
    assert package in api(origin, source_path + "/packages")
    # Leave an uploaded version in Trash for the later workspace-backup test.
    api(origin, archive_path, deleted)
    assert {item["name"]: item["helloEnabled"] for item in api(origin, "/editions")} == {"Hello": True, "Hello Base": False}
    assert original["receipt"]["targets"][0]["packages"] == edition["receipt"]["targets"][0]["packages"]
    assert original["receipt"]["lockSha256"] != edition["receipt"]["lockSha256"]

    hello_receipt = proof / "hello-receipt.json"
    hello_archive = proof / "hello.oci.tar"
    download(origin, original, "receipt", hello_receipt)
    download(origin, original, "oci", hello_archive)
    run_image(hello_receipt, hello_archive, 200, proof)
    hello_archive.unlink()

    bundle = proof / "hello-base.zip"
    emissions = proof / "edition"
    download(origin, edition, "bundle", bundle)
    with zipfile.ZipFile(bundle) as archive:
        assert set(archive.namelist()) == {
            "recipe.json", "inventory.json", "distribution.lock.json",
            "context/Dockerfile", "context/shells.json",
            "feed/nuplane.imagebuilder.examples.hello.0.1.0-preview.2.nupkg",
        }
        archive.extractall(emissions)
    download(origin, edition, "receipt", proof / "hello-base-studio-receipt.json")
    lock = emissions / "distribution.lock.json"
    original_bytes = lock.read_bytes()
    assert "sha256:" + hashlib.sha256(original_bytes).hexdigest() == edition["receipt"]["lockSha256"]
    replay = proof / "replay"
    subprocess.run([cli, "build", "--recipe", str(emissions / "recipe.json"), "--lock", str(lock),
                    "--locked", "--output", str(replay)], check=True)
    assert lock.read_bytes() == original_bytes
    replay_receipt = replay / "build-receipt.json"
    receipt = json.loads(replay_receipt.read_text())
    assert receipt["lockSha256"] == edition["receipt"]["lockSha256"]
    for field in ("basePlatformDigest", "packages", "platform"):
        assert receipt["targets"][0][field] == edition["receipt"]["targets"][0][field]
    run_image(replay_receipt, replay / receipt["targets"][0]["archive"], 404, proof)
    verify_trash_deletion(origin, settings, package_bytes, original)
    (proof / "result.txt").write_text(
        "Hello returned HTTP 200. The second edition's exported lock replayed unchanged outside Studio.\n"
        "Hello Base retained its inputs after deletion. Fresh dependency resolution skipped deleted versions.\n"
        "A build in Trash completed and was restored with its original receipt and artifacts.\n"
        "Bulk Trash worked for recipes, base images, sources, and builds. The source catalog starts empty.\n"
        "Mixed bulk restore restored recipes, a base, a source, an uploaded version, and both build receipts.\n"
        "Hello Base returned HTTP 404. Both images ran with Docker networking disabled.\n"
    )
    print((proof / "result.txt").read_text(), flush=True)


if __name__ == "__main__":
    url, tool, evidence = sys.argv[1:]
    verify(url, tool, Path(evidence).resolve())
