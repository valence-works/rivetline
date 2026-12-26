"""Run against an isolated Studio with the synthetic or the published Decisions example mounted."""
import argparse
import io
import json
import shutil
import subprocess
import tempfile
from pathlib import Path
import uuid
import zipfile

from test_studio import api, expect_error, request, wait_for_build, wait_for_studio


def verify(origin, build, planner, save):
    app = wait_for_studio(origin)["application"]
    synthetic = app["name"] == "Synthetic approvals"
    assert app["integration"]["provider"] == "postgresql"
    endpoint = "/composition-reviews"
    intent = dict(preset="elsa-essentials", includeReference=True, features={})
    baseline = api(origin, endpoint, dict(intent, includeReference=False))
    # A raw feature (including a transitive store) must not bypass connection enrollment.
    raw = "DecisionEvaluation" if synthetic else "DecisionsEntityFrameworkCore"
    expect_error(origin, endpoint, dict(intent, includeReference=False, features={raw: True}),
                 "Select a capability that includes example/decisions" if synthetic else "feature package is absent")
    shared = api(origin, endpoint, intent)
    inspection = api(origin, "/composition-inspection")
    assert inspection["baseline"] == baseline["plan"] and inspection["reference"] == shared["plan"]
    assert [r["consumer"] for r in baseline["requirements"]["plan"]["requirements"]] == ["example/workflows"]
    platform = shared["plan"]["targets"][0]["platform"]
    if synthetic:
        assert len(api(origin, "/discovery")["features"]) == 3
        assert len(shared["plan"]["targets"][0]["enabled"]) == 2
        assert len(shared["plan"]["targets"][0]["closure"]) == 3
    review = shared["requirements"]
    assert (review["build"], review["deployment"], review["pendingBindings"]) == ("ready", "pending", ["primary"])
    decisions, workflows = review["plan"]["requirements"]
    assert [decisions["consumer"], workflows["consumer"]] == ["example/decisions", "example/workflows"]
    assert all(r["connection"] == "primary" and r["source"] == "default" for r in (decisions, workflows))

    override = dict(target="server", consumer="example/decisions", slot="store", connection="secondary")
    connections = dict(default="primary", connections=["primary", "secondary"], overrides=[override])
    split = dict(intent, integrations=connections)
    changed = api(origin, endpoint, split)
    assert changed["plan"] == shared["plan"] and changed["contexts"] == shared["contexts"]
    assert changed["digest"] != shared["digest"]
    assert changed["requirements"]["plan"]["requirements"] == [
        dict(decisions, connection="secondary", source="explicit"), workflows]
    same = api(origin, endpoint, dict(intent, integrations=dict(connections, default="secondary")))
    assert [r["source"] for r in same["requirements"]["plan"]["requirements"]] == ["explicit", "default"]
    reset = api(origin, endpoint, dict(intent, integrations=dict(connections, overrides=[])))
    assert reset["requirements"]["plan"]["requirements"] == [decisions, workflows]
    expect_error(origin, endpoint, dict(split, includeReference=False), "inactive")
    for patch in [dict(connections=["primary"]), dict(overrides=[override, override]),
                  dict(overrides=[dict(override, slot="missing")]), dict(provider="other"),
                  dict(connections=["primary", "Host=invalid"]), dict(password="invalid")]:
        expect_error(origin, endpoint, dict(intent, integrations=dict(connections, **patch)), "HTTP 400")

    name = "approval-" + uuid.uuid4().hex[:8]
    capability = api(origin, "/capabilities", dict(id=name, title=name, version="1.0.0",
                                                  contributions=["example/decisions"]))
    with request(origin, "/api/capabilities/" + name + "@1.0.0/export") as response:
        with zipfile.ZipFile(io.BytesIO(response.read())) as archive, tempfile.TemporaryDirectory() as folder:
            assert json.loads(archive.read("application.json"))["intent"] == json.loads(archive.read("intent.json"))
            if planner:
                archive.extractall(folder)
                output = subprocess.check_output(["dotnet", str(planner.resolve()), "requirements", "application.json"], cwd=folder)
                assert json.loads(output)["plan"]["composition"] == capability["plan"]
    preset = api(origin, "/presets", dict(id=name, name=name, version="1.0.0", composition=split))
    assert preset["composition"]["integrations"] == connections
    assert api(origin, "/presets/" + preset["key"] + "/export")["presets"][0]["integrations"] == connections
    saved = api(origin, "/editions", dict(name=name, platform=platform,
                                         composition=dict(split, approval=shared["digest"])))
    path = "/editions/" + saved["id"]
    assert saved["composition"]["integrations"] == connections
    expect_error(origin, path + "/builds?approval=" + shared["digest"], {}, "composition changed")
    assert api(origin, path + "/builds") == []
    print("Default, override, reset, invalid assignments, preset round trip and stale review passed.")
    if not build:
        return

    for draft, result in [(intent, shared), (split, changed)]:
        digest = result["digest"]
        api(origin, path, dict(name=name, platform=platform, composition=dict(draft, approval=digest)))
        job = wait_for_build(origin, api(origin, path + "/builds?approval=" + digest, {}))
        downloads = "/api/builds/" + job["id"] + "/downloads/"
        raw = request(origin, downloads + "requirements").read()
        manifest = json.loads(raw)
        target, = job["receipt"]["targets"]
        assert manifest["schema"] == "acs/application-requirements/pilot-1"
        assert manifest["targets"] == [dict(id=target["name"], platform=target["platform"],
                                           imageDigest=target["imageManifestDigest"])]
        assert manifest["planDigest"] == result["requirements"]["planDigest"] == job["requirementsDigest"]
        assert manifest["mapping"] == result["plan"]["intent"]["mappings"]
        for field in ("requirements", "connections"):
            assert manifest[field] == result["requirements"]["plan"][field]
        with zipfile.ZipFile(io.BytesIO(request(origin, downloads + "bundle").read())) as bundle:
            assert bundle.read("application-requirements.json") == raw
            assert json.loads(bundle.read("composition/evidence.json"))["targets"] == manifest["targets"]
            assert json.loads(bundle.read("composition/plan.json")) == result["plan"]
            assert "distribution.lock.json" in bundle.namelist()
        if save:
            folder = save / ("shared" if draft is intent else "split")
            folder.mkdir(parents=True)
            (folder / "application-requirements.json").write_bytes(raw)
            with request(origin, downloads + "oci-server") as response, (folder / "server.oci.tar").open("xb") as file:
                shutil.copyfileobj(response, file)
    print("Both manifests match review, verified image receipts and replay bundles.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("origin")
    parser.add_argument("--build", action="store_true")
    parser.add_argument("--planner", type=Path, help="Replay the capability ZIP with this keelchart.dll")
    parser.add_argument("--output", type=Path, help="Save each built image and its requirements in this new folder")
    args = parser.parse_args()
    verify(args.origin, args.build, args.planner, args.output)
