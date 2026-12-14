"""Rivetline CLI contract tests. NuGet resolution is real and Docker is isolated."""
import base64
import hashlib
import json
import os
from pathlib import Path
import stat
import subprocess
import sys
import tempfile
import unittest
import zipfile


CLI = Path(__file__).resolve().parents[1] / "src/ValenceWorks.Rivetline.Cli/bin/Release/net10.0/ValenceWorks.Rivetline.Cli.dll"
BASE = "example.invalid/foundation@sha256:" + "1" * 64
SOURCE = {"repository": "https://example.invalid/application", "revision": "2" * 40}

DOCKER = r"""
import hashlib, io, json, pathlib, sys, tarfile
p = pathlib.Path.cwd()
with open(p.parent.parent.parent / 'docker-calls', 'a', encoding='utf-8') as calls:
    calls.write(p.name + '\n')
if p.name == 'broken':
    print('authenticated provider detail https://sensitive.invalid', file=sys.stderr)
    sys.exit(12)
def blob(document):
    raw = json.dumps(document).encode()
    return 'sha256:' + hashlib.sha256(raw).hexdigest(), raw
config, raw_config = blob({'os':'linux','architecture':'arm64'})
manifest, raw_manifest = blob({'schemaVersion':2,'config':{'digest':config}})
index = {'schemaVersion':2,'manifests':[{'digest':manifest,'platform':{'os':'linux','architecture':'arm64'}}]}
output = sys.argv[sys.argv.index('--output')+1].split('dest=',1)[1]
with tarfile.open(output, 'w') as archive:
    for name, raw in [('index.json',json.dumps(index).encode()),('blobs/sha256/'+manifest[7:],raw_manifest),('blobs/sha256/'+config[7:],raw_config)]:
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

    def package(self, identity, version):
        archive = self.feed / f"{identity.lower()}.{version}.nupkg"
        with zipfile.ZipFile(archive, "w") as package:
            package.writestr(f"{identity}.nuspec", f'''<package><metadata><id>{identity}</id><version>{version}</version>
<authors>Rivetline Tests</authors><description>Local test fixture</description></metadata></package>''')
            package.writestr("lib/net10.0/_._", "")
        return archive

    def target(self, name, **settings):
        return {"name": name, "platform": "linux/arm64", "baseImage": BASE,
                "context": "context", **settings}

    def write_recipe(self, *targets):
        (self.root / "recipe.json").write_text(json.dumps({"schemaVersion": 1, "source": SOURCE, "targets": targets}))

    def build(self, output, *flags):
        return subprocess.run(
            ["dotnet", str(CLI), "build", "--recipe", "recipe.json", "--lock", "lock.json", "--output", output, *flags],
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

    def test_target_failure_cannot_leave_success_or_expose_process_output(self):
        self.write_recipe(self.target("ok"), self.target("broken"))
        result = self.build("partial")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("OCI assembly for 'broken' failed", result.stderr)
        self.assertNotIn("sensitive.invalid", result.stderr)
        self.assertFalse((self.root / "partial" / self.receipt).exists())
        self.assertEqual((self.root / "partial" / "build-failed.txt").read_text(),
                         "Build did not complete during assembling broken.\n")


if __name__ == "__main__":
    unittest.main()
