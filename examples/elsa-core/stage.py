"""Stage the private planner and verified inputs outside the public Studio build context."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

REVISION = "4a983cc25de987364993d1dc23cd019b575ccc88"
ROOT = Path(__file__).resolve().parents[2]


def stage(acs, evidence, output):
    if output.exists() and (not output.is_dir() or any(output.iterdir())):
        raise SystemExit("Use a new staging directory. Existing reviewed inputs are never overwritten.")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as scratch:
        temp = Path(scratch)
        data = temp / "pilot"
        data.mkdir()
        shutil.copyfile(Path(__file__).with_name("application.json"), data / "application.json")
        # Build the exact reviewed sources, ignoring any local edits in the ACS working copy.
        subprocess.run(["git", "-C", acs, "archive", "-o", temp / "acs.zip", "--format=zip", REVISION,
                        "src/Keelchart", "src/Keelchart.Cli", "conformance/core-scheduling"], check=True)
        shutil.unpack_archive(temp / "acs.zip", temp)
        subprocess.run(["dotnet", "publish", temp / "src/Keelchart.Cli", "-c", "Release", "-o", data / "cli",
                        "-p:UseAppHost=false"], check=True)
        fixture = temp / "conformance/core-scheduling"
        for name in ("catalog", "mappings", "preset", "inventory", "core", "scheduling"):
            shutil.copyfile(fixture / (name + ".json"), data / (name + ".json"))
        expected = json.loads((fixture / "results/arm64/builds.json").read_bytes())
        stock = evidence / "bundles/stock"
        for variant in ("stock", "scheduled"):
            bundle = evidence / "bundles" / variant
            for key, file in (("recipe", "recipe.json"), ("lock", "distribution.lock.json")):
                if "sha256:" + hashlib.sha256((bundle / file).read_bytes()).hexdigest() != expected[variant][key]:
                    raise SystemExit("Unexpected " + variant + " " + key)
        for name in ("server", "studio", "bases", "archives"):
            shutil.copytree(stock / name, data / name)
        shutil.copyfile(stock / "recipe.json", data / "recipe.json")
        # Only the single add-on archive comes from the scheduled bundle.
        inventory = json.loads((data / "inventory.json").read_bytes())
        server, = (host for host in inventory["hosts"] if host["id"].endswith("-server"))
        addon, = server["available"]
        filename = (addon["id"] + "." + addon["version"] + ".nupkg").lower()
        relative = Path("archives/server/app/profile-packages") / filename
        shutil.copyfile(evidence / "bundles/scheduled" / relative, data / relative)
        (data / "revision").write_text(REVISION)
        data.rename(output)
    print("Keelchart pilot ready at", output)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("acs", type=Path)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--output", type=Path, default=ROOT / ".artifacts/keelchart")
    stage(**vars(parser.parse_args()))
