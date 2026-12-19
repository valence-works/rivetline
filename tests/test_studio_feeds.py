"""Exercise the private and public NuGet connections and a mounted package folder."""

import json
from pathlib import Path
import subprocess
import sys
import urllib.parse
import zipfile

from test_studio import api, build, download, wait_for_studio


ROOT = "https://feed-fixture:8443"
PACKAGE = "Nuplane.ImageBuilder.Examples.Hello"
VERSION = "0.1.0-preview.2"


def verify(origin, cli, proof):
    proof.mkdir()
    settings = wait_for_studio(origin)
    try:
        api(origin, "/package-sources", {"name": "Bad private credential", "kind": "NuGet",
            "location": ROOT + "/private/index.json", "credentials": {"username": "studio-fixture", "secret": "incorrect"}})
    except RuntimeError as error:
        assert "Check the URL, protocol, and access credentials" in str(error), error
    else:
        raise AssertionError("The private feed accepted an invalid credential.")

    root = api(origin, "/mounted-folders")
    assert "team" in root["children"] and root["folder"]["workerPath"] == "/feeds"
    team = api(origin, "/mounted-folders?path=team")
    assert team["folder"]["workerPath"] == "/feeds/team" and team["archiveCount"] == 1
    definitions = [
        {"name": "Public v3 fixture", "kind": "NuGet", "location": ROOT + "/public/index.json"},
        {"name": "Private v3 fixture", "kind": "NuGet", "location": ROOT + "/private/index.json",
         "credentials": {"username": "studio-fixture", "secret": "fixture-read-token"}},
        {"name": "Mounted feed", "kind": "Folder", "location": "team"},
    ]
    results = []
    for spec in definitions:
        source = api(origin, "/package-sources", spec)
        assert "credentials" not in source
        prefix = f"/package-sources/{source['id']}"
        if source["kind"] == "NuGet" and not source["authenticated"]:
            found = []
            offset = 0
            while offset is not None:
                page = api(origin, prefix + f"/browse?offset={offset}")
                assert len(page["packages"]) <= 20
                found.extend(item["id"] for item in page["packages"])
                assert page["nextOffset"] is None or page["nextOffset"] > offset
                offset = page["nextOffset"]
            assert len(found) == len(set(found)) == 49, found
            assert PACKAGE not in found
            query = urllib.parse.urlencode({"query": "rivetline.browse.item?5"})
            matches = api(origin, prefix + "/browse?" + query)
            assert [item["id"] for item in matches["packages"]] == [f"Rivetline.Browse.Item{i:02}" for i in range(5, 46, 10)]
            assert matches["nextOffset"] is None
        if source["kind"] == "Folder":
            stable = api(origin, prefix + "/browse")
            assert not stable["packages"]
            assert stable["inventory"] == {"packages": 1, "versions": 1, "prereleases": 1,
                                             "hasMatchingPrereleases": True, "folder": team["folder"]}
        if source["authenticated"] or source["kind"] == "Folder":
            page = api(origin, prefix + "/browse?prerelease=true")
            assert PACKAGE in {item["id"] for item in page["packages"]}, page
        found = api(origin, prefix + "/search?" + urllib.parse.urlencode({"query": "Hello", "prerelease": "true"}))
        assert PACKAGE in found, found
        versions = api(origin, prefix + "/versions?" + urllib.parse.urlencode({"package": PACKAGE, "prerelease": "true"}))
        package, = [item for item in versions if item["version"] == VERSION]
        print(f"{source['name']}: found {package['id']} {package['version']}", flush=True)
        inspection = api(origin, "/discovery/inspect", {"sourceId": source["id"], "package": package})
        assert "fixture-read-token" not in json.dumps(inspection)
        assert inspection["package"]["id"] == PACKAGE and inspection["package"]["version"] == VERSION
        recipe = api(origin, "/editions", {"name": source["name"], "platform": settings["defaultPlatform"],
                   "helloEnabled": True, "sourceId": source["id"], "packages": [package]})
        result = build(origin, recipe)
        target, = result["receipt"]["targets"]
        baked, = [item for item in target["packages"] if item["id"] == PACKAGE]
        assert baked["sha512"] == inspection["package"]["sha512"]
        results.append(target["packages"])
        if source["authenticated"]:
            bundle = proof / "private-feed-replay.zip"
            download(origin, result, "bundle", bundle)
            pinned = proof / "recipe"
            with zipfile.ZipFile(bundle) as archive:
                assert not any("credentials" in path or "NuGet.Config" in path for path in archive.namelist())
                recipe_bytes = archive.read("recipe.json")
                assert ROOT.encode() not in recipe_bytes
                assert b"fixture-read-token" not in recipe_bytes
                assert b"fixture-read-token" not in archive.read("distribution.lock.json")
                archive.extractall(pinned)
            subprocess.run([cli, "build", "--recipe", str(pinned / "recipe.json"), "--locked",
                            "--lock", str(pinned / "distribution.lock.json"), "--output", str(proof / "replay")], check=True)
            replay = json.loads((proof / "replay/build-receipt.json").read_text())
            assert replay["lockSha256"] == result["receipt"]["lockSha256"]
            assert replay["targets"][0]["packages"] == target["packages"]
    assert results[0] == results[1] == results[2]
    assert "fixture-read-token" not in json.dumps(api(origin, "/package-sources"))
    (proof / "result.txt").write_text(
        "Public and authenticated HTTPS v3 feeds and a mounted folder supplied the same exact package bytes.\n"
        "The catalog paged through all 49 stable package IDs on the public feed, matched a wildcard, and browsed the private feed and mounted folder.\n"
        "The private feed rejected incorrect credentials. The exported private-feed build replayed without feed access.\n"
    )
    print((proof / "result.txt").read_text(), flush=True)


if __name__ == "__main__":
    url, tool, evidence = sys.argv[1:]
    verify(url, tool, Path(evidence).resolve())
