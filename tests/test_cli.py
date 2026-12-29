"""Rivetline CLI contract tests. NuGet resolution is real and Docker is isolated."""
import base64
import hashlib
import json
import os
from pathlib import Path
import stat
import shutil
import subprocess
import sys
import tempfile
import unittest
import zipfile


CLI = Path(__file__).resolve().parents[1] / "src/ValenceWorks.Rivetline.Cli/bin/Release/net10.0/ValenceWorks.Rivetline.Cli.dll"
SDK_CHECKS = Path(__file__).resolve().parent / "SdkChecks/bin/Release/net10.0/SdkChecks.dll"
BASE = "example.invalid/foundation@sha256:" + "1" * 64
SOURCE = {"repository": "https://example.invalid/application", "revision": "2" * 40}

DOCKER = r"""
import hashlib, io, json, os, pathlib, sys, tarfile, time
p = pathlib.Path.cwd()
if 'TEST_RUNTIME' in os.environ:
    scenario = os.environ['TEST_RUNTIME']
    with open(os.environ['TEST_COMMANDS'], 'a') as calls:
        calls.write(json.dumps(sys.argv[1:]) + '\n')
    if sys.argv[1] == 'image':
        arch = 'arm/v7' if '.Variant' in sys.argv[4] else 'arm64'
        print('sha256:' + '2'*64 + (' linux/amd64' if scenario == 'platform' else ' linux/' + arch))
    elif sys.argv[1] == 'save':
        mismatch = scenario == 'digest' or (scenario == 'identity' and sys.argv[-1].startswith('sha256:'))
        with tarfile.open(sys.argv[3],'w') as archive:
            for name, data in [('manifest.json', b'[{"Config":"config","RepoTags":["test:tag"]}]'),
                               ('config', b'other' if mismatch else b'quartz')]:
                info = tarfile.TarInfo(name)
                info.size = len(data)
                archive.addfile(info, io.BytesIO(data))
    elif sys.argv[1] == 'inspect':
        print({'healthy':'true healthy','missing':'true missing','stopped':'false unhealthy'}.get(scenario,'true starting'))
    elif sys.argv[1] == 'run':
        pathlib.Path(os.environ['RIVETLINE_TEST_STARTED']).touch()
    else:
        assert sys.argv[1] == 'rm'
    sys.exit(0)
if sys.argv[1] in ('pull', 'create', 'rm'):
    sys.exit(0)
if sys.argv[1:3] == ['image', 'inspect']:
    labels = {'tfm':'net10.0', 'deps':'/app/Host.deps.json', 'contract':os.getenv('TEST_CONTRACT','2'),
              'provided':os.getenv('TEST_PROVIDED','Shared')}
    if 'TEST_VERSIONS' in os.environ:
        labels['versions'] = '/app/versions.json'
    print(('linux/arm/v7 ' if '.Variant' in sys.argv[4] else 'linux/arm64 ') + json.dumps({'io.valenceworks.image-profile.'+k:v for k,v in labels.items()}))
    sys.exit(0)
if sys.argv[1] == 'cp':
    if '/appsettings' in sys.argv[2]:
        settings = json.loads(os.getenv('TEST_SETTINGS', '{}')).get(sys.argv[2].split('/')[-1])
        if settings is None:
            sys.exit(1)
        pathlib.Path(sys.argv[-1]).write_text(settings)
        sys.exit(0)
    if sys.argv[2].endswith('/versions.json'):
        pathlib.Path(sys.argv[-1]).write_text(os.environ['TEST_VERSIONS'])
        sys.exit(0)
    pathlib.Path(sys.argv[-1]).write_text(json.dumps({'libraries':{
        'Shared/2.0.0':{'type':'package'},'Private/1.0.0':{'type':'package'},'Host/1.0.0':{'type':'project'}}}))
    sys.exit(0)
command = sys.argv[2]
if command == 'imagetools':
    print(json.dumps({'digest': sys.argv[4].split('@')[1]}))
    sys.exit(0)
if command == 'version':
    print('github.com/docker/buildx v0.37.2')
    sys.exit(0)
if command == 'inspect':
    print('Name: test-builder\nBuildKit version: v0.35.1')
    sys.exit(0)
if 'RIVETLINE_TEST_CONTEXT' in os.environ:
    assert not (p / 'context/ignored.txt').exists()
    pathlib.Path(os.environ['RIVETLINE_TEST_CONTEXT']).write_bytes((p / 'Dockerfile').read_bytes())
with open(p.parent.parent.parent / 'docker-calls', 'a', encoding='utf-8') as calls:
    calls.write(p.name + '\n')
if p.name == 'slow':
    pathlib.Path(os.environ['RIVETLINE_TEST_STARTED']).touch()
    time.sleep(120)
if p.name == 'broken':
    print('authenticated provider detail https://sensitive.invalid', file=sys.stderr)
    print('process exit code: 31', file=sys.stderr)
    sys.exit(12)
def blob(raw, media_type, **kwargs):
    if not isinstance(raw, bytes):
        raw = json.dumps(raw).encode()
    return {'digest':'sha256:' + hashlib.sha256(raw).hexdigest(),
            'size':len(raw), 'mediaType':media_type, **kwargs}, raw
platform = {'os':'linux','architecture':'arm64'}
layer, raw_layer = blob(b'layer bytes', 'application/vnd.oci.image.layer.v1.tar')
config, raw_config = blob({**platform,'rootfs':{'type':'layers','diff_ids':[layer['digest']]}},
                          'application/vnd.oci.image.config.v1+json')
if p.name == 'wrong-size':
    layer['size'] += 1
manifest, raw_manifest = blob({'schemaVersion':2,'config':config,'layers':[layer]},
                              'application/vnd.oci.image.manifest.v1+json', platform=platform)
index = {'schemaVersion':2,'manifests':[manifest]}
files = [('oci-layout', b'{"imageLayoutVersion":"1.0.0"}'), ('index.json',json.dumps(index).encode())]
for descriptor, raw in [(manifest, raw_manifest), (config, raw_config), (layer, raw_layer)]:
    if descriptor == layer and p.name == 'missing-layer':
        continue
    if descriptor == config and p.name == 'corrupt-config':
        raw = b'x' + raw[1:]
    files.append(('blobs/sha256/'+descriptor['digest'][7:], raw))
output = sys.argv[sys.argv.index('--output')+1].split('dest=',1)[1]
with tarfile.open(output, 'w') as archive:
    for name, raw in files:
        entry = tarfile.TarInfo(name)
        entry.size = len(raw)
        archive.addfile(entry, io.BytesIO(raw))
"""


