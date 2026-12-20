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

    def build(self, output, *flags, lock="lock.json"):
        return subprocess.run(
            ["dotnet", str(CLI), "build", "--recipe", "recipe.json", "--output", output,
             *(["--lock", lock] if lock is not None else []), *flags],
            cwd=self.root, env=self.env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, check=False,
            timeout=90)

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
        for scenario in ("fresh", "git-optional", "conflicting-source", "omitted-strict", "malformed",
                         "marker-cleanup", "workspace-cleanup", "preserve-original"):
            with self.subTest(scenario=scenario), tempfile.TemporaryDirectory(dir=self.root) as directory:
                case = Path(directory)
                shutil.copytree(self.context, case / "context")
                self.write_recipe(self.target("broken" if scenario == "preserve-original" else "server"))
                if scenario == "git-optional":
                    (case / "recipe.json").write_text(json.dumps(dict(schemaVersion=1, targets=[self.target("server")],
                                                                     application=dict(id="orders", version="1.2.3"))))
                elif scenario == "malformed":
                    (case / "recipe.json").write_text('{"sensor":"https://sensitive.invalid"')
                else:
                    shutil.copy(self.root / "recipe.json", case / "recipe.json")
                result = subprocess.run(["dotnet", str(SDK_CHECKS), scenario], cwd=case, env=self.env,
                                        capture_output=True, text=True, timeout=30)
                self.assertEqual(result.returncode, 0, result.stderr)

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
