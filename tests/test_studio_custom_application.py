"""Opt-in browser and package proof for a new disposable local worker with a trusted planner."""

import argparse
import hashlib
import io
import json
import os
import re
import subprocess
import tempfile
import zipfile
from pathlib import Path

from test_studio import api, package_fixture, request, wait_for_build, wait_for_studio


def verify(origin, build):
    if not re.fullmatch(r"http://127\.0\.0\.1:\d+", origin):
        raise ValueError("Use a disposable local Studio on the loopback interface.")
    wait_for_studio(origin)
    link_id = os.environ.get("RIVETLINE_TEST_GIT_LINK")
    link = next(item for item in api(origin, "/git-repositories") if item["id"] == link_id) if link_id else None
    status = api(origin, "/application-bundles")
    if (not status["plannerRevision"] or status["installed"] or status["mounted"] or status["pending"]
            or api(origin, "/package-sources") or api(origin, "/dependency-source-rules") or api(origin, "/editions")
            or api(origin, "/host-definitions")):
        raise ValueError("Run on a fresh worker with no application, feeds, rules or recipes.")

    # Synthetic feature declarations in real NuGet archives. Exercise resolution and assembly only.
    source = api(origin, "/package-sources", dict(name="Demo packages"))
    path = "/package-sources/" + source["id"] + "/packages"
    api(origin, path, package_fixture("Orders.Shared"))
    for role in ["api", "web"]:
        name = "Orders." + role
        data = io.BytesIO(package_fixture(name, "Orders.Shared"))
        manifest = dict(schemaVersion="1.0", package=dict(id=name, version="1.0.0"), features=[
            dict(id=name + ".Feature", displayName="Process orders",
                 extensions=dict(cshellsFeatureName="Orders" + role.title(), capabilityGroupId="Orders.Processing"))])
        with zipfile.ZipFile(data, "a") as archive:
            # Supply the Web feature name in Studio, and discover the API feature automatically.
            if role == "api":
                archive.writestr("orders-package.json", json.dumps(manifest))
                archive.writestr("nested/ignore-package.json", "{}")
            archive.writestr("lib/net10.0/" + name + ".dll", b"fixture")
        api(origin, path, data.getvalue())
    api(origin, "/dependency-source-rules", [dict(sourceId=source["id"], pattern="Orders.*")])

    with tempfile.TemporaryDirectory() as output:
        bundle = Path(output) / "orders.zip"
        subprocess.run(["node", str(Path(__file__).with_suffix(".cjs")), origin, str(bundle)], check=True)
        with zipfile.ZipFile(bundle) as archive:
            recipe = json.loads(archive.read("profile/recipe.json"))
            assert recipe["application"] == dict(id="orders", version="1.0.0")
            if link:
                assert recipe["source"]["repository"] == link["remote"]
                assert re.fullmatch(r"[a-f0-9]{40}(?:[a-f0-9]{24})?", recipe["source"]["revision"])
                assert link_id.encode() not in archive.read("profile/recipe.json")
            else:
                assert "source" not in recipe
            profile = json.loads(archive.read("profile/application.json"))
            assert profile["primary"] == "api" and profile["additionalTargets"]["web"]["shell"] == "Portal"
            assert profile["readiness"]["target"] == "web"
            for role in ["api", "web"]:
                assert profile["packageDependencies"]["orders/" + role]["Orders." + role] == ["Orders.Shared"]
            assert all(role in profile["targets"] for role in ["api", "web"])
            assert b"Orders.Shared" in archive.read("profile/mappings.json")
            assert source["id"].encode() not in archive.read("bundle.json")

    # Generated hosts load full packages. They have no separate assembly COPY step.
    discovered = api(origin, "/discovery?target=api")["packages"]
    assert any(p["package"]["id"] == "Orders.api" for p in discovered)
    found = next(f for f in api(origin, "/discovery?target=api")["features"] if f["id"] == "OrdersApi")
    assert found["manifestVerified"] and found["capabilityGroupId"] == "orders.processing"
    # No runtimeKinds in the manifest. The application defines the primary runtime.
    inspection = api(origin, "/discovery/inspect", dict(sourceId=source["id"], allRuntimes=True,
                                                       package=dict(id="Orders.api", version="1.0.0")))
    assert inspection["features"][0]["runtimeKinds"] == ["api"]
    assert inspection["features"][0]["capabilityGroupId"] == "orders.processing"
    assert not any(p["hasAssembly"] for p in discovered)
    manual = next(f for f in api(origin, "/discovery?target=web")["features"] if f["id"] == "OrdersWeb")
    assert not manual.get("manifestVerified") and "capabilityGroupId" not in manual
    assert manual["description"] == "Declared by the application author." and manual["packageId"] == "Orders.web"
    # Invalid or missing hints leave the features available for name-based suggestions.
    hints = ["Acme.USER_tasks-1", "a" * 128, "a" * 129, "orders..tasks", "spaces here", "", {}, None]
    data = io.BytesIO(package_fixture("Orders.Hints"))
    package = dict(id="Orders.Hints", version="1.0.0")
    manifest = dict(schemaVersion="1.0", package=package, features=[
        dict(id=f"Orders.Hint{i}", extensions=dict(cshellsFeatureName=f"Hint{i}", capabilityGroupId=hint))
        for i, hint in enumerate(hints)])
    del manifest["features"][-1]["extensions"]["capabilityGroupId"]
    with zipfile.ZipFile(data, "a") as archive:
        archive.writestr("orders-package.json", json.dumps(manifest))
    api(origin, path, data.getvalue())
    features = api(origin, "/discovery/inspect", dict(sourceId=source["id"], allRuntimes=True, package=package))["features"]
    assert len(features) == len(hints)
    assert {f["id"]: f["capabilityGroupId"] for f in features if "capabilityGroupId" in f} == {
        "Hint0": "acme.user_tasks-1", "Hint1": "a" * 128}

    rules = json.loads(api(origin, "/composition-inspection")["mappings"])["rules"]
    mapping = dict(id="team", name="Team", version="1.0.0", host="orders/api", rules=[
        dict(contribution=r["contribution"], packageId=r["packages"][0]["id"] if len(r["packages"]) == 1 else "",
             features=r["features"], includeSettings=False, includeAssets=False) for r in rules])
    assert api(origin, "/host-mappings/preview", mapping)["matchesReference"]
    next(r for r in mapping["rules"] if "OrdersWeb" in r["features"])["features"].append("OrdersApi")
    try:
        api(origin, "/host-mappings/preview", mapping)
        raise AssertionError("A Web mapping must reject features only available on the API host")
    except RuntimeError as error:
        assert "Unknown target feature" in str(error), error

    definitions = api(origin, "/host-definitions")
    assert len(definitions) == 2 and not any(item["archived"] for item in definitions)
    assert all(item["host"]["options"]["shell"] == "default" for item in definitions)
    presets = {item["definition"]["name"]: item["composition"] for item in api(origin, "/presets")}
    basic = dict(preset="orders-baseline", includeReference=False, features={})
    # Explore has no workspace dependency review after importing the bundle on another machine.
    route = "/capabilities/from-features"
    for role in ["api", "web"]:
        draft = dict(id="show-" + role, target=role, title="Show orders", feature="Orders" + role.title())
        selection = dict(id="new-" + role, version="1.0.0", title="Orders " + role, existing=[], drafts=[draft])
        preview = api(origin, route + "/preview", selection)
        manual = dict(id="manual-" + role, version="1.0.0", title="Manual " + role, requires=[],
                      mapping=dict(host="orders/" + role, features=[draft["feature"]], packages=["Orders." + role],
                                   settings=[], assemblyPackages=[]))
        manual_plan = api(origin, "/contributions/preview", manual)["plan"]
        for plan in [preview["plan"], manual_plan]:
            assert {t["id"] for t in plan["targets"]} == {"api", "web"}
            for target in plan["targets"]:
                expected = ["Orders.Shared", "Orders." + role] if target["id"] == role else []
                assert sorted(p["id"] for p in target["packages"]) == expected
        if role == "web":
            web = api(origin, route, dict(selection, digest=preview["digest"]))["definition"]
    hashes = set()
    for key, composition in [("Baseline", basic), ("Orders with auditing", presets["Orders with auditing"]),
                             ("Explore Web", dict(basic, capabilities=[web]))]:
        review = api(origin, "/composition-reviews", composition)
        assert set(review["changes"]) == {"api", "web"}
        for role, change in review["changes"].items():
            enabled = key == "Orders with auditing" or key == "Explore Web" and role == "web"
            expected = ["Orders.Shared", "Orders." + role] if enabled else []
            assert sorted(change["addedPackages"]) == sorted(expected)
        if key == "Orders with auditing":
            assert set(review["changes"]["api"]["addedFeatures"]) == {"OrdersApi", "Audit"}
            assert review["changes"]["web"]["addedFeatures"] == ["OrdersWeb"]
        if build:
            digest = review["digest"]
            edition = api(origin, "/editions", dict(name=key, platform="linux/arm64", helloEnabled=False,
                                                    composition=dict(composition, approval=digest)))
            job = api(origin, "/editions/" + edition["id"] + "/builds?approval=" + digest, {})
            result = wait_for_build(origin, job)
            assert {target["name"] for target in result["receipt"]["targets"]} == {"api", "web"}
            receipt = result["receipt"]
            assert receipt.get("source") == recipe.get("source")
            identity = receipt["application"]
            assert identity["id"] == "orders" and identity["version"] == "1.0.0"
            assert re.fullmatch(r"sha256:[0-9a-f]{64}", identity["contentSha256"])
            hashes.add(identity["contentSha256"])
            with request(origin, "/api/builds/" + job["id"] + "/downloads/bundle") as response:
                with zipfile.ZipFile(io.BytesIO(response.read())) as archive, tempfile.TemporaryDirectory() as folder:
                    archive.extractall(folder)
                    lock = archive.read("distribution.lock.json")
                    assert "sha256:" + hashlib.sha256(lock).hexdigest() == receipt["lockSha256"]
                    locked = {t["name"]: t["packages"] for t in json.loads(lock)["targets"]}
                    for target in json.loads(archive.read("recipe.json"))["targets"]:
                        feed = Path(folder) / target["packageFeed"]
                        assert feed.is_dir(), feed
                        assert (feed / ".gitkeep").exists() == (not locked[target["name"]])
                        assert len(list(feed.glob("*.nupkg"))) == len(locked[target["name"]])
                    if key == "Explore Web":
                        assert not locked["api"]
                        assert sorted(p["id"] for p in locked["web"]) == ["Orders.Shared", "Orders.web"]
    if build:
        assert len(hashes) == 3, "Different host inputs must have different content hashes"
    print("Custom host mapping, transitive packages, export, installation and preset review passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("origin")
    parser.add_argument("--build", action="store_true", help="Build and verify three Linux ARM64 image pairs.")
    args = parser.parse_args()
    verify(args.origin, args.build)
