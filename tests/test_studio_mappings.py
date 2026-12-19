"""Exercise local Scheduling mappings across two isolated Core pilot workspaces."""
import argparse
import json
from pathlib import Path
import uuid

from test_studio import api, expect_error, request, wait_for_build, wait_for_studio


def verify(source, destination, evidence):
    assert source != destination
    for origin in (source, destination):
        assert wait_for_studio(origin)["application"]
    prefix = "mapping-" + uuid.uuid4().hex[:8]
    pinned = api(source, "/composition-inspection")
    stock = json.loads(pinned["mappings"])
    core = dict(preset="elsa-core", includeReference=True)
    endpoint = "/composition-reviews"
    reference = api(source, endpoint, core)
    package = pinned["packages"][0]["id"]
    recurring, timer = [dict(contribution=r["contribution"], packageId=package,
                             features=r["features"], includeSettings=bool(r["settings"]),
                             includeAssets=bool(r["assets"])) for r in stock["rules"]]
    info = dict(id=prefix, version="1.0.0", name="Team scheduling")
    draft = dict(info, host=pinned["baseline"]["targets"][0]["host"], rules=[recurring, timer])
    for change in (dict(host="wrong"), dict(pilotSha256="a" * 64), dict(id="../elsewhere"),
                   dict(rules=[timer, timer]), dict(rules=[timer]),
                   dict(rules=[dict(recurring, includeSettings=False), timer]),
                   dict(rules=[recurring, dict(timer, includeAssets=False)]),
                   dict(rules=[recurring, dict(timer, packageId="unknown")]),
                   dict(rules=[recurring, dict(timer, features=["unknown"])]),
                   dict(rules=[recurring, dict(timer, assets=[])]),
                   dict(rules=[dict(recurring, features=timer["features"]), dict(timer, features=recurring["features"])])):
        expect_error(source, "/host-mappings", dict(draft, **change), "HTTP 400")
    variant = dict(timer, features=timer["features"] + ["WorkflowsRuntimeScheduleCalculation"])
    changed = api(source, "/host-mappings/preview", dict(draft, rules=[recurring, variant]))
    assert not changed["matchesReference"] and changed["mappings"]["rules"][1]["features"] == variant["features"]
    preview = api(source, "/host-mappings/preview", draft)
    assert preview["matchesReference"] and preview["mappings"]["rules"] == stock["rules"]
    assert preview["plan"]["intent"]["mappings"]["id"] == "local/" + prefix
    assert preview["plan"]["targets"] == reference["plan"]["targets"]
    assert preview["definition"] not in api(source, "/host-mappings")
    mapping = api(source, "/host-mappings", preview["definition"])["definition"]
    expect_error(source, "/host-mappings", draft, "already exists")
    expect_error(source, endpoint, dict(core, hostMapping=dict(mapping, name="Modified")), "different contents")
    result = api(source, endpoint, dict(core, hostMapping=mapping))
    assert result["contexts"] == reference["contexts"] and result["digest"] != reference["digest"]
    assert result["plan"] == preview["plan"] and json.loads(result["mappings"]) == preview["mappings"]
    assert api(source, "/composition-inspection") == pinned
    print("Validated authored rules, changed feature, immutable pins, both targets and contexts.", flush=True)

    capabilities = []
    for rule in (recurring, timer):
        member = rule["contribution"]
        cap = dict(id=prefix + "-" + member.split("/")[-1], title=prefix, version="1.0.0", contributions=[member])
        saved = api(source, "/capabilities", cap)["definition"]
        capabilities.append(saved)
        single = dict(core, includeReference=False, capabilities=[saved])
        assert api(source, endpoint, dict(single, hostMapping=mapping))["plan"]["targets"] == api(source, endpoint, single)["plan"]["targets"]
    both = dict(core, includeReference=False, capabilities=capabilities, hostMapping=mapping)
    parent = api(source, "/presets", dict(info, composition=both))
    child = api(source, "/presets", dict(info, version="2.0.0", composition=parent["composition"]))
    assert child["composition"]["hostMapping"] == mapping and "hostMapping" not in child["definition"]
    reset = api(source, "/presets", dict(info, version="3.0.0", composition=dict(child["composition"], hostMapping=None)))
    assert reset["definition"]["resetHostMapping"] and "hostMapping" not in reset["composition"]
    bundle = api(source, "/presets/" + child["key"] + "/export")
    assert api(destination, "/presets/import", bundle) == child
    assert mapping in api(destination, "/host-mappings")
    review = api(destination, endpoint, child["composition"])
    assert review["plan"]["targets"] == reference["plan"]["targets"] and review["contexts"] == reference["contexts"]
    assert review["plan"]["intent"]["mappings"]["id"] == "local/" + prefix
    digest = review["digest"]
    recipe = api(destination, "/editions", dict(name=prefix, platform="linux/arm64",
                                               composition=dict(child["composition"], approval=digest)))
    extra = api(destination, "/host-mappings", dict(draft, version="2.0.0"))["definition"]
    with request(destination, "/api/workspace-backup") as response:
        restored = api(source, "/workspace-backup", response.read())
    assert restored["hostMappings"] >= 1 and extra in api(source, "/host-mappings")
    print("Independent contributions, derived presets, import and backup passed.", flush=True)
    if evidence:
        path = "/editions/" + recipe["id"] + "/builds?approval=" + digest
        job = wait_for_build(destination, api(destination, path, {}))
        with request(destination, "/api/builds/" + job["id"] + "/downloads/lock") as response:
            assert response.read() == (evidence / "bundles/scheduled/distribution.lock.json").read_bytes()
        print("Recreated mapping reproduced the reference lock.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source")
    parser.add_argument("destination")
    parser.add_argument("--evidence", type=Path)
    verify(**vars(parser.parse_args()))
