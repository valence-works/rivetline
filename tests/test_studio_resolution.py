"""Resolve a private root across trusted sources and replay with networking disabled."""

import base64
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import zipfile

from test_studio import api, build, docker, download, wait_for_studio
from test_studio_feeds import ROOT


PRIVATE = "Rivetline.Fixture.Private"
SHARED = "Rivetline.Public.Shared"
LEAF = "Rivetline.Public.Leaf"


def reject(origin, path, body, expected):
    try:
        api(origin, path, body)
    except RuntimeError as error:
        assert expected in str(error), error
        assert ROOT not in str(error) and "fixture-read-token" not in str(error), error
    else:
        raise AssertionError(f"{path} accepted an invalid dependency request.")


def verify(origin, cli, proof, fixture):
    proof.mkdir()
    settings = wait_for_studio(origin)
    public = api(origin, "/package-sources", {"name": "Dependency test public", "kind": "NuGet",
        "location": ROOT + "/public/index.json"})
    private = api(origin, "/package-sources", {"name": "Dependency test private", "kind": "NuGet",
        "location": ROOT + "/private/index.json", "credentials": {"username": "studio-fixture", "secret": "fixture-read-token"}})
    rules = [{"sourceId": public["id"], "pattern": "*"}, {"sourceId": private["id"], "pattern": "Rivetline.Fixture.*"}]
    assert api(origin, "/dependency-source-rules", rules) == rules
    reject(origin, "/dependency-source-rules", rules + [{"sourceId": public["id"], "pattern": "rivetline.fixture.*"}],
           "Assign each package ID or prefix to one source")

    request = {"baseId": "00000000-0000-0000-0000-000000000000", "platform": settings["defaultPlatform"],
               "sourceId": private["id"], "packages": [{"id": PRIVATE, "version": "1.0.0"}]}
    missing = [{"id": "Rivetline.Fixture.RequiresPrivate", "version": "1.0.0"}]
    reject(origin, "/dependency-reviews", request | {"packages": missing}, "unavailable from its trusted source")
    mapped = api(origin, "/dependency-reviews", request)
    # A one-time search fills unmapped edges only, including the dependency of a dependency.
    # The public feed also advertises the private root and a missing private dependency.
    search = {"request": request, "additionalSourceIds": [public["id"]]}
    try:
        api(origin, "/dependency-source-rules", [rules[1]])
        reject(origin, "/dependency-reviews", request, "NU1100")
        reject(origin, "/dependency-reviews/search", search | {"additionalSourceIds": []}, SHARED)
        reject(origin, "/dependency-reviews/search", search | {"request": request | {"packages": missing}},
               "Rivetline.Fixture.Unavailable")
        review = api(origin, "/dependency-reviews/search", search)
        assert review["packages"] == mapped["packages"]
        assert review["request"] == mapped["request"]
        assert api(origin, "/dependency-source-rules") == [rules[1]]
        reject(origin, "/dependency-reviews", request, "NU1100")
        api(origin, "/dependency-source-rules", [{"sourceId": private["id"], "pattern": "*"}])
        reject(origin, "/dependency-reviews/search", search, SHARED)
    finally:
        api(origin, "/dependency-source-rules", rules)
    packages = {package["id"]: package for package in review["packages"]}
    assert packages.keys() == {PRIVATE, SHARED, LEAF}, packages
    assert packages[PRIVATE]["direct"] and packages[PRIVATE]["sourceId"] == private["id"]
    assert packages[PRIVATE]["dependencies"] == {SHARED: "[1.0.0]"}
    assert packages[SHARED]["dependencies"] == {LEAF: "[1.0.0]"}
    assert all(packages[id]["sourceId"] == public["id"] and not packages[id]["direct"] for id in (SHARED, LEAF))
    assert "fixture-read-token" not in json.dumps(review) and ROOT not in json.dumps(review)

    edition = request | {"name": "Reviewed private distribution E2E", "helloEnabled": False, "dependencyReviewId": review["id"]}
    reject(origin, "/editions", edition | {"packages": missing}, "Review the dependencies again")
    saved = api(origin, "/editions", edition)

    # The approved Studio build and the packed CLI replay must work after both feeds go away.
    docker("stop", fixture)
    result = build(origin, saved)
    bundle = proof / "reviewed-private-replay.zip"
    lock_path = proof / "downloaded.lock.json"
    download(origin, result, "bundle", bundle)
    download(origin, result, "lock", lock_path)
    pinned = proof / "recipe"
    with zipfile.ZipFile(bundle) as archive:
        assert "base/oci-layout" in archive.namelist()
        assert lock_path.read_bytes() == archive.read("distribution.lock.json")
        for entry in ("recipe.json", "distribution.lock.json", "inventory.json", "context/dependency-resolution.json"):
            content = archive.read(entry)
            assert ROOT.encode() not in content and b"fixture-read-token" not in content
        assert not any(path.endswith("NuGet.Config") for path in archive.namelist())
        assert json.loads(archive.read("context/dependency-resolution.json")) == review
        locked = json.loads(archive.read("distribution.lock.json"))["targets"][0]["packages"]
        assert {item["id"] for item in locked} == packages.keys()
        for item in locked:
            assert item["sha512"] == packages[item["id"]]["sha512"]
            archive_bytes = archive.read(f"feed/{item['id'].lower()}.{item['version']}.nupkg")
            assert base64.b64encode(hashlib.sha512(archive_bytes).digest()).decode() == item["sha512"]
        archive.extractall(pinned)

    builder = os.environ["BUILDX_BUILDER"]
    docker("buildx", "inspect", builder, "--bootstrap")
    network = docker("inspect", f"buildx_buildkit_{builder}0", "--format", "{{.HostConfig.NetworkMode}}",
        capture_output=True).stdout.strip()
    assert network == "none", network
    invocation = [cli, "build", "--recipe", str(pinned / "recipe.json"), "--locked",
                  "--lock", str(pinned / "distribution.lock.json"), "--output"]
    subprocess.run(invocation + [str(proof / "replay")], check=True)
    replay = json.loads((proof / "replay/build-receipt.json").read_text())
    target = result["receipt"]["targets"][0]
    assert replay["lockSha256"] == result["receipt"]["lockSha256"]
    assert replay["targets"][0]["packages"] == target["packages"]
    assert replay["targets"][0]["basePlatformDigest"] == target["basePlatformDigest"]
    assert (pinned / "distribution.lock.json").read_bytes() == lock_path.read_bytes()

    dirty = pinned / "feed" / f"{LEAF.lower()}.1.0.0.nupkg"
    with dirty.open("ab") as package:
        package.write(b"changed")
    failure = subprocess.run(invocation + [str(proof / "tampered")], capture_output=True, text=True)
    assert failure.returncode and "hash changed" in failure.stderr, failure.stderr
    assert not (proof / "tampered/build-receipt.json").exists()
    (proof / "result.txt").write_text(
        "NuGet resolved a private root and two public dependencies, including a transitive dependency.\n"
        "A required private dependency available only on the public feed was rejected.\n"
        "Studio built the reviewed bytes with both feeds stopped. A network-disabled BuildKit replayed the exported lock, "
        "base digest and all SHA-512 hashes. Tampered archives were rejected.\n"
    )
    print((proof / "result.txt").read_text(), flush=True)


if __name__ == "__main__":
    url, tool, evidence, fixture_container = sys.argv[1:]
    verify(url, tool, Path(evidence).resolve(), fixture_container)
