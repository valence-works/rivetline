"""Stage a published Elsa Essentials image as a Studio application on PostgreSQL."""
import argparse
import base64
import hashlib
import io
import json
from pathlib import Path
import subprocess
import tarfile
import tempfile
import urllib.request
import zipfile

from stage import add_planner, approvals_catalog, build_planner, context_hash

IMAGE = "docker.io/elsaworkflows/elsa-essentials-host"
FEED = "app/profile-packages/"
PROFILE = ["app/nuplane.lock.json", "app/profile-desired.json"]
WRITABLE = ["shells.json", "appsettings.json"]
HERE = Path(__file__).parent
# These stores inherit the persistence resource that a deployment selects. The workflow engine follows the last one.
WORKFLOW_STORES = ["ActivitiesDesignEntityFrameworkCore", "WorkflowsDesignEntityFrameworkCore",
                   "WorkflowsPublishingEntityFrameworkCore", "WorkflowsRuntimeTestScopeEntityFrameworkCorePersistence",
                   "WorkflowsRuntimeArtifactsEntityFrameworkCorePersistence"]


def inspect(image, platform):
    """Return the index digest and the platform's image configuration from the registry."""
    def field(name):
        return json.loads(subprocess.check_output(["docker", "buildx", "imagetools", "inspect", image,
                                                   "--format", "{{json ." + name + "}}"]))
    return field("Manifest")["digest"], field("Image")[platform]


def added_files(image, platform, layer_count, work):
    """Read the files that Essentials adds to its base, so that nothing in a newer preview is left out unnoticed."""
    subprocess.run(["docker", "pull", "--quiet", "--platform", platform, image], check=True)
    subprocess.run(["docker", "image", "save", "--platform", platform, "-o", work / "image.tar", image], check=True)
    files = {}
    with tarfile.open(work / "image.tar") as archive:
        manifest, = json.load(archive.extractfile("manifest.json"))
        for layer in manifest["Layers"][layer_count:]:
            with tarfile.open(fileobj=archive.extractfile(layer)) as content:
                for member in content:
                    if member.isdir() or member.name.startswith("tmp/"):
                        continue
                    if not member.isfile() or not member.name.startswith("app/") or "/.wh." in member.name:
                        raise ValueError("Unexpected change to the base image: " + member.name)
                    files[member.name] = content.extractfile(member).read()
    return files


def read_features(packages, names):
    features = []
    for name, data in packages.items():
        with zipfile.ZipFile(io.BytesIO(data)) as package:
            if "elsa-package.json" not in package.namelist():
                continue
            manifest = json.loads(package.read("elsa-package.json"))
        for feature in manifest["features"]:
            features.append(dict(
                id=feature["extensions"]["cshellsFeatureName"], manifestId=feature["id"], packageId=manifest["package"]["id"],
                requires=[d["featureId"] for d in feature["dependencies"] if d.get("featureId") and not d["optional"]],
                publicBooleanSettings=[s["name"] for s in feature["settings"] if s["jsonType"] == "boolean" and
                                       not s["secret"] and not s["extensions"].get("sensitive")]))
    # The host itself provides the features that no package declares.
    for name in names - {feature["id"] for feature in features}:
        features.append(dict(id=name, manifestId=None, packageId=None, requires=[], publicBooleanSettings=[]))
    return sorted(features, key=lambda feature: feature["id"])


def package_versions(image, platform):
    """Read which package versions belong to this Elsa release. Previews up to 4000 have no such list."""
    script = "test ! -e /app/package-versions.json || cat /app/package-versions.json"
    return json.loads(subprocess.check_output(["docker", "run", "--rm", "--platform", platform, "--network", "none",
                                               "--entrypoint", "sh", image, "-c", script]) or "{}")


def decision_packages(version, image, platform):
    """Download the Decisions packages that belong to this Elsa release."""
    document = json.loads((HERE / "decisions.json").read_bytes())
    packages = document["packages"]
    if version != document["elsa"]:
        versions = package_versions(image, platform)
        if not versions:
            raise SystemExit(f"Elsa {version} does not list its package versions. Choose {document['elsa']} or later.")
        missing = [package["id"] for package in packages if package["id"] not in versions]
        if missing:
            raise SystemExit(f"Elsa {version} does not list {', '.join(missing)}. Update decisions.json for this release.")
        packages = [dict(id=package["id"], version=versions[package["id"]]) for package in packages]
    pins, archives = [], {}
    for package in packages:
        # Studio looks for archives by their lowercase name.
        name = f"{package['id']}.{package['version']}.nupkg".lower()
        url = f"{document['feed']}/v3/packages/{package['id']}/{package['version']}/{name}".lower()
        with urllib.request.urlopen(url, timeout=60) as response:
            archives[name] = response.read()
        sha512 = base64.b64encode(hashlib.sha512(archives[name]).digest()).decode()
        if package.get("sha512", sha512) != sha512:
            raise ValueError("Changed package: " + name)
        pins.append(dict(id=package["id"], version=package["version"], sha512=sha512))
    return pins, archives


