"""Prove deployment-only authentication and locked startup additions on the stock host."""

import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
import uuid
import zipfile

from prepare_docker_archive import prepare
from test_studio import STOCK, api, build, docker, download, wait_for_studio
from test_studio_resolution import reject


ROOT = "https://feed-fixture:8443"
PACKAGE = "Rivetline.Studio.StartupFeature"
BAKED = "Nuplane.ImageBuilder.Examples.Hello"
VARIABLE = "RIVETLINE_FEED_PRIVATE"
DEPLOYMENT_SECRET = "deploy-fixture:deploy-read-token"


def verify(origin, cli, proof, fixture, ca):
    proof.mkdir()
    settings = wait_for_studio(origin)
    # Exercise contract identity with the actual transitive archives from the
    # fixture's locked restore. The offline replay must retain every reviewed pin.
    dependencies = api(origin, "/package-sources", {"name": "Startup test dependencies"})
    hello = Path(__file__).resolve().parents[1] / "examples" / "StudioHello"
    assets = json.loads((hello / "obj" / "project.assets.json").read_text())
    for name, item in json.loads((hello / "packages.lock.json").read_text())["dependencies"]["net10.0"].items():
        version = item["resolved"]
        relative = Path(name.lower()) / version / f"{name.lower()}.{version}.nupkg"
        archive = next(Path(root) / relative for root in assets["packageFolders"] if (Path(root) / relative).is_file())
        api(origin, f"/package-sources/{dependencies['id']}/packages", archive.read_bytes())
    request = {"baseId": STOCK, "platform": settings["defaultPlatform"], "sourceId": settings["sampleSource"]["id"],
               "packages": [{"id": BAKED, "version": settings["package"]["version"]}]}
    review = api(origin, "/dependency-reviews/search", {"request": request, "additionalSourceIds": [dependencies["id"]]})
    reviewed = {p["id"]: p["sha512"] for p in review["packages"]}
    assert {"CShells.Abstractions", "CShells.AspNetCore.Abstractions"} <= {
        p["id"] for p in review["packages"] if not p["direct"]}
    source = str(uuid.uuid4())
    definition = {"sourceId": source, "name": "Private deployment feed", "serviceIndex": ROOT + "/private/index.json",
                  "credentialVariable": VARIABLE}
    startup = {"enabled": True, "feeds": [definition],
               "packages": [{"sourceId": source, "id": PACKAGE, "version": "1.0.0"}]}
    edition = request | {"name": f"Startup packages E2E {os.getpid()}", "dependencyReviewId": review["id"],
               "helloEnabled": True, "startup": startup,
               "shellsJson": json.dumps({"CShells": {"Shells": {"default": {
                   "Values": {"Route": "demo"}, "Configuration": {"WebRouting": {"Path": "$value:Route"}},
                   "Features": {"Hello": True, "StartupFixture": True}}}}})}
    reject(origin, "/editions", edition | {"startup": startup | {"feeds": [definition | {"credentialVariable": "literal-secret"}]}},
           "Enter a deployment variable name")
    reject(origin, "/editions", edition | {"startup": startup | {"packages": [
        {"sourceId": source, "id": BAKED, "version": settings["package"]["version"]}]}}, "is already baked")

    saved = api(origin, "/editions", edition)
    assert saved["startup"]["feeds"][0]["connected"] is False
    duplicate = api(origin, f"/editions/{saved['id']}/duplicate", {"name": edition["name"] + " variant"})
    assert duplicate["startup"] == saved["startup"]
    disabled = api(origin, f"/editions/{duplicate['id']}", edition | {"name": duplicate["name"], "startup": {"enabled": False}})
    assert disabled["startup"] is None

    docker("stop", fixture)
    try:
        job = build(origin, saved)
        assert {p["id"]: p["sha512"] for p in job["receipt"]["targets"][0]["packages"]} == reviewed
        assert PACKAGE not in reviewed
        bundle = proof / "startup.zip"
        download(origin, job, "bundle", bundle)
        recipe = proof / "recipe"
        with zipfile.ZipFile(bundle) as archive:
            startup_bytes = archive.read("context/startup.json")
            config = json.loads(startup_bytes)
            assert config["feeds"] == saved["startup"]["feeds"]
            assert config["packages"] == startup["packages"]
            assert DEPLOYMENT_SECRET.encode() not in startup_bytes and b"fixture-read-token" not in startup_bytes
            assert b"deploy-read-token" not in archive.read("distribution.lock.json")
            assert "context/CShells.Host.dll" not in archive.namelist()
            assert b"CShells.Host.dll" not in archive.read("context/Dockerfile")
            assert json.loads(archive.read("recipe.json"))["targets"][0]["baseImage"] == settings["baseImage"]
            assert len([name for name in archive.namelist() if name.endswith(".nupkg")]) == len(reviewed)
            archive.extractall(recipe)
        replay = proof / "replay"
        subprocess.run([cli, "build", "--recipe", str(recipe / "recipe.json"), "--locked",
                        "--lock", str(recipe / "distribution.lock.json"), "--output", str(replay)], check=True)
        builder = os.environ["BUILDX_BUILDER"]
        assert docker("inspect", f"buildx_buildkit_{builder}0", "--format", "{{.HostConfig.NetworkMode}}",
                      capture_output=True).stdout.strip() == "none"
        receipt_path = replay / "build-receipt.json"
        receipt = json.loads(receipt_path.read_text())
        assert receipt["lockSha256"] == job["receipt"]["lockSha256"]
    finally:
        docker("start", fixture)

    tag = f"rivetline-startup-proof:{os.getpid()}"
    loadable = proof / "loadable.tar"
    target = prepare(receipt_path, replay / Path(receipt["targets"][0]["archive"]).name, loadable, tag)
    loaded = docker("load", "--input", str(loadable), capture_output=True).stdout
    loadable.unlink()
    image_ids = re.findall(r"Loaded image ID: (sha256:[a-f0-9]{64})", loaded)
    for candidate in (tag, target["imageManifestDigest"], target["configDigest"], *image_ids):
        image = subprocess.run(["docker", "image", "inspect", candidate], capture_output=True)
        if image.returncode == 0:
            docker("tag", candidate, tag)
            break
    else:
        raise AssertionError("Docker did not load the verified startup image.")

    network = next(iter(json.loads(docker("inspect", fixture, "--format", "{{json .NetworkSettings.Networks}}",
        capture_output=True).stdout)))
    args = ["--network", network, "--pull", "never", "--mount", f"type=bind,source={ca},target=/fixture-ca.pem,readonly",
            "--env", "SSL_CERT_FILE=/fixture-ca.pem"]
    try:
        missing = docker("run", "-d", *args, tag, capture_output=True).stdout.strip()
        try:
            logs = wait_for_message(missing, f"Supply the deployment credential variable {VARIABLE}")
            assert DEPLOYMENT_SECRET not in logs
        finally:
            docker("rm", "-f", missing, stdout=subprocess.DEVNULL)

        container = docker("run", "-d", *args, "--env", VARIABLE, tag, capture_output=True,
                           env=os.environ | {VARIABLE: DEPLOYMENT_SECRET}).stdout.strip()
        try:
            logs = wait_for_message(container, "Application started.")
            assert DEPLOYMENT_SECRET not in logs
            assert "deploy-read-token" not in logs and "fixture-read-token" not in logs
            # ApplicationStarted triggers asynchronous shell discovery and activation.
            deadline = time.monotonic() + 35
            while time.monotonic() < deadline:
                state = docker("inspect", "-f", "{{if .State.Running}}{{.State.Health.Status}}{{else}}exited{{end}}",
                               container, capture_output=True).stdout.strip()
                if state != "starting":
                    break
                time.sleep(1)
            assert state == "healthy", docker("logs", container, capture_output=True).stdout
            for route, expected in (("/demo/hello", "Hello from a NuGet feature."),
                                    ("/demo/startup-fixture", "Loaded from a deployment feed.")):
                response = docker("exec", container, "bash", "-ec",
                    f"exec 3<>/dev/tcp/127.0.0.1/8080; printf 'GET {route} HTTP/1.1\\r\\nHost: localhost\\r\\nConnection: close\\r\\n\\r\\n' >&3; cat <&3",
                    capture_output=True).stdout
                assert re.match("HTTP/1.1 200 ", response) and expected in response, (route, response)
            lock = json.loads(docker("exec", container, "cat", "/app/.nuplane/startup.lock.json", capture_output=True).stdout)
            extra = next(item for item in lock["packages"] if item["id"] == PACKAGE)
            assert extra["feed"] == "runtime-" + source.replace("-", "") and extra["version"] == "1.0.0"
            pinned = {item["id"]: item["hash"] for item in lock["packages"] if item["feed"] == "baked"}
            assert pinned == {name: "sha512:" + digest for name, digest in reviewed.items()}
        finally:
            docker("rm", "-f", container, stdout=subprocess.DEVNULL)
    finally:
        docker("image", "rm", tag, stdout=subprocess.DEVNULL)

    (proof / "result.txt").write_text(
        "An HTTPS deployment-only feed was declared without connecting it to Studio. With the feed stopped, Studio built "
        "the image and the packed CLI replayed its distribution lock. No runtime package archive was baked.\n"
        "The container refused startup without its deployment credential. A separately supplied credential enabled "
        "the startup feature. Both routes returned 200 with the full Hello dependency graph, including both CShells "
        "contracts. The runtime lock preserved every baked hash and pinned the extra package.\n")
    print((proof / "result.txt").read_text(), flush=True)


def wait_for_message(container, message):
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        reply = docker("logs", container, capture_output=True)
        logs = reply.stdout + reply.stderr
        if message in logs:
            return logs
        if "Hosting failed to start" in logs or "Unhandled exception." in logs:
            break
        time.sleep(1)
    raise AssertionError(logs)


if __name__ == "__main__":
    url, tool, evidence, fixture, ca = sys.argv[1:]
    verify(url, tool, Path(evidence).resolve(), fixture, Path(ca).resolve())
