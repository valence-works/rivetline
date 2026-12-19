"""Exercise local capability authoring with two isolated Core pilot workspaces."""
import argparse
import io
import json
from pathlib import Path
import subprocess
import tempfile
import uuid
import zipfile

from test_studio import api, expect_error, request, wait_for_build, wait_for_studio


def verify(source, destination, planner, evidence):
    assert source != destination
    for origin in (source, destination):
        assert wait_for_studio(origin)["application"]
    prefix = "schedule-" + uuid.uuid4().hex[:8]
    pinned = api(source, "/composition-inspection")
    members = pinned["reference"]["contributions"]
    draft = dict(id=prefix, version="1.0.0", title="Team timer", contributions=members)
    key = prefix + "@1.0.0"
    core = dict(preset="elsa-core", includeReference=False)
    endpoint = "/composition-reviews"
    reference = api(source, endpoint, dict(core, includeReference=True))
    for changes in (dict(contributions=[]), dict(contributions=["unknown"]), dict(contributions=members * 2),
                    dict(id="../elsewhere"), dict(version="latest"), dict(rules=[])):
        expect_error(source, "/capabilities", dict(draft, **changes), "HTTP 400")
    preview = api(source, "/capabilities/preview", draft)
    assert preview["matchesReference"] and preview["plan"]["targets"] == reference["plan"]["targets"]
    assert preview["plan"]["intent"]["capabilities"] == [key]
    assert json.loads(preview["mappings"])["rules"] == json.loads(pinned["mappings"])["rules"]
    assert not any(c["id"] == prefix for c in api(source, "/capabilities"))
    saved = api(source, "/capabilities", preview["definition"])["definition"]
    expect_error(source, "/capabilities", draft, "already exists")
    expect_error(source, endpoint, dict(core, capabilities=[dict(saved, title="Changed")]), "different contents")
    expect_error(source, endpoint, dict(core, capabilities=[saved], package=False), "requires")
    halves = []
    for i, member in enumerate(members):
        half = api(source, "/capabilities", dict(draft, id=prefix + "-" + str(i), contributions=[member]))
        assert not half["matchesReference"] and half["plan"]["contributions"] == [member]
        server = half["plan"]["targets"][0]
        assert bool(server["assets"]) == member.endswith("/timer-activity")
        assert bool(server["settings"]) == member.endswith("/recurring-starts")
        halves.append(half["definition"])
    for selected in ([saved], halves, [saved, *halves]):
        actual = api(source, endpoint, dict(core, capabilities=selected))
        assert actual["plan"]["targets"] == reference["plan"]["targets"]
        assert actual["contexts"] == reference["contexts"]
    assert api(source, "/composition-inspection") == pinned
    print("Both contributions, combined plans, overlap and unchanged mappings passed.", flush=True)

    with request(source, "/api/capabilities/" + key + "/export") as response:
        with zipfile.ZipFile(io.BytesIO(response.read())) as archive, tempfile.TemporaryDirectory() as folder:
            assert set(archive.namelist()) == {name + ".json" for name in ("intent", "catalog", "mappings", "inventory", "preset")}
            archive.extractall(folder)
            output = subprocess.check_output(["dotnet", str(planner.resolve()), "plan", "intent.json"], cwd=folder)
            assert json.loads(output) == preview["plan"]
    print("Standalone Keelchart replay of the exported declaration passed.", flush=True)

    preset = api(source, "/presets", dict(id=prefix, version="1.0.0", name=prefix, composition=dict(core, capabilities=[saved])))
    bundle = api(source, "/presets/" + preset["key"] + "/export")
    assert api(destination, "/presets/import", bundle) == preset
    assert saved in api(destination, "/capabilities")
    composition = preset["composition"]
    review = api(destination, endpoint, composition)
    assert review["plan"] == preview["plan"] and review["contexts"] == reference["contexts"]
    digest = review["digest"]
    recipe = api(destination, "/editions", dict(name=prefix, platform="linux/arm64",
                                               composition=dict(composition, approval=digest)))
    assert recipe["composition"]["capabilities"] == [saved]
    print("Preset import and recipe selection passed.", flush=True)
    if evidence:
        path = "/editions/" + recipe["id"] + "/builds?approval=" + digest
        job = wait_for_build(destination, api(destination, path, {}))
        with request(destination, "/api/builds/" + job["id"] + "/downloads/lock") as response:
            assert response.read() == (evidence / "bundles/scheduled/distribution.lock.json").read_bytes()
        print("Recreated Scheduling reproduced the reference lock.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source")
    parser.add_argument("destination")
    parser.add_argument("--planner", type=Path, default=Path(".artifacts/keelchart/cli/keelchart.dll"))
    parser.add_argument("--evidence", type=Path)
    verify(**vars(parser.parse_args()))
