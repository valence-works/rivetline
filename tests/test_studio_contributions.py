"""Exercise generic declarations, package discovery and independent Core mappings in isolated workspaces."""
import argparse
import io
import json
from pathlib import Path
import uuid
import zipfile

from test_studio import api, expect_error, package_fixture, request, wait_for_build, wait_for_studio


def verify(source, destination, evidence):
    assert source != destination
    for origin in (source, destination):
        assert wait_for_studio(origin)["application"]
    prefix = "contrib-" + uuid.uuid4().hex[:8]
    version = "1.0.0"
    inventory = api(source, "/discovery")
    snapshot = api(source, "/composition-inspection")
    assert inventory["host"] == snapshot["baseline"]["targets"][0]["host"]
    assert all(f["displayName"] for f in inventory["features"])

    def declaration(suffix, **extra):
        return dict(id=prefix + "-" + suffix, title=suffix.title(), version=version, requires=[], **extra)

    def bind(features, packages=None, settings=None, assemblyPackages=None, **extra):
        return dict(host=inventory["host"], features=features, packages=packages or [],
                    settings=settings or [], assemblyPackages=assemblyPackages or [], **extra)

    def save(item):
        preview = api(source, "/contributions/preview", item)
        result = api(source, "/contributions", preview["definition"])
        assert result == preview
        return item["id"] + "@" + version

    def capability(suffix, members):
        return dict(id=prefix + "-" + suffix, version=version, title=suffix.title(), contributions=members)

    base = declaration("events")
    events = save(base)
    expect_error(source, "/capabilities", capability("missing", [events]), "Map")
    for invalid in [bind(["Unknown"]), bind(["MemoryCache"], ["missing"]),
                    bind(["MemoryCache"], settings=[dict(feature="MemoryCache", name="invalid", value=True)]),
                    bind(["MemoryCache"], assemblyPackages=["missing"]), dict(bind(["MemoryCache"]), host="wrong")]:
        expect_error(source, "/contributions", dict(base, mapping=invalid), "HTTP 400")
    save(dict(base, mapping=bind(["StandaloneEventTriggerAuthoring"])))
    expect_error(source, "/contributions", base, "already exists")
    secondary = save(dict(declaration("cache"), requires=[events], mapping=bind(["MemoryCache"])))
    another = save(declaration("flow", mapping=bind(["ActivitiesControlFlow"])))
    preview = api(source, "/capabilities/preview", capability("dependent", [secondary]))
    assert set(preview["plan"]["contributions"]) == {events, secondary}
    cap = api(source, "/capabilities", capability("combined", [secondary, events, another]))
    assert not cap["matchesReference"] and len(cap["plan"]["contributions"]) == 3
    combined = dict(preset="elsa-core", includeReference=False, package=False, capabilities=[cap["definition"]])
    actual = api(source, "/composition-reviews", combined)
    assert "StandaloneEventTriggerAuthoring" in actual["addedFeatures"]
    assert actual["plan"]["targets"][0]["packages"] == snapshot["baseline"]["targets"][0]["packages"]
    print("Non-Scheduling features, dependency closure and three contributions passed.", flush=True)

    feed = api(source, "/package-sources", dict(name=prefix))
    pkg = "Example." + prefix
    data = io.BytesIO(package_fixture(pkg))
    with zipfile.ZipFile(data, "a") as archive:
        archive.writestr("acs-contributions.json", json.dumps([declaration("external")]))
        archive.writestr("elsa-package.json", json.dumps(dict(schemaVersion="1.0", package=dict(id=pkg, version=version),
            features=[dict(id=pkg + ".Export", displayName="Export", extensions=dict(cshellsFeatureName="ExampleExport"))])))
    package = api(source, "/package-sources/" + feed["id"] + "/packages", data.getvalue())
    metadata = api(source, "/discovery/inspect", dict(sourceId=feed["id"], package=package))
    assert metadata["features"][0]["id"] == "ExampleExport"
    review = api(source, "/dependency-reviews", dict(sourceId=feed["id"], platform="linux/arm64", packages=[package]))
    discovered = api(source, "/discovery?reviewId=" + review["id"])
    assert any(f["id"] == "ExampleExport" for f in discovered["features"])
    mapping = bind(["ExampleExport"], reviewId=review["id"], graphSha256=discovered["graphSha256"])
    external = save(dict(metadata["contributions"][0], mapping=mapping))
    cap = api(source, "/capabilities", capability("export", [external]))
    actual = api(source, "/composition-reviews", dict(combined, capabilities=[cap["definition"]]))
    assert pkg in [p["id"] for p in actual["plan"]["targets"][0]["packages"]]
    assert actual["addedFeatures"] == ["ExampleExport"]
    print("Uploaded package, passive metadata, NuGet graph and projected Server plan passed.", flush=True)

    members = []
    for index, rule in enumerate(json.loads(snapshot["mappings"])["rules"]):
        mapping = bind(rule["features"], [p["id"] for p in rule["packages"]], rule["settings"],
                       [a["packageId"] for a in rule["assets"]])
        members.append(save(declaration("custom-" + str(index), mapping=mapping)))
    scheduled = api(source, "/capabilities", capability("scheduled", members))
    assert scheduled["matchesReference"] and set(scheduled["plan"]["contributions"]) == set(members)
    composition = dict(preset="elsa-core", includeReference=False, capabilities=[scheduled["definition"]])
    preset = api(source, "/presets", dict(id=prefix, name=prefix, version=version, composition=composition))
    bundle = api(source, "/presets/" + preset["key"] + "/export")
    assert api(destination, "/presets/import", bundle) == preset
    reference = api(source, "/composition-reviews", dict(preset="elsa-core", includeReference=True))
    result = api(destination, "/composition-reviews", preset["composition"])
    assert result["contexts"] == reference["contexts"] and result["plan"]["targets"] == reference["plan"]["targets"]
    with request(source, "/api/workspace-backup") as response:
        backup = api(destination, "/workspace-backup", response.read())
    assert backup["contributions"] >= 4
    restored = api(destination, "/composition-reviews", dict(combined, capabilities=[cap["definition"]]))
    assert restored["contexts"] == actual["contexts"]
    print("Recreated Scheduling under independent identifiers, both contexts, import and backup passed.", flush=True)
    if evidence:
        digest = result["digest"]
        recipe = api(destination, "/editions", dict(name=prefix, platform="linux/arm64",
                                                    composition=dict(preset["composition"], approval=digest)))
        job = wait_for_build(destination, api(destination, "/editions/" + recipe["id"] + "/builds?approval=" + digest, {}))
        with request(destination, "/api/builds/" + job["id"] + "/downloads/lock") as response:
            assert response.read() == (evidence / "bundles/scheduled/distribution.lock.json").read_bytes()
        print("Recreated contributions reproduced the reference lock.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source")
    parser.add_argument("destination")
    parser.add_argument("--evidence", type=Path)
    verify(**vars(parser.parse_args()))