class TestDistribution(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="rivetline-cli-tests-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.feed = self.root / "feed"
        self.feed.mkdir()
        self.context = self.root / "context"
        self.context.mkdir()
        (self.context / "Dockerfile").write_text("FROM rivetline-base\n")
        bin_dir = self.root / "bin"
        bin_dir.mkdir()
        docker = bin_dir / "docker"
        docker.write_text(f"#!{sys.executable}\n{DOCKER}")
        docker.chmod(stat.S_IRUSR | stat.S_IWUSR | stat.S_IXUSR)
        self.env = {**os.environ, "PATH": str(bin_dir) + os.pathsep + os.environ["PATH"], "DOTNET_NOLOGO": "1"}
        self.receipt = "build-receipt.json"

    def package(self, identity, version, dependencies=None):
        archive = self.feed / f"{identity.lower()}.{version}.nupkg"
        requires = "".join(f'<dependency id="{name}" version="{constraint}"/>'
                           for name, constraint in (dependencies or {}).items())
        groups = f"<dependencies>{requires}</dependencies>" if requires else ""
        with zipfile.ZipFile(archive, "w") as package:
            package.writestr(f"{identity}.nuspec", f'''<package><metadata><id>{identity}</id><version>{version}</version>
<authors>Rivetline Tests</authors><description>Local test fixture</description>{groups}</metadata></package>''')
            package.writestr("lib/net10.0/_._", "")
        return archive

    def target(self, name, **settings):
        return {"name": name, "platform": "linux/arm64", "baseImage": BASE,
                "context": "context", **settings}

    def write_recipe(self, *targets):
        (self.root / "recipe.json").write_text(json.dumps({"schemaVersion": 1, "source": SOURCE, "targets": targets}))

    def build(self, output, *flags, lock="lock.json", command="build"):
        return subprocess.run(
            ["dotnet", str(CLI), command, "--recipe", "recipe.json", "--output", output,
             *(["--lock", lock] if lock is not None else []), *flags],
            cwd=self.root, env=self.env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, check=False,
            timeout=90)

    def host_recipe(self, **roots):
        self.package("Shared", "1.0.0")
        self.package("Shared", "2.0.0")
        self.package("Private", "1.0.0")
        self.package("Module", "1.0.0", {"Shared": "[1.0.0,3.0.0)", "Private": "[1.0.0]"})
        self.write_recipe(self.target("server", useHostPackages=True, packageFeed="feed",
                                      packages={"Module": "1.0.0", **roots},
                                      assembly={"packagesTo": "/app/profile/packages", "nuplaneTo": "/app/profile"}))

    def test_host_packages_pin_transitives_and_check_replay(self):
        self.host_recipe()
        run = self.build("first", command="prepare")
        self.assertEqual(run.returncode, 0, run.stderr)
        path = self.root / "lock.json"
        lock = json.loads(path.read_bytes())
        target = lock["targets"][0]
        self.assertEqual(target["providedPackages"], {"Shared": "2.0.0"})
        self.assertEqual([p["id"] for p in target["packages"]], ["Module", "Private"])
        self.assertEqual(target["nuGetLock"]["dependencies"]["net10.0"]["Shared"]["resolved"], "2.0.0")
        replay = self.build("replay", "--locked")
        self.assertEqual(replay.returncode, 0, replay.stderr)
        target["providedPackages"]["Shared"] = "1.0.0"
        path.write_text(json.dumps(lock))
        self.assertNotEqual(self.build("drift", "--locked").returncode, 0)

    def test_host_packages_allow_floating_roots_and_platform_variants(self):
        self.host_recipe(Module=None)
        recipe = self.root / "recipe.json"
        recipe.write_text(recipe.read_text().replace("linux/arm64", "linux/arm/v7"))
        self.package("Module", "1.1.0", {"Shared": "[1.0.0,3.0.0)"})
        run = self.build("floating", command="prepare")
        self.assertEqual(run.returncode, 0, run.stderr)
        target = json.loads((self.root / "lock.json").read_bytes())["targets"][0]
        self.assertEqual(target["platform"], "linux/arm/v7")
        self.assertEqual([(p["id"], p["version"]) for p in target["packages"]], [("Module", "1.1.0")])

    def test_host_packages_keep_explicit_roots_and_v1_behavior(self):
        self.host_recipe(Shared="2.0.0")
        self.env["TEST_CONTRACT"] = "1"
        run = self.build("first", command="prepare")
        self.assertEqual(run.returncode, 0, run.stderr)
        target = json.loads((self.root / "lock.json").read_bytes())["targets"][0]
        self.assertEqual(target["providedPackages"], {"Shared": "2.0.0", "Private": "1.0.0"})
        self.assertEqual([p["id"] for p in target["packages"]], ["Module", "Shared"])

    def test_contract_1_leaves_out_the_projects_that_the_host_shares(self):
        self.host_recipe()
        self.package("Host", "1.0.0")
        self.package("Module", "1.0.0", {"Host": "[1.0.0,2.0.0)"})
        self.env["TEST_CONTRACT"] = "1"
        shares = '{ // the host accepts comments\n "Nuplane": { "HostProvidedPackages": %s } }'
        for index, (settings, baked) in enumerate((
                ({}, ["Host", "Module"]),
                ({"appsettings.json": shares % '["host"]'}, ["Module"]),
                ({"appsettings.json": shares % '[]', "appsettings.Production.json": shares % '["Host"]'}, ["Module"]))):
            self.env["TEST_SETTINGS"] = json.dumps(settings)
            run = self.build(f"output-{index}", command="prepare", lock=None)
            self.assertEqual(run.returncode, 0, run.stderr)
            target = json.loads((self.root / f"output-{index}/distribution.lock.json").read_bytes())["targets"][0]
            self.assertEqual([p["id"] for p in target["packages"]], baked)
        for index, settings in enumerate(('{ "Nuplane"', shares % '[1]', shares % '"Host"')):
            self.env["TEST_SETTINGS"] = json.dumps({"appsettings.json": settings})
            run = self.build(f"invalid-{index}", command="prepare", lock=None)
            self.assertIn("The host's appsettings.json is not valid.", run.stderr)

    def test_dependencies_get_the_version_that_the_host_names(self):
        for version in ("1.0.0", "1.0.1", "1.0.2"):
            self.package("Library", version)
        self.package("Module", "1.0.0", {"Library": "1.0.0"})
        def baked(output, packages, versions):
            self.env["TEST_VERSIONS"] = versions
            self.write_recipe(self.target("server", packageFeed="feed", useHostPackages=True, packages=packages,
                                          assembly={"packagesTo": "/app/profile/packages", "nuplaneTo": "/app/profile"}))
            run = self.build(output, command="prepare", lock=None)
            if run.returncode != 0:
                return run.stderr
            target = json.loads((self.root / output / "distribution.lock.json").read_bytes())["targets"][0]
            return {package["id"]: package["version"] for package in target["packages"]}
        fixed = json.dumps({"Library": "1.0.1", "Unused": "1.0.0"})
        self.assertEqual(baked("fixed", {"Module": "1.0.0"}, fixed), {"Module": "1.0.0", "Library": "1.0.1"})
        self.assertEqual(baked("chosen", {"Module": "1.0.0", "Library": "1.0.2"}, fixed), {"Module": "1.0.0", "Library": "1.0.2"})
        self.assertIn("NU1102 Library", baked("missing", {"Module": "1.0.0"}, json.dumps({"Library": "1.0.0.1"})))
        self.assertEqual(baked("preview", {"Module": "1.0.0"}, json.dumps({"Unused": "1.0.0-preview.1"})),
                         {"Module": "1.0.0", "Library": "1.0.0"})
        self.assertIn("The host's versions.json is not valid.", baked("invalid", {"Module": "1.0.0"}, "[]"))

    def test_packages_keep_dependencies_that_the_sdk_framework_supersedes(self):
        self.package("System.Text.Json", "8.0.0")
        self.package("Module", "1.0.0", {"System.Text.Json": "8.0.0"})
        self.write_recipe(self.target("server", packageFeed="feed", packages={"Module": "1.0.0"}))
        run = self.build("output")
        self.assertEqual(run.returncode, 0, run.stderr)
        target = json.loads((self.root / "lock.json").read_bytes())["targets"][0]
        self.assertEqual([p["id"] for p in target["packages"]], ["Module", "System.Text.Json"])

    def test_a_failed_resolution_names_the_package(self):
        self.package("Module", "1.0.0", {"Absent": "1.0.0"})
        self.write_recipe(self.target("server", packageFeed="feed", packages={"Module": "1.0.0"}))
        run = self.build("output")
        self.assertNotEqual(run.returncode, 0)
        self.assertIn("NU1101 Absent", run.stderr)

    def test_host_packages_fail_on_invalid_declarations_or_conflicts(self):
        self.host_recipe()
        for index, value in enumerate(("Missing", "Shared,shared", "Host")):
            self.env["TEST_PROVIDED"] = value
            self.assertNotEqual(self.build(f"invalid-{index}", command="prepare").returncode, 0)
        del self.env["TEST_PROVIDED"]
        self.host_recipe(Shared="1.0.0")
        self.assertNotEqual(self.build("conflict", command="prepare").returncode, 0)
        self.host_recipe()
        self.package("Module", "1.0.0", {"Shared": "[1.0.0]"})
        self.assertNotEqual(self.build("incompatible", command="prepare").returncode, 0)

    def test_prepare_and_build_share_one_lock_and_declared_files(self):
        module = self.package("Example.Module", "1.0.0")
        with zipfile.ZipFile(module, "a") as package:
            package.writestr("lib/net10.0/module.dll", b"fixture")
        (self.context / "settings.json").write_text("{}")
        (self.context / "ignored.txt").write_text("private")
        targets = [self.target(name, packageSources=[{"directory": "feed", "include": ["Example.Module"]}])
                   for name in ("server", "studio")]
        plans = {"server": {"packagesTo": "/app/modules", "nuplaneTo": "/app/profile",
                            "files": {"settings.json": "/app/settings.json"},
                            "extract": [{"package": "Example.Module", "path": "lib/net10.0/module.dll",
                                         "to": "/app/scan/module.dll"}],
                            "links": {"/app/cache": "/tmp/cache"}, "environment": {"HOME": "/tmp"}},
                 "studio": {"packagesTo": "/widgets", "preservePackageCase": ["Example.Module"]}}
        (self.root / "profile.json").write_text(json.dumps({"assembly": plans}))
        (self.root / "recipe.json").write_text(json.dumps(dict(schemaVersion=1, applicationProfile="profile.json",
                                                               targets=targets)))
        run = self.build("local", lock=None, command="prepare")
        self.assertEqual(run.returncode, 0, run.stderr)
        output = self.root / "local"
        self.assertTrue(Path(run.stdout.strip()).samefile(output / "prepare-receipt.json"))
        self.assertFalse((self.root / "docker-calls").exists())
        self.assertEqual({p.name for p in output.iterdir()}, {"targets", "distribution.lock.json", "prepare-receipt.json"})
        prepared = json.loads((output / "prepare-receipt.json").read_bytes())
        self.assertEqual([t["directory"] for t in prepared["targets"]], ["targets/server", "targets/studio"])
        server = output / "targets/server/app"
        self.assertEqual((server / "modules/example.module.1.0.0.nupkg").read_bytes(), module.read_bytes())
        self.assertEqual((server / "scan/module.dll").read_bytes(), b"fixture")
        self.assertEqual((server / "settings.json").read_text(), "{}")
        self.assertFalse((server / "cache").is_symlink())
        self.assertFalse(list(output.rglob("ignored.txt")))
        self.assertFalse(list(output.rglob("Dockerfile")))
        for name in ("nuplane.lock.json", "profile-desired.json"):
            metadata = json.loads((server / "profile" / name).read_bytes())
            self.assertEqual(metadata["packages"][0]["id"], "Example.Module")
            self.assertEqual(metadata["packages"][0].get("feed", metadata["packages"][0].get("sourceHint")), "baked")
        self.assertEqual([p.name for p in (output / "targets/studio/widgets").iterdir()], ["Example.Module.1.0.0.nupkg"])
        lock = output / "distribution.lock.json"
        original = lock.read_bytes()
        replay = self.build("images", "--locked", lock=lock)
        self.assertEqual(replay.returncode, 0, replay.stderr)
        built = json.loads((self.root / "images" / self.receipt).read_bytes())
        for key in ("application", "recipeSha256", "lockSha256"):
            self.assertEqual(prepared[key], built[key])
        for files, image in zip(prepared["targets"], built["targets"]):
            for key in ("name", "platform", "baseImage", "basePlatformDigest", "packages"):
                self.assertEqual(files[key], image[key])
        (self.context / "settings.json").write_text("changed")
        self.assertIn("context changed", self.build("changed", "--locked", lock=lock, command="prepare").stderr)
        self.assertEqual(lock.read_bytes(), original)
        self.assertFalse((self.root / "changed/prepare-receipt.json").exists())

    def test_prepare_refuses_imperative_targets_load_and_unsafe_destinations(self):
        target = self.target("server", assembly={"files": {"Dockerfile": "/app/file"}})
        self.write_recipe(target, self.target("other"))
        self.assertIn("declarative assembly", self.build("mixed", command="prepare").stderr)
        self.write_recipe(target)
        for args in (["--load"], ["--tag", "server=test:1"]):
            self.assertIn("Only build", self.build("invalid", *args, command="prepare").stderr)
        self.assertNotEqual(self.build("missing", "--locked", command="prepare").returncode, 0)
        self.write_recipe(target, self.target("unsafe", assembly={"files": {"Dockerfile": "/../outside"}}))
        self.assertNotEqual(self.build("bad", command="prepare").returncode, 0)
        self.assertFalse((self.root / "bad/targets").exists())
        self.assertFalse((self.root / "bad/prepare-receipt.json").exists())
        self.assertFalse((self.root / "docker-calls").exists())

    def test_prepare_rejects_overlaps_without_exposing_partial_targets(self):
        self.package("Example.Module", "1.0.0")
        self.write_recipe(self.target("one", assembly={}),
                          self.target("two", packageSources=[{"directory": "feed", "include": ["Example.Module"]}],
                                      assembly={"packagesTo": "/pkg", "files": {"Dockerfile": "/pkg/example.module.1.0.0.nupkg"}}))
        result = self.build("collision", command="prepare")
        self.assertIn("overlap", result.stderr)
        self.assertFalse((self.root / "collision/prepare-receipt.json").exists())
        self.assertFalse((self.root / "collision/targets").exists())

    def test_application_profile_and_extracted_files_are_locked(self):
        (self.context / "Dockerfile").unlink()
        (self.context / "settings.json").write_text("{}")
        (self.context / "ignored.txt").write_text("not copied")
        self.package("Example.Module", "1.0.0")
        target = self.target("api", packageSources=[{"directory": "feed", "include": ["Example.Module"]}])
        profile = {"targets": {"api": "API"}, "assembly": {"api": {
            "packagesTo": "/app/modules", "nuplaneTo": "/app",
            "files": {"settings.json": "/app/settings.json"},
            "extract": [{"package": "Example.Module", "path": "lib/net10.0/_._", "to": "/app/scan/marker"}],
            "preservePackageCase": ["Example.Module"], "environment": {"HOME": "/tmp"},
            "links": {"/app/cache": "/tmp/cache"}, "entrypoint": ["dotnet", "Host.dll"]}}}
        self.write_recipe(target)
        recipe = self.root / "recipe.json"
        recipe.write_text(json.dumps({**json.loads(recipe.read_bytes()), "applicationProfile": "application.json"}))
        path = self.root / "application.json"
        path.write_text(json.dumps(profile))
        self.env["RIVETLINE_TEST_CONTEXT"] = str(self.root / "instructions")
        first = self.build("fresh")
        self.assertEqual(first.returncode, 0, first.stderr)
        instructions = (self.root / "instructions").read_text()
        self.assertIn("/app/modules/Example.Module.1.0.0.nupkg", instructions)
        self.assertIn("/app/scan/marker", instructions)
        self.assertIn("profile-desired.json", instructions)
        self.assertNotIn("ignored.txt", instructions)
        self.assertIn('ENTRYPOINT ["dotnet","Host.dll"]', instructions)
        (self.context / "ignored.txt").write_text("irrelevant change")
        self.assertEqual(self.build("same", "--locked").returncode, 0)
        profile["assembly"]["api"]["environment"]["HOME"] = "/var/tmp"
        path.write_text(json.dumps(profile))
        self.assertIn("context changed", self.build("changed", "--locked").stderr)

    def test_nuplane_feed_name_is_configurable_and_locked(self):
        self.package("Example.Module", "1.0.0")
        self.write_recipe(self.target("api", packageSources=[{"directory": "feed"}]))
        recipe = self.root / "recipe.json"
        recipe.write_text(json.dumps({**json.loads(recipe.read_bytes()), "applicationProfile": "application.json"}))

        def plan(**assembly):
            (self.root / "application.json").write_text(
                json.dumps({"assembly": {"api": {"packagesTo": "/app/modules", **assembly}}}))

        plan(nuplaneTo="/app", nuplaneFeed="host-packages")
        run = self.build("named", command="prepare")
        self.assertEqual(run.returncode, 0, run.stderr)
        files = self.root / "named/targets/api/app"
        self.assertEqual(json.loads((files / "nuplane.lock.json").read_bytes())["packages"][0]["feed"], "host-packages")
        self.assertEqual(json.loads((files / "profile-desired.json").read_bytes())["packages"][0]["sourceHint"],
                         "host-packages")
        self.assertEqual(self.build("replay", "--locked", command="prepare").returncode, 0)
        plan(nuplaneTo="/app", nuplaneFeed="renamed")
        self.assertIn("context changed", self.build("renamed", "--locked", command="prepare").stderr)
        for index, invalid in enumerate(({"nuplaneFeed": "host-packages"}, {"nuplaneTo": "/app", "nuplaneFeed": "two\nlines"})):
            with self.subTest(invalid=invalid):
                plan(**invalid)
                self.assertIn("nuplaneFeed", self.build(f"invalid-{index}", lock=None, command="prepare").stderr)

    def test_validated_local_package_hash_is_required_and_checked(self):
        archive = self.package("Vendor.Widget", "2.0.0")
        inventory = self.root / "verified.json"
        def write(digest):
            inventory.write_text(json.dumps({"packages": [
                {"id": "Vendor.Widget", "version": "2.0.0", "sha512": digest}]}))
        self.write_recipe(self.target("web", packageSources=[dict(directory="feed", inventory="verified.json")]))
        write("00" * 64)
        self.assertIn("Archive hash changed", self.build("bad").stderr)
        write(hashlib.sha512(archive.read_bytes()).hexdigest())
        first = self.build("good")
        self.assertEqual(first.returncode, 0, first.stderr)
        archive.write_bytes(archive.read_bytes() + b"changed")
        write(hashlib.sha512(archive.read_bytes()).hexdigest())
        self.assertIn("differ from the distribution lock", self.build("changed", "--locked").stderr)

    def test_ambiguous_or_missing_curated_inputs_are_rejected(self):
        self.package("Example.Module", "1.0.0")
        for index, sources in enumerate((
            [dict(directory="feed"), dict(directory="feed")],
            [dict(directory="feed", include=["Missing"])],
            [dict(image="example.invalid/base:latest", directory="/packages", inventory="/inventory.json")],
        )):
            with self.subTest(sources=sources):
                self.write_recipe(self.target("web", packageSources=sources))
                self.assertNotEqual(self.build("invalid" + str(index)).returncode, 0)
                self.assertFalse((self.root / "docker-calls").exists())

    def test_declared_file_paths_are_bounded(self):
        for i, plan in enumerate((
            dict(files={"../recipe.json": "/app/file"}),
            dict(files={"Dockerfile": "/app/../file"}),
            dict(links={"/app/logs": "/tmp/logs\nRUN false"}),
            dict(environment={"VAR": "a\nRUN false"}),
            dict(extract=[dict(package="Missing", path="file", to="/opt/file")]),
        )):
            self.write_recipe(self.target("web", assembly=plan))
            result = self.build("bad" + str(i))
            self.assertNotEqual(result.returncode, 0)
            self.assertFalse((self.root / "docker-calls").exists())

    def test_git_revision_is_resolved_and_bound_to_the_lock(self):
        self.write_recipe(self.target("worker"))
        path = self.root / "recipe.json"
        pinned = path.read_bytes()
        self.assertNotEqual(self.build("immutable", "--revision", "b"*40).returncode, 0)
        path.write_text(json.dumps({**json.loads(pinned), "source": {**SOURCE, "revision": "git"}}))
        for args in (["init", "-q"], ["add", "recipe.json"],
                     ["-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                      "commit", "--no-gpg-sign", "-qm", "test"]):
            subprocess.run(["git", *args], cwd=self.root, check=True)
        head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=self.root, text=True).strip()
        first = self.build("fresh")
        self.assertEqual(first.returncode, 0, first.stderr)
        self.assertEqual(json.loads((self.root / "lock.json").read_bytes())["revision"], head)
        self.assertEqual(self.build("replay", "--locked", "--revision", head).returncode, 0)
        self.assertNotEqual(self.build("drift", "--locked", "--revision", "f"*40).returncode, 0)

    def test_legacy_git_whitespace_is_accepted_only_for_exact_replay(self):
        self.write_recipe(self.target("web"))
        first = self.build("fresh")
        self.assertEqual(first.returncode, 0, first.stderr)
        path, lock = self.root / "recipe.json", self.root / "lock.json"
        recipe, snapshot = json.loads(path.read_bytes()), json.loads(lock.read_bytes())
        for i, suffix in enumerate(["team/app ", "team app"]):
            recipe["source"]["repository"] = "https://example.invalid/" + suffix
            path.write_text(json.dumps(recipe))
            self.assertIn("InvalidInput", self.build("new", lock=None).stderr)
            # Reproduce the 1.1 lock for these bytes. Only the repository string changed.
            snapshot["recipeSha256"] = "sha256:" + hashlib.sha256(path.read_bytes()).hexdigest()
            before = json.dumps(snapshot).encode()
            lock.write_bytes(before)
            output = f"legacy-{i}"
            replay = self.build(output, "--locked")
            self.assertEqual(replay.returncode, 0, replay.stderr)
            self.assertEqual(json.loads((self.root / output / self.receipt).read_bytes())["source"], recipe["source"])
            self.assertEqual(lock.read_bytes(), before)

    def test_load_failure_never_commits_a_receipt(self):
        self.write_recipe(self.target("api"))
        skopeo = self.root / "bin/skopeo"
        skopeo.write_text("#!/bin/sh\nexit 14\n")
        skopeo.chmod(0o700)
        result = self.build("failed-import", "--load", "--tag", "api=localhost/demo:1")
        self.assertIn("DockerImport", result.stderr)
        self.assertFalse((self.root / "failed-import" / self.receipt).exists())

    def test_default_load_tag_uses_revision_or_content(self):
        skopeo = self.root / "bin/skopeo"
        tag = self.root / "import-args"
        self.env["IMPORT_ARGS"] = str(tag)
        skopeo.write_text('#!/bin/sh\necho "$@" > "$IMPORT_ARGS"\nexit 14\n')
        skopeo.chmod(0o700)
        for name, source in [("standalone", {}), ("checkout", {"source": SOURCE})]:
            (self.root / "recipe.json").write_text(json.dumps({
                "schemaVersion": 1, **source, "targets": [self.target("api")]}))
            self.assertEqual(self.build(name, lock=None).returncode, 0)
            receipt = json.loads((self.root / name / self.receipt).read_bytes())
            seed = SOURCE["revision"] if source else receipt["application"]["contentSha256"].split(":")[1]
            result = self.build(name + "-load", "--load", "--locked", lock=name + "/distribution.lock.json")
            self.assertIn("DockerImport", result.stderr)
            self.assertIn("docker-archive:import.tar:api:" + seed[:12], tag.read_text())
            self.assertFalse((self.root / (name + "-load") / self.receipt).exists())

    def test_tag_selection_requires_known_distinct_targets(self):
        self.write_recipe(self.target("api"), self.target("web"))
        for index, args in enumerate((["--tag", "web=example:1"], ["--load", "--tag", "other=example:1"],
                                      ["--load", "--tag", "api=example:1", "--tag", "web=example:1"])):
            self.assertNotEqual(self.build("badtag" + str(index), *args).returncode, 0)
            self.assertFalse((self.root / "docker-calls").exists())

    def test_cached_archives_require_matching_sha256(self):
        archive = self.package("Feature", "1.0.0")
        cache = self.root / "cache"
        directory = cache / "feature/1.0.0"
        directory.mkdir(parents=True)
        self.env["NUGET_PACKAGES"] = str(cache)
        pin = self.root / "dependencies.json"
        pin.write_text(json.dumps({"feature": dict(version="1.0.0", sha256=hashlib.sha256(archive.read_bytes()).hexdigest())}))
        file = archive.rename(directory / archive.name)
        self.write_recipe(self.target("api", packageSources=[dict(nuGetCache="dependencies.json")]))
        result = self.build("fresh")
        self.assertEqual(result.returncode, 0, result.stderr)
        file.write_bytes(b"changed")
        self.assertIn("Cached package hash differs", self.build("changed", "--locked").stderr)

    def test_locked_preflight_rejects_missing_or_changed_package_before_any_docker(self):
        package_id = "Elsa.ActorFoundation.BuiltIn.Hosting"
        self.package(package_id, "4.0.12-preview")
        archive = self.package(package_id, "4.0.13-preview")
        original = archive.read_bytes()
        encoded = base64.b64encode(hashlib.sha512(original).digest()).decode()
        (self.root / "inventory.json").write_text(json.dumps({"schemaVersion": "2.0", "packages": [
            {"id": package_id, "version": "4.0.13-preview", "hash": "sha512:" + encoded}
        ]}))
        self.write_recipe(self.target("studio"), self.target(
            "server", allowPrerelease=True, packageFeed="feed", packageInventory="inventory.json"))
        unavailable = self.build("no-lock", "--locked")
        self.assertNotEqual(unavailable.returncode, 0)
        self.assertIn("requires an existing distribution lock", unavailable.stderr)
        self.assertFalse((self.root / "docker-calls").exists())

        first = self.build("first")
        self.assertEqual(first.returncode, 0, first.stderr)
        lock = self.root / "lock.json"
        original_lock = lock.read_bytes()
        calls = self.root / "docker-calls"
        self.assertEqual(calls.read_text().splitlines(), ["studio", "server"])
        calls.unlink()

        archive.unlink()
        missing = self.build("missing", "--locked")
        self.assertIn("Missing package 'Elsa.ActorFoundation.BuiltIn.Hosting 4.0.13-preview'", missing.stderr)
        self.assertNotEqual(missing.returncode, 0)
        self.assertFalse((self.root / "missing" / self.receipt).exists())
        self.assertFalse(calls.exists())

        archive.write_bytes(original + b"changed")
        changed = self.build("changed", "--locked")
        self.assertIn("Archive hash changed", changed.stderr)
        self.assertNotEqual(changed.returncode, 0)
        self.assertFalse((self.root / "changed" / self.receipt).exists())
        self.assertFalse(calls.exists())
        self.assertEqual(lock.read_bytes(), original_lock)

    def test_real_nuget_floats_only_omitted_versions_and_replays_both_targets(self):
        for version in ("1.0.0", "1.1.0", "1.2.0-beta.1"):
            self.package("Local.Capability", version)
        self.write_recipe(
            self.target("stable", packageFeed="feed", packages={"Local.Capability": None}),
            self.target("pinned", packageFeed="feed", packages={"Local.Capability": "1.0.0"}),
            self.target("preview", packageFeed="feed", allowPrerelease=True, packages={"Local.Capability": None}),
        )
        result = self.build("resolved")
        self.assertEqual(result.returncode, 0, result.stderr)
        locked = (self.root / "lock.json").read_bytes()
        data = json.loads(locked)
        self.assertEqual([item["packages"][0]["version"] for item in data["targets"]], ["1.1.0", "1.0.0", "1.2.0-beta.1"])
        self.package("Local.Capability", "1.3.0")
        replay = self.build("replay", "--locked")
        self.assertEqual(replay.returncode, 0, replay.stderr)
        self.assertEqual((self.root / "lock.json").read_bytes(), locked)
        self.assertEqual((self.root / "resolved" / self.receipt).read_bytes(),
                         (self.root / "replay" / self.receipt).read_bytes())

    def test_cli_may_omit_lock_and_strict_replay_requires_an_explicit_lock(self):
        self.write_recipe(self.target("first"))
        missing = self.build("strict", "--locked", lock=None)
        self.assertNotEqual(missing.returncode, 0)
        self.assertFalse((self.root / "strict").exists())
        created = self.build("fresh", lock=None)
        self.assertEqual(created.returncode, 0, created.stderr)
        lock = self.root / "fresh/distribution.lock.json"
        original = lock.read_bytes()
        again = self.build("fresh", lock=None)
        self.assertNotEqual(again.returncode, 0)
        replay = self.build("replay", "--locked", lock=str(lock))
        self.assertEqual(replay.returncode, 0, replay.stderr)
        self.assertEqual(lock.read_bytes(), original)
        self.assertEqual((self.root / "fresh" / self.receipt).read_bytes(),
                         (self.root / "replay" / self.receipt).read_bytes())

    def test_incomplete_or_inconsistent_oci_becomes_an_integrity_failure(self):
        for target in ("wrong-size", "missing-layer", "corrupt-config"):
            with self.subTest(target=target):
                self.write_recipe(self.target(target))
                result = self.build(target, lock=None)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(f"Integrity during ArtifactVerification ({target})", result.stderr)
                self.assertFalse((self.root / target / self.receipt).exists())

    def test_transitive_constraints_and_fresh_resolution(self):
        self.package("Local.Host", "1.0.0", {"Local.Shared": "[1.0.0,2.0.0)"})
        self.package("Local.Shared", "1.0.0")
        self.package("Local.Shared", "2.0.0")
        self.package("Local.Float", "1.0.0")
        # These would override the implicit restore project if imported from the output's parent.
        (self.root / "Directory.Build.props").write_text("<Project><PropertyGroup><TargetFramework>invalid</TargetFramework></PropertyGroup></Project>")
        (self.root / "Directory.Build.targets").write_text('<Project><Target Name="Reject" BeforeTargets="Restore"><Error Text="Unexpected import"/></Target></Project>')
        self.write_recipe(self.target("server", packageFeed="feed",
                                      packages={"Local.Host": "1.0.0", "Local.Float": None}))
        first = self.build("first")
        self.assertEqual(first.returncode, 0, first.stderr)
        self.package("Local.Float", "2.0.0")
        original = (self.root / "lock.json").read_bytes()
        replay = self.build("replay", "--locked")
        fresh = self.build("fresh", lock=None)
        self.assertEqual(replay.returncode, 0, replay.stderr)
        self.assertEqual(fresh.returncode, 0, fresh.stderr)
        def versions(file):
            return {p["id"]: p["version"] for p in json.loads(file.read_bytes())["targets"][0]["packages"]}
        self.assertEqual(versions(self.root / "lock.json"), {"Local.Float": "1.0.0", "Local.Host": "1.0.0", "Local.Shared": "1.0.0"})
        self.assertEqual(versions(self.root / "fresh/distribution.lock.json")["Local.Float"], "2.0.0")
        self.assertEqual((self.root / "lock.json").read_bytes(), original)
        (self.feed / "local.float.1.0.0.nupkg").unlink()
        missing = self.build("no-fallback", "--locked")
        self.assertNotEqual(missing.returncode, 0)
        self.assertFalse((self.root / "no-fallback" / self.receipt).exists())
        self.assertEqual((self.root / "lock.json").read_bytes(), original)

    def test_conflicts_and_prerelease_only_feeds(self):
        self.package("Local.Host", "1.0.0", {"Local.Shared": "[1.0.0]"})
        self.package("Local.Shared", "1.0.0")
        self.package("Local.Shared", "2.0.0")
        self.package("Local.Preview", "1.0.0-beta.1")
        self.write_recipe(self.target("conflict", packageFeed="feed",
                                      packages={"Local.Host": "1.0.0", "Local.Shared": "2.0.0"}))
        conflict = self.build("conflict", lock=None)
        self.assertNotEqual(conflict.returncode, 0)
        self.assertIn("Resolution during PackageResolution (conflict)", conflict.stderr)
        self.write_recipe(self.target("preview", packageFeed="feed", packages={"Local.Preview": None}))
        no_stable = self.build("no-stable", lock=None)
        self.assertNotEqual(no_stable.returncode, 0)
        self.assertFalse((self.root / "docker-calls").exists())
        self.write_recipe(self.target("preview", packageFeed="feed", allowPrerelease=True, packages={"Local.Preview": None}))
        preview = self.build("preview", lock=None)
        self.assertEqual(preview.returncode, 0, preview.stderr)

    def test_local_and_git_application_identity(self):
        path = self.root / "recipe.json"
        recipe = dict(schemaVersion=1, application=dict(id="team.orders", version="2.1.0-preview.3"),
                      targets=[self.target("web"), self.target("server")])

        def run(name):
            path.write_text(json.dumps(recipe))
            result = self.build(name, lock=None)
            self.assertEqual(result.returncode, 0, result.stderr)
            return json.loads((self.root / name / self.receipt).read_text())

        local = run("local")
        self.assertNotIn("source", local)
        identity = local["application"]
        self.assertEqual(identity["id"], "team.orders")
        self.assertEqual(identity["version"], "2.1.0-preview.3")
        self.assertRegex(identity["contentSha256"], r"^sha256:[0-9a-f]{64}$")
        recipe["source"] = SOURCE
        recipe["targets"].reverse()
        linked = run("linked")
        self.assertEqual(linked["source"], SOURCE)
        self.assertEqual(linked["application"], identity)
        self.assertNotEqual(linked["recipeSha256"], local["recipeSha256"])
        stale = self.build("stale", "--locked", lock="local/distribution.lock.json")
        self.assertNotEqual(stale.returncode, 0)
        self.assertFalse((self.root / "stale" / self.receipt).exists())
        (self.context / "extra").write_text("different")
        edited = run("edited")
        self.assertNotEqual(edited["application"]["contentSha256"], identity["contentSha256"])
        del recipe["application"], recipe["source"]
        anonymous = run("anonymous")["application"]
        self.assertEqual(anonymous["id"], "server.web")
        self.assertEqual(anonymous["version"], "0.0.0+sha256." + anonymous["contentSha256"][7:19])
        self.assertEqual(anonymous["contentSha256"], edited["application"]["contentSha256"])

    def test_invalid_optional_metadata_fails_before_build(self):
        for field, value in [("source", {}), ("source", {"repository": SOURCE["repository"]}),
                             ("source", dict(SOURCE, revision="main")),
                             ("source", dict(SOURCE, repository="https://sensitive@example.invalid/team")),
                             ("source", dict(SOURCE, repository="https://example.invalid/team?sensitive=1")),
                             ("application", {"version": "1.0.0"}),
                             ("application", {"id": "test", "version": "latest"})]:
            with self.subTest(field=field, value=value):
                (self.root / "recipe.json").write_text(json.dumps(
                    {"schemaVersion": 1, field: value, "targets": [self.target("api")]}))
                result = self.build("invalid", lock=None)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("InvalidInput", result.stderr)
                self.assertNotIn("sensitive", result.stderr)
                self.assertFalse((self.root / "invalid").exists())

    def test_sdk_contract_and_completion(self):
        for scenario in ("fresh", "prepare", "git-optional", "conflicting-source", "omitted-strict", "malformed",
                         "marker-cleanup", "workspace-cleanup", "preserve-original"):
            with self.subTest(scenario=scenario), tempfile.TemporaryDirectory(dir=self.root) as directory:
                case = Path(directory)
                shutil.copytree(self.context, case / "context")
                self.write_recipe(self.target("broken" if scenario == "preserve-original" else "server"))
                if scenario == "prepare":
                    self.write_recipe(self.target("server", assembly={"files": {"Dockerfile": "/app/example"}}))
                    shutil.copy(self.root / "recipe.json", case / "recipe.json")
                elif scenario == "git-optional":
                    (case / "recipe.json").write_text(json.dumps(dict(schemaVersion=1, targets=[self.target("server")],
                                                                     application=dict(id="orders", version="1.2.3"))))
                elif scenario == "malformed":
                    (case / "recipe.json").write_text('{"sensor":"https://sensitive.invalid"')
                else:
                    shutil.copy(self.root / "recipe.json", case / "recipe.json")
                result = subprocess.run(["dotnet", str(SDK_CHECKS), scenario], cwd=case, env=self.env,
                                        capture_output=True, text=True, timeout=30)
                self.assertEqual(result.returncode, 0, result.stderr)

    def test_sdk_verifies_offline_and_cleans_up(self):
        for scenario in ("healthy", "missing", "stopped", "timeout", "cancel", "platform", "digest", "identity"):
            with self.subTest(scenario=scenario):
                commands = self.root / scenario
                env = {**self.env, "TEST_RUNTIME": scenario, "TEST_COMMANDS": str(commands),
                       "RIVETLINE_TEST_STARTED": str(self.root / (scenario + ".started"))}
                result = subprocess.run(["dotnet", str(SDK_CHECKS), "verify"], cwd=self.root, env=env,
                                        capture_output=True, text=True, timeout=30)
                self.assertEqual(result.returncode, 0, result.stderr)
                calls = [json.loads(line) for line in commands.read_text().splitlines()]
                self.assertEqual(calls[-1][:2], ["rm", "-fv"])
                runs = [args for args in calls if args[0] == "run"]
                if scenario in ("platform", "digest", "identity"):
                    self.assertFalse(runs)
                else:
                    self.assertEqual(runs, [["run", "--detach", "--name", calls[-1][-1], "--platform",
                                            "linux/arm/v7" if scenario == "healthy" else "linux/arm64",
                                            "--network", "none", "--pull", "never", "sha256:" + "2"*64]])

    def test_sdk_cancellation_during_resolution_and_assembly(self):
        dotnet = shutil.which("dotnet")
        for stage in ("resolution", "assembly"):
            with self.subTest(stage=stage), tempfile.TemporaryDirectory(dir=self.root) as directory:
                case = Path(directory)
                shutil.copytree(self.context, case / "context")
                state = case / "process-started"
                env = {**self.env, "RIVETLINE_TEST_STARTED": str(state),
                       "DOTNET_ROOT": str(Path(dotnet).resolve().parent)}
                if stage == "resolution":
                    self.package("Local.Package", "1.0.0")
                    self.write_recipe(self.target("server", packageFeed=str(self.feed), packages={"Local.Package": "1.0.0"}))
                    shim = case / "dotnet"
                    shim.write_text(f"#!{sys.executable}\n"
                                    "import os,pathlib,sys,time\n"
                                    "if sys.argv[1] == 'restore':\n"
                                    "    pathlib.Path(os.environ['RIVETLINE_TEST_STARTED']).touch()\n"
                                    "    time.sleep(120)\n"
                                    f"os.execv({dotnet!r}, [{dotnet!r}, *sys.argv[1:]])\n")
                    shim.chmod(0o700)
                    env["PATH"] = str(case) + os.pathsep + env["PATH"]
                else:
                    self.write_recipe(self.target("slow"))
                shutil.copy(self.root / "recipe.json", case / "recipe.json")
                result = subprocess.run([str(SDK_CHECKS.with_suffix("")), f"cancel-{stage}"], cwd=case,
                                        env=env, capture_output=True, text=True, timeout=30)
                self.assertEqual(result.returncode, 0, result.stderr)

    def test_target_failure_cannot_leave_success_or_expose_process_output(self):
        self.write_recipe(self.target("ok"), self.target("broken"))
        result = self.build("partial")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Assembly during Assembly (broken)", result.stderr)
        self.assertIn("exit code 12 (exit code: 31)", result.stderr)
        self.assertNotIn("sensitive.invalid", result.stderr)
        self.assertFalse((self.root / "partial" / self.receipt).exists())
        self.assertEqual((self.root / "partial" / "build-failed.txt").read_text(),
                         "Build did not complete during Assembly.\n")


if __name__ == "__main__":
    unittest.main()
