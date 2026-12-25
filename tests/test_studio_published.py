"""Customize a published Elsa Essentials image on an isolated Studio worker."""
import argparse
import io
import json
from pathlib import Path
import time
import uuid
import zipfile

from test_studio import api, request, wait_for_build, wait_for_studio

# The Production settings of the image also name the first one.
REMOVED = ["IdentityProviderConfigurationEntityFrameworkCore", "WorkflowsRuntimeRetainedAttention"]


def verify(origin, output):
    assert wait_for_studio(origin)["application"]["preset"] == "elsa-essentials"
    platform, = {t["platform"] for t in api(origin, "/composition-inspection")["baseline"]["targets"]}
    stock = dict(preset="elsa-essentials", includeReference=False, features={})
    assert api(origin, "/composition-reviews", stock)["addedFeatures"] == []

    custom = dict(stock, includeReference=True, features=dict.fromkeys(REMOVED, False))
    review = api(origin, "/composition-reviews", custom)
    assert review["addedFeatures"] == ["SecretsAttention"]
    assert set(review["removedFeatures"]) == set(REMOVED)
    print("The baseline and the customized selection passed review.", flush=True)

    saved = api(origin, "/editions", dict(name="Essentials " + uuid.uuid4().hex[:8], platform=platform,
                                          composition=dict(custom, approval=review["digest"])))
    job = wait_for_build(origin, api(origin, f"/editions/{saved['id']}/builds?approval={review['digest']}", {}))
    if output:
        with request(origin, f"/api/builds/{job['id']}/downloads/oci-server") as response, output.open("xb") as file:
            for chunk in iter(lambda: response.read(1024 * 1024), b""):
                file.write(chunk)
    with request(origin, f"/api/builds/{job['id']}/downloads/bundle") as response:
        with zipfile.ZipFile(io.BytesIO(response.read())) as bundle:
            for name in bundle.namelist():
                if "server/shells." in name and not name.endswith("/shells.json"):
                    features = json.loads(bundle.read(name))["CShells"]["Shells"]["default"]["Features"]
                    assert not features.keys() & set(REMOVED), name + " switches a removed feature on again"
    path = f"/builds/{job['id']}"
    api(origin, path + "/validate-runtime", {})
    deadline = time.monotonic() + 100
    while (check := api(origin, path)["runtimeValidation"])["status"] in ("Queued", "Running"):
        assert time.monotonic() < deadline, check
        time.sleep(1)
    assert check["status"] == "Passed", check
    print("The customized image passed its build and startup check.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("origin")
    parser.add_argument("--output", type=Path, help="Save the image as an OCI archive")
    verify(**vars(parser.parse_args()))
