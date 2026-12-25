"""Stage a published Elsa Essentials image as a Studio application on PostgreSQL."""
import argparse
import hashlib
import io
import json
from pathlib import Path
import subprocess
import tarfile
import tempfile
import zipfile

from stage import add_planner, build_planner, context_hash

IMAGE = "docker.io/elsaworkflows/elsa-essentials-host"
FEED = "app/profile-packages/"
PROFILE = ("app/nuplane.lock.json", "app/profile-desired.json")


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


def read_features(packages, enabled):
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
    for name in enabled.keys() - {feature["id"] for feature in features}:
        features.append(dict(id=name, manifestId=None, packageId=None, requires=[], publicBooleanSettings=[]))
    return sorted(features, key=lambda feature: feature["id"])


def stage(keelchart, version, root, platform, work):
    if root.exists():
        raise SystemExit("Choose a fresh output directory.")
    digest, image = inspect(IMAGE + ":" + version, platform)
    labels = image["config"]["Labels"]
    base = "docker.io/" + labels["org.opencontainers.image.base.name"]
    base_digest, base_image = inspect(base, platform)
    layers = base_image["rootfs"]["diff_ids"]
    if image["rootfs"]["diff_ids"][:len(layers)] != layers:
        raise ValueError(f"{base} is no longer the base of Essentials {version}.")
    files = added_files(IMAGE + "@" + digest, platform, len(layers), work)
    packages = {name.removeprefix(FEED): files.pop(name) for name in list(files) if name.startswith(FEED)}

    root.mkdir(parents=True)
    add_planner(build_planner(keelchart, work), root)

    def save(path, data):
        path = root / path
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data if isinstance(data, bytes) else (json.dumps(data, indent=2) + "\n").encode())

    def declare(name, document):
        save(name + ".json", document)
        return dict(id=document["id"], revision=document["revision"],
                    sha256=hashlib.sha256((root / (name + ".json")).read_bytes()).hexdigest())

    # Studio edits one shell file, so the image's PostgreSQL settings move into it.
    shells = json.loads(files.pop("app/shells.json"))
    enabled = shells["CShells"]["Shells"]["default"]["Features"]
    postgres = json.loads(files.pop("app/shells.PostgreSql.json"))["CShells"]["Shells"]["default"]["Features"]
    app = json.loads(Path(__file__).with_name("published.json").read_bytes())
    for feature, settings in postgres.items():
        # Studio starts the image without a network, so that check goes back to SQLite.
        sqlite = {"Provider": enabled[feature].get("Provider", "Sqlite")}
        if "SqlitePath" in enabled[feature]:
            sqlite["SqlitePath"] = enabled[feature].pop("SqlitePath")
        enabled[feature].update(settings)
        for name, value in sqlite.items():
            app["readiness"]["environment"][f"CShells__Shells__default__Features__{feature}__{name}"] = value
    save("application.json", app)
    save("server/shells.json", shells)
    for name in PROFILE:
        save("server/" + name, files.pop(name))
    settings = sorted(name.removeprefix("app/") for name in files)
    for name in settings:
        save("server/" + name, files["app/" + name])
    save("server/Dockerfile", "\n".join([
        "FROM rivetline-base",
        "COPY --from=rivetline-packages / /" + FEED,
        "COPY " + " ".join(PROFILE) + " /app/",
        # Elsa saves feature changes in its own settings.
        "COPY --chown=1654:1654 " + " ".join(["shells.json", *settings]) + " /app/", ""]).encode())
    for name, data in packages.items():
        save("archives/server/" + FEED + name, data)

    pins = [dict(id=p["id"], version=p["version"], sha512=p["hash"].removeprefix("sha512:"))
            for p in json.loads((root / "server/app/nuplane.lock.json").read_bytes())["packages"]]
    host, base = "elsa.essentials/server", base.rsplit(":", 1)[0] + "@" + base_digest
    revision = labels["org.opencontainers.image.revision"]
    save("recipe.json", dict(
        schemaVersion=1, source=dict(repository="https://github.com/elsa-workflows/elsa-foundation", revision=revision),
        targets=[dict(name="server", platform=platform, baseImage=base, context="server", allowPrerelease=True,
                      packageFeed="archives/server/" + FEED[:-1], packageInventory="server/app/nuplane.lock.json")]))
    alerts = "elsa.essentials/secret-alerts"
    intent = dict(
        schema="keelchart/pilot-1",
        catalog=declare("catalog", dict(
            id="elsa.essentials", revision="1",
            capabilities=[dict(id="elsa.essentials/alerts", title=app["capability"], contributions=[alerts])],
            contributions=[dict(id=alerts, revision="1", requires=[])])),
        preset=declare("preset", dict(id="elsa.essentials/baseline", revision=revision, targets=[dict(
            id="server", host=host, platform=platform, baseImage=base, contextSha256=context_hash(root / "server"),
            packageSource=FEED[:-1], packages=pins, enabled=sorted(enabled), disabled=[])])),
        mappings=declare("mappings", dict(
            id="elsa.essentials/bindings", revision="1", catalogId="elsa.essentials", catalogRevision="1",
            presetId="elsa.essentials/baseline", presetRevision=revision,
            rules=[dict(contribution=alerts, target="server", host=host, packages=[], features=["SecretsAttention"],
                        settings=[], assets=[])])),
        inventory=declare("inventory", dict(id="elsa.essentials/manifests", revision=revision, hosts=[dict(
            id=host, available=[], features=read_features(packages, enabled))])),
        enable=[], remove=[], settings=[])
    save(app["baseline"] + ".json", dict(intent, capabilities=[]))
    save(app["reference"] + ".json", dict(intent, capabilities=["elsa.essentials/alerts"]))
    print(f"Elsa Essentials {version} for {platform} is ready at {root}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("keelchart", type=Path, help="Keelchart checkout")
    parser.add_argument("version", help="Published image tag, e.g. 4.0.0-preview.4000")
    parser.add_argument("output", type=Path)
    parser.add_argument("--platform", choices=["linux/amd64", "linux/arm64"], default="linux/amd64")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as temp:
        stage(args.keelchart.resolve(), args.version, args.output.resolve(), args.platform, Path(temp))
