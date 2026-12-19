"""Opt-in catalog round trip between isolated publisher and reader Studios."""
import argparse
import hashlib
import io
import json
import urllib.error
import urllib.request
from pathlib import Path
import uuid
import zipfile

from test_studio import api, expect_error, package_fixture, request, wait_for_build


def verify(publisher, reader, host, evidence):
    assert publisher != reader
    prefix = "sharing-" + uuid.uuid4().hex[:8]
    private, public = "/catalogs/team", "/catalogs/community"
    sources = api(reader, "/catalogs")
    assert all(not c["canPublish"] and "token" not in c for c in sources)
    assert all(c["canPublish"] and "token" not in c for c in api(publisher, "/catalogs"))
    for path, method in [("/private", "GET"), ("/private/capability/test@1.0.0", "GET"),
                         ("/public/capability/test@1.0.0", "PUT"), ("/private/capability/test@1.0.0", "PUT")]:
        try:
            urllib.request.urlopen(urllib.request.Request(host + path, method=method))
        except urllib.error.HTTPError as error:
            assert error.code == 401, error
        else:
            raise AssertionError("Anonymous access to " + path)
    members = api(publisher, "/composition-inspection")["reference"]["contributions"]
    core = dict(preset="elsa-core", includeReference=False)
    reference = api(publisher, "/composition-reviews", dict(core, includeReference=True))

    def publish(path, kind, key):
        selected = dict(kind=kind, key=key)
        prepared = api(publisher, path + "/prepare", selected)
        item = prepared["item"]
        expect_error(reader, path + "/prepare", selected, "read-only")
        expect_error(publisher, path + "/publish", dict(item, digest="0" * 64), "changed")
        assert api(publisher, path + "/publish", item) == prepared
        expect_error(publisher, path + "/publish", item, "already published")
        assert item in api(reader, path)
        expect_error(reader, path + "/import", dict(item, digest="0" * 64), "changed")
        return item

    def save(version, title, origin=publisher):
        return api(origin, "/capabilities", dict(id=prefix, version=version, title=title,
                                                   contributions=members))["definition"]

    first = save("1.0.0", "Scheduled jobs")
    first_item = publish(private, "capability", prefix + "@1.0.0")
    assert first_item not in api(reader, public)
    assert api(reader, private + "/review", first_item)["entry"]["capability"] == first
    assert first not in api(reader, "/capabilities")
    api(reader, private + "/import", first_item)
    assert first in api(reader, "/capabilities")
    base = api(publisher, "/presets", dict(id=prefix, version="1.0.0", name="Base", composition=core))
    derived = api(publisher, "/presets", dict(id=prefix, version="1.1.0", name="Operations",
                  composition=dict(base["composition"], capabilities=[first])))
    item = publish(public, "preset", derived["key"])
    document = urllib.request.urlopen(host + "/public/preset/" + item["key"]).read()
    assert hashlib.sha256(document).hexdigest() == item["digest"]
    assert len(api(reader, public + "/review", item)["entry"]["presets"]) == 2
    assert base not in api(reader, "/presets")
    for _ in range(2):
        api(reader, public + "/import", item)
    local = api(reader, "/presets")
    assert base in local and derived in local
    result = api(reader, "/composition-reviews", derived["composition"])
    assert result["contexts"] == reference["contexts"] and result["plan"]["targets"] == reference["plan"]["targets"]
    recipe = api(reader, "/editions", dict(name=prefix, platform="linux/arm64",
                 composition=dict(derived["composition"], approval=result["digest"])))
    second = save("1.1.0", "Scheduled jobs revised")
    new_item = publish(public, "capability", prefix + "@1.1.0")
    api(reader, public + "/import", new_item)
    assert second in api(reader, "/capabilities") and derived in api(reader, "/presets")
    assert api(reader, "/composition-reviews", derived["composition"])["digest"] == result["digest"]
    assert recipe in api(reader, "/editions")
    if evidence:
        path = "/editions/" + recipe["id"] + "/builds?approval=" + result["digest"]
        job = wait_for_build(reader, api(reader, path, {}))
        with request(reader, "/api/builds/" + job["id"] + "/downloads/lock") as response:
            assert response.read() == (evidence / "bundles/scheduled/distribution.lock.json").read_bytes()
        print("The imported preset reproduced the Scheduling reference lock.", flush=True)
    save("2.0.0", "Shared version")
    save("2.0.0", "Conflicting local version", reader)
    conflict = publish(private, "capability", prefix + "@2.0.0")
    expect_error(reader, private + "/import", conflict, "different contents")
    print("Access, immutability, inheritance, Scheduling equivalence and version isolation passed.", flush=True)

    # Re-resolve the same bytes from two independently created package sources.
    pkg = "Example." + prefix
    data = io.BytesIO(package_fixture(pkg))
    with zipfile.ZipFile(data, "a") as archive:
        archive.writestr("elsa-package.json", json.dumps(dict(schemaVersion="1.0", package=dict(id=pkg, version="1.0.0"),
            features=[dict(id=pkg + ".Export", displayName="Export", extensions=dict(cshellsFeatureName="ExampleExport"))])))

    def review(origin):
        feed = api(origin, "/package-sources", dict(name=prefix))
        package = api(origin, "/package-sources/" + feed["id"] + "/packages", data.getvalue())
        return api(origin, "/dependency-reviews", dict(sourceId=feed["id"], platform="linux/arm64", packages=[package]))

    original = review(publisher)
    discovery = api(publisher, "/discovery?reviewId=" + original["id"])
    contribution = dict(id=prefix, version="1.0.0", title="Export", requires=[],
        mapping=dict(host=discovery["host"], features=["ExampleExport"], packages=[], settings=[], assemblyPackages=[],
                     reviewId=original["id"], graphSha256=discovery["graphSha256"]))
    api(publisher, "/contributions", contribution)
    external = api(publisher, "/capabilities", dict(id=prefix + "-export", version="1.0.0",
                   title="Export data", contributions=[prefix + "@1.0.0"]))["definition"]
    entry = publish(private, "capability", external["id"] + "@1.0.0")
    response = api(reader, private + "/review", entry)
    assert response["missing"][0]["sha256"] == discovery["graphSha256"]
    expect_error(reader, private + "/import", entry, "package graphs")
    local_review = review(reader)
    imported = api(reader, private + "/import", entry)
    assert original["id"] not in json.dumps(imported) and "sourceId" not in json.dumps(imported)
    installed = next(c for c in api(reader, "/capabilities") if c["id"] == external["id"])
    assert installed["definitions"][0]["mapping"]["reviewId"] == local_review["id"] != original["id"]
    assert api(reader, "/composition-reviews", dict(core, capabilities=[installed]))["contexts"] == \
        api(publisher, "/composition-reviews", dict(core, capabilities=[external]))["contexts"]
    print("Local package graph verification and matching target contexts passed.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("publisher", "reader", "host"):
        parser.add_argument(name)
    parser.add_argument('--evidence', type=Path, help='Build and compare the Scheduling reference lock.')
    verify(**vars(parser.parse_args()))
