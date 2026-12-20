"""Opt-in browser and package proof for a new disposable local worker with a trusted planner."""

import argparse
import io
import json
import os
import re
import subprocess
import tempfile
import zipfile
from pathlib import Path

from test_studio import api, package_fixture, wait_for_build, wait_for_studio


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
            dict(id=name + ".Feature", displayName="Process orders", compatibility=dict(runtimeKinds=[role]),
                 extensions=dict(cshellsFeatureName="Orders" + role.title()))])
        with zipfile.ZipFile(data, "a") as archive:
            # Supply the Web feature name in Studio, and discover the API feature automatically.
            if role == "api":
                archive.writestr("package.json", json.dumps(manifest))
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
            assert all(role in profile["targets"] for role in ["api", "web"])
            assert b"Orders.Shared" in archive.read("profile/mappings.json")
            assert source["id"].encode() not in archive.read("bundle.json")

    # Generated hosts load full packages. They have no separate assembly COPY step.
    discovered = api(origin, "/discovery?target=api")["packages"]
    assert any(p["package"]["id"] == "Orders.api" for p in discovered)
    assert not any(p["hasAssembly"] for p in discovered)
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
    hashes = set()
    for key, composition in [("Baseline", basic), ("Orders with auditing", presets["Orders with auditing"])]:
        review = api(origin, "/composition-reviews", composition)
        assert set(review["changes"]) == {"api", "web"}
        for role, change in review["changes"].items():
            expected = [] if key == "Baseline" else ["Orders.Shared", "Orders." + role]
            assert sorted(change["addedPackages"]) == sorted(expected)
        if key != "Baseline":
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
    if build:
        assert len(hashes) == 2, "Different host inputs must have different content hashes"
    print("Custom host mapping, transitive packages, export, installation and preset review passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("origin")
    parser.add_argument("--build", action="store_true", help="Build and verify two Linux ARM64 image pairs.")
    args = parser.parse_args()
    verify(args.origin, args.build)