def stage(keelchart, version, root, platform, work, decisions=False):
    if root.exists():
        raise SystemExit("Choose a fresh output directory.")
    digest, image = inspect(IMAGE + ":" + version, platform)
    extra_pins, extras = decision_packages(version, IMAGE + "@" + digest, platform) if decisions else ([], {})
    labels = image["config"]["Labels"]
    base = "docker.io/" + labels["org.opencontainers.image.base.name"]
    base_digest, base_image = inspect(base, platform)
    layers = base_image["rootfs"]["diff_ids"]
    if image["rootfs"]["diff_ids"][:len(layers)] != layers:
        raise ValueError(f"{base} is no longer the base of Essentials {version}.")
    if {**image["config"], "Labels": None} != {**base_image["config"], "Labels": None}:
        raise ValueError(f"Essentials {version} changes the container configuration of its base.")
    files = added_files(IMAGE + "@" + digest, platform, len(layers), work)
    packages = {name.removeprefix(FEED): files.pop(name) for name in list(files) if name.startswith(FEED)}

    # Studio edits one shell file, so the image's PostgreSQL settings move into it.
    overlay = "app/shells.PostgreSql.json"
    if overlay not in files:
        raise SystemExit(f"Essentials {version} has no PostgreSQL settings. Choose 4.0.0-preview.4000 or later.")
    shells = json.loads(files.pop("app/shells.json"))
    selected = shells["CShells"]["Shells"]["default"]["Features"]
    app = json.loads((HERE / "published.json").read_bytes())
    if decisions:
        app.update(json.loads((HERE / "application.json").read_bytes()))
    postgresql = json.loads(files.pop(overlay))
    provided = postgresql["CShells"]["Shells"]["default"].pop("Features")
    if postgresql != {"CShells": {"Shells": {"default": {}}}}:
        # Leaving these out would silently keep stores on SQLite.
        raise SystemExit(f"Essentials {version} has PostgreSQL settings that this script does not know: {json.dumps(postgresql)}")
    for feature, settings in provided.items():
        if decisions and feature in WORKFLOW_STORES:
            continue  # A provider here would override the resource that the deployment selects.
        # Studio starts the image without a network, so that check goes back to SQLite.
        sqlite = {"Provider": selected[feature].get("Provider", "Sqlite")}
        if "SqlitePath" in selected[feature]:
            sqlite["SqlitePath"] = selected[feature].pop("SqlitePath")
        selected[feature].update(settings)
        for name, value in sqlite.items():
            app["readiness"]["environment"][f"CShells__Shells__default__Features__{feature}__{name}"] = value
    disabled = sorted(name for name, value in selected.items() if value is False)
    features = read_features({**packages, **extras}, selected.keys())
    if "SecretsAttention" not in [feature["id"] for feature in features]:
        raise ValueError("Choose another optional feature for the example capability.")

    profile = {name: files.pop(name) for name in PROFILE}
    settings = {name.removeprefix("app/"): data for name, data in files.items()}
    settings["shells.json"] = json.dumps(shells, indent=2).encode()
    if any("/" in name for name in settings):
        raise ValueError("Unexpected directory in " + ", ".join(settings))
    for name in settings:
        if name.startswith("shells.") and name != "shells.json":
            # An empty entry in an environment's file would switch a feature on again that Studio switched off.
            document = json.loads(settings[name])
            shell = document["CShells"]["Shells"]["default"]
            shell["Features"] = {key: value for key, value in shell["Features"].items() if value != {}}
            settings[name] = json.dumps(document, indent=2).encode()

    root.mkdir(parents=True)
    planner = build_planner(keelchart, work)
    add_planner(planner, root)

    def save(path, data):
        path = root / path
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data if isinstance(data, bytes) else (json.dumps(data, indent=2) + "\n").encode())

    def declare(name, document):
        save(name + ".json", document)
        return dict(id=document["id"], revision=document["revision"],
                    sha256=hashlib.sha256((root / (name + ".json")).read_bytes()).hexdigest())

    save("application.json", app)
    for name, data in {**profile, **settings}.items():
        save("server/" + name, data)
    save("server/Dockerfile", "\n".join([
        "FROM rivetline-base",
        "COPY --from=rivetline-packages / /" + FEED,
        "COPY " + " ".join(PROFILE + sorted(settings.keys() - set(WRITABLE))) + " /app/",
        "COPY --chown=1654:1654 " + " ".join(WRITABLE) + " /app/", ""]).encode())
    for name, data in {**packages, **extras}.items():
        save("archives/server/" + FEED + name, data)

    pins = [dict(id=p["id"], version=p["version"], sha512=p["hash"].removeprefix("sha512:"))
            for p in json.loads(profile["app/nuplane.lock.json"])["packages"]]
    host, base = "elsa.essentials/server", base.rsplit(":", 1)[0] + "@" + base_digest
    revision = labels["org.opencontainers.image.revision"]
    save("recipe.json", dict(
        schemaVersion=1, source=dict(repository="https://github.com/elsa-workflows/elsa-foundation", revision=revision),
        targets=[dict(name="server", platform=platform, baseImage=base, context="server", allowPrerelease=True,
                      packageFeed="archives/server/" + FEED[:-1], packageInventory="server/app/nuplane.lock.json")]))
    def rule(contribution, features, packages=(), **more):
        return dict(contribution=contribution, target="server", host=host, packages=list(packages), features=features,
                    settings=[], assets=[], **more)

    def store(feature):
        return [dict(slot="store", feature=feature, provider="postgresql")]

    if decisions:
        schema, catalog = "keelchart/connections-1", approvals_catalog(planner)
        baseline, reference = ["example/workflows-base"], ["example/purchase-approval"]
        rules = [rule("example/decisions", ["ActorDecisionsWorkflows", "DecisionsApi", "DecisionsDesign",
                                            "DecisionsEntityFrameworkCore"], extra_pins,
                      slots=store("DecisionsEntityFrameworkCore")),
                 rule("example/workflows", [*WORKFLOW_STORES, "WorkflowsRuntimeKernelHosting"],
                      slots=store("WorkflowsDesignEntityFrameworkCore"))]
    else:
        alerts = "elsa.essentials/secret-alerts"
        schema, baseline, reference = "keelchart/pilot-1", [], ["elsa.essentials/alerts"]
        catalog = dict(id="elsa.essentials", revision="1",
                       capabilities=[dict(id=reference[0], title=app["capability"], contributions=[alerts])],
                       contributions=[dict(id=alerts, revision="1", requires=[])])
        rules = [rule(alerts, ["SecretsAttention"])]
    intent = dict(
        schema=schema,
        catalog=declare("catalog", catalog),
        preset=declare("preset", dict(id="elsa.essentials/baseline", revision=revision, targets=[dict(
            id="server", host=host, platform=platform, baseImage=base, contextSha256=context_hash(root / "server"),
            packageSource=FEED[:-1], packages=pins, enabled=sorted(selected.keys() - set(disabled)), disabled=disabled)])),
        mappings=declare("mappings", dict(
            id="elsa.essentials/bindings", revision="1", catalogId=catalog["id"], catalogRevision=catalog["revision"],
            presetId="elsa.essentials/baseline", presetRevision=revision, rules=rules)),
        inventory=declare("inventory", dict(id="elsa.essentials/manifests", revision=revision, hosts=[dict(
            id=host, available=extra_pins, features=features)])),
        enable=[], remove=[], settings=[])
    save(app["baseline"] + ".json", dict(intent, capabilities=baseline))
    save(app["reference"] + ".json", dict(intent, capabilities=reference))
    print(f"Elsa Essentials {version} for {platform} is ready at {root}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("keelchart", type=Path, help="Keelchart checkout")
    parser.add_argument("version", help="Published image tag, e.g. 4.0.0-preview.4000")
    parser.add_argument("output", type=Path)
    parser.add_argument("--platform", choices=["linux/amd64", "linux/arm64"], default="linux/amd64")
    parser.add_argument("--decisions", action="store_true",
                        help="Offer Decisions and let deployments share or split the PostgreSQL databases")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as temp:
        stage(args.keelchart.resolve(), args.version, args.output.resolve(), args.platform, Path(temp), args.decisions)
