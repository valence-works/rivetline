"""Run against an isolated Studio worker with the private Core pilot staged."""
import argparse
import hashlib
import io
import json
from pathlib import Path
import tempfile
import uuid
import zipfile

from test_studio import api, request, wait_for_build, wait_for_studio


def rejected(origin, path, body, reason):
    try:
        api(origin, path, body)
    except RuntimeError as error:
        assert "HTTP 400" in str(error) and reason in str(error), error
    else:
        raise AssertionError("Unexpected success for " + path)


def verify(origin, evidence, build):
    assert wait_for_studio(origin)["application"]
    core = dict(preset="elsa-core", includeReference=False, features={})
    scheduled = dict(core, includeReference=True)
    endpoint = "/composition-reviews"
    stock = api(origin, endpoint, core)
    review = api(origin, endpoint, scheduled)
    inspection = api(origin, "/composition-inspection")
    assert inspection["baseline"] == stock["plan"]
    assert inspection["reference"] == review["plan"]
    for key in ("preset", "catalog", "mappings"):
        source = inspection[key]
        pin = review["plan"]["intent"][key]
        assert hashlib.sha256(source.encode()).hexdigest() == pin["sha256"]
        assert json.loads(source)["id"] == pin["id"]
    server = inspection["reference"]["targets"][0]
    reasons = inspection["reference"]["reasons"]
    for feature in server["closure"]:
        for required in feature["requires"]:
            assert any(r["target"] == "server" and r["kind"] == r["sourceKind"] == "feature"
                       and r["source"] == feature["id"] and r["id"] == required for r in reasons)
    print("Both inspector plans, original declaration hashes and feature dependency links passed.")
    assert review["plan"]["targets"][1] == stock["plan"]["targets"][1]
    assert len(review["addedFeatures"]) == 4 and len(review["addedDependencies"]) == 4
    addon = review["addOn"]
    packages = review["plan"]["targets"][0]["packages"]
    assert packages.count(addon) == 1 and len(packages) == 158
    assert len([r for r in review["plan"]["reasons"] if r["kind"] == "package" and r["id"] == addon["id"]]) == 2
    for name, result in (("stock", stock), ("scheduled", review)):
        expected = json.loads((evidence / "bundles" / name / "distribution.lock.json").read_bytes())
        assert result["contexts"] == {t["name"]: t["contextSha256"] for t in expected["targets"]}
    for feature in ["KernelActivitiesScheduling", "WorkflowsRuntimePreparedStandaloneSourcePump"]:
        rejected(origin, endpoint, dict(scheduled, features={feature: False}), "required by")
    rejected(origin, endpoint, dict(scheduled, package=False), "Reset its package override")
    rejected(origin, endpoint, dict(scheduled, settingOverride=False), "Conflicting values")
    rejected(origin, endpoint, dict(core, features={"Missing": True}), "unavailable")
    kept = api(origin, endpoint, dict(core, package=True, features={"KernelActivitiesScheduling": True}))
    assert kept["addedFeatures"] == ["KernelActivitiesScheduling"]
    assert kept["plan"]["targets"][0]["packages"] == packages
    assert api(origin, endpoint, core)["digest"] == stock["digest"]

    name = "Core pilot " + uuid.uuid4().hex[:8]
    draft = dict(name=name, platform="linux/arm64", composition=scheduled)
    saved = api(origin, "/editions", draft)
    path = "/editions/" + saved["id"]
    rejected(origin, path + "/builds", {}, "Review and approve")
    rejected(origin, path, dict(draft, packages=[]), "only preset")
    rejected(origin, path, dict(draft, composition=None), "new recipe")
    changed = dict(core, approval=review["digest"])
    api(origin, path, dict(draft, composition=changed))
    rejected(origin, path + "/builds?approval=" + review["digest"], {}, "composition changed")
    assert api(origin, path + "/builds") == []

    approved = dict(scheduled, approval=review["digest"])
    saved = api(origin, path, dict(draft, composition=approved))
    copy = api(origin, path + "/duplicate", dict(name=name + " copy"))
    assert copy["composition"] == dict(saved["composition"], approval=None)
    restored = next(r for r in api(origin, "/editions") if r["id"] == copy["id"])
    assert restored == copy
    with request(origin, "/api/workspace-backup") as response:
        with zipfile.ZipFile(io.BytesIO(response.read())) as backup:
            manifest = json.loads(backup.read("workspace.json"))
            persisted = next(r for r in manifest["recipes"] if r["id"] == copy["id"])
            assert persisted["composition"].pop("scheduling") == copy["composition"]["includeReference"]
            assert persisted["composition"].pop("preparedStarts") == copy["composition"]["settingOverride"]
            assert persisted["composition"].items() <= copy["composition"].items()
    print("Review, dependency conflicts, reset, overrides, stale approval, duplication and backup passed.")
    if not build:
        return
    for variant, intent, plan in (("stock", core, stock), ("scheduled", scheduled, review)):
        api(origin, path, dict(draft, composition=dict(intent, approval=plan["digest"])))
        job = wait_for_build(origin, api(origin, path + "/builds?approval=" + plan["digest"], {}))
        downloads = "/api/builds/" + job["id"] + "/downloads/"
        reference = (evidence / "bundles" / variant / "distribution.lock.json").read_bytes()
        with request(origin, downloads + "lock") as response:
            assert response.read() == reference
        assert [t["name"] for t in job["receipt"]["targets"]] == ["server", "studio"]
        for target in job["receipt"]["targets"]:
            with request(origin, downloads + "oci-" + target["name"]) as response:
                digest = hashlib.sha256()
                for chunk in iter(lambda: response.read(1024 * 1024), b""):
                    digest.update(chunk)
                assert "sha256:" + digest.hexdigest() == target["archiveSha256"]
        with tempfile.TemporaryFile() as temp, request(origin, downloads + "bundle") as response:
            for chunk in iter(lambda: response.read(1024 * 1024), b""):
                temp.write(chunk)
            with zipfile.ZipFile(temp) as bundle:
                assert bundle.read("distribution.lock.json") == reference
                assert json.loads(bundle.read("composition/review.json"))["review"] == plan["digest"]
                assert json.loads(bundle.read("composition/plan.json")) == plan["plan"]
    print("Both paired builds, exact locks, image downloads and review bundles passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("origin")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--build", action="store_true")
    verify(**vars(parser.parse_args()))
