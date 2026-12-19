"""Exercise local presets across two isolated, pilot-enabled Studio workspaces."""
import argparse
import copy
import json
from pathlib import Path
import uuid

from test_studio import api, expect_error, request, wait_for_build, wait_for_studio


def verify(source, destination, evidence):
    assert source != destination
    for origin in (source, destination):
        assert wait_for_studio(origin)["application"]
    prefix = "team-" + uuid.uuid4().hex[:8]
    core = dict(preset="elsa-core", includeReference=False, features={})
    scheduled = dict(core, includeReference=True, approval="not-exported")
    info = dict(name=prefix, id=prefix, version="1.0.0", description="Scheduled service")
    parent = api(source, "/presets", dict(info, composition=scheduled))
    assert parent["composition"]["approval"] is None
    expect_error(source, "/presets", dict(info, composition=core), "already exists")
    expect_error(source, "/presets", dict(info, id="../test", composition=core), "identifier")
    expect_error(source, "/presets", dict(info, version="2.0.0", composition=dict(scheduled, package=False)), "requires")
    child = api(source, "/presets", dict(info, version="1.1.0", composition=dict(
        parent["composition"], includeReference=False, package=True, features={"KernelActivitiesScheduling": True})))
    assert child["definition"]["parent"] == parent["key"] and not child["composition"]["includeReference"]
    leaf = api(source, "/presets", dict(info, version="2.0.0", composition=dict(
        child["composition"], features={}, package=None, includeReference=True)))
    assert leaf["definition"]["package"] == "auto"
    assert leaf["definition"]["features"] == {"KernelActivitiesScheduling": None}
    bundle = api(source, "/presets/" + leaf["key"] + "/export")
    assert len(bundle["presets"]) == 3 and "approval" not in json.dumps(bundle)
    assert api(source, "/presets/" + parent["key"] + "/export")["presets"] == bundle["presets"][:1]

    before = api(destination, "/presets")
    for patch in (dict(parent="missing@1.0.0"), dict(pilotSha256="0" * 64), dict(package="off"),
                  dict(features={"Unavailable": True}), dict(approval="unexpected")):
        invalid = copy.deepcopy(bundle)
        invalid["presets"][-1].update(patch)
        expect_error(destination, "/presets/import", invalid, "HTTP 400")
        assert api(destination, "/presets") == before
    for _ in range(2):
        assert api(destination, "/presets/import", bundle) == leaf
    collision = copy.deepcopy(bundle)
    collision["presets"][0]["name"] = "Different definition"
    expect_error(destination, "/presets/import", collision, "different contents")
    assert api(destination, "/presets/" + leaf["key"] + "/export") == bundle
    print("Version pins, inheritance, resets, validation and atomic import passed.", flush=True)

    reference = api(destination, "/composition-reviews", dict(scheduled, approval=None))
    for entry in (parent, leaf):
        review = api(destination, "/composition-reviews", entry["composition"])
        assert review["plan"] == reference["plan"] and review["contexts"] == reference["contexts"]
    saved = api(destination, "/editions", dict(name=prefix, platform="linux/arm64", composition=leaf["composition"]))
    path = "/editions/" + saved["id"]
    expect_error(destination, path + "/builds", {}, "Review and approve")
    extra = api(destination, "/presets", dict(info, version="3.0.0", composition=leaf["composition"]))
    with request(destination, "/api/workspace-backup") as response:
        backup = response.read()
    restored = api(source, "/workspace-backup", backup)
    assert restored["presets"] >= 1 and extra in api(source, "/presets")
    assert any(r["composition"] == leaf["composition"] and r["name"] == prefix for r in api(source, "/editions"))
    print("Recipe review, contexts and workspace restore passed.", flush=True)
    if evidence:
        digest = review["digest"]
        api(destination, path, dict(name=prefix, platform="linux/arm64", composition=dict(leaf["composition"], approval=digest)))
        job = wait_for_build(destination, api(destination, path + "/builds?approval=" + digest, {}))
        with request(destination, "/api/builds/" + job["id"] + "/downloads/lock") as response:
            assert response.read() == (evidence / "bundles/scheduled/distribution.lock.json").read_bytes()
        print("Imported preset reproduced the Scheduling reference lock.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source")
    parser.add_argument("destination")
    parser.add_argument("--evidence", type=Path, help="Build and compare with the retained ARM64 conformance lock.")
    verify(**vars(parser.parse_args()))
