"""Run against a disposable local Studio with the Core profile and starter catalog."""
import argparse
import io
import json
import uuid
import zipfile

from test_studio import api, expect_error, package_fixture


def verify(origin):
    endpoint = "/capabilities/from-features"
    preview = endpoint + "/preview"
    prefix = "feature-" + uuid.uuid4().hex[:8]
    version = "1.0.0"

    def state():
        return [api(origin, path) for path in ("/contributions", "/capabilities", "/editions")]

    before = state()
    selected = ["example.scheduling/timer-activity", "elsa-starter.task-inbox@1.0.0"]
    draft = dict(id=prefix + ".channels", title="Channels", feature="WorkflowsActivationChannels",
                 settings={"AllowAdHocChannels": True})
    request = dict(id=prefix, version=version, title="Scheduled channels", existing=selected, drafts=[draft])
    result = api(origin, preview, request)
    target = next(t for t in result["plan"]["targets"] if t["id"] == "server")
    assert {"KernelActivitiesScheduling", "WorkflowsRuntimeKernelUserTasksApi", "WorkflowsActivationChannels"} <= set(target["enabled"])
    assert {"AllowAdHocChannels", "ActorUserTaskWaits"} <= {s["name"] for s in target["settings"] if s["value"]}
    assert any(a["destination"].endswith("Elsa.Activities.Scheduling.dll") for a in target["assets"])
    assert "elsa-starter.task-waits" in [d["id"] for d in result["definition"]["definitions"]]
    expect_error(origin, preview, dict(request, existing=[], drafts=[]), "Choose up to")
    expect_error(origin, preview, dict(request, drafts=[dict(draft, includeAssembly=True)]), "assembly")
    expect_error(origin, endpoint, request, "Review it again")
    expect_error(origin, endpoint, dict(request, title="Edited", digest=result["digest"]), "Review it again")
    expect_error(origin, preview, dict(request, drafts=[dict(draft, feature="MissingFeature")]), "unavailable")
    expect_error(origin, preview, dict(request, drafts=[dict(draft, settings={"Unknown": True})]), "Boolean")
    expect_error(origin, preview, dict(request, drafts=[draft, draft]), "distinct")
    expect_error(origin, preview, dict(request, drafts=[draft, dict(id="elsa-starter.channels", feature="StandaloneTriggersApi",
                                                                  title="Conflicting trigger")]), "already exists")
    assert state() == before
    saved = api(origin, endpoint, dict(request, digest=result["digest"]))
    assert saved == result
    after = state()
    assert len(after[0]) == len(before[0]) + 1 and len(after[1]) == len(before[1]) + 1 and before[2] == after[2]
    assert saved["definition"] in after[1]
    review = api(origin, "/composition-reviews", dict(preset="elsa-core", includeReference=False,
                                                      capabilities=[saved["definition"]]))
    assert review["plan"]["targets"] == saved["plan"]["targets"]
    print("Combined preview, dependencies, settings, assets, stale review rejection and atomic save passed.")

    # Use two real NuGet archives with separate feature manifests and one shared review.
    source = api(origin, "/package-sources", dict(name=prefix))
    packages, drafts = [], []
    for suffix in ["Orders", "Reminders"]:
        package_id = "Acme." + suffix + "." + prefix
        data = io.BytesIO(package_fixture(package_id))
        manifest = dict(schemaVersion="1.0", package=dict(id=package_id, version=version),
                        features=[dict(id=package_id + ".Feature", displayName=suffix, categories=["Tasks"],
                                       compatibility=dict(runtimeKinds=["elsa.server"]),
                                       extensions=dict(cshellsFeatureName="Feature" + suffix)),
                                  dict(id=package_id + ".Designer", displayName=suffix + " designer",
                                       category="Authoring", compatibility=dict(runtimeKinds=["elsa.studio"]),
                                       extensions=dict(cshellsFeatureName="SharedDesigner"))])
        with zipfile.ZipFile(data, "a") as archive:
            archive.writestr("elsa-package.json", json.dumps(manifest))
        packages.append(api(origin, "/package-sources/" + source["id"] + "/packages", data.getvalue()))
        inspection = dict(sourceId=source["id"], package=packages[-1])
        filtered = api(origin, "/discovery/inspect", inspection)
        assert [f["displayName"] for f in filtered["features"]] == [suffix]
        catalog = api(origin, "/discovery/inspect", dict(inspection, allRuntimes=True))
        assert catalog["package"] == filtered["package"]
        assert [(f["categories"], f["runtimeKinds"]) for f in catalog["features"]] == [
            (["Tasks"], ["elsa.server"]), (["Authoring"], ["elsa.studio"])]
        drafts.append(dict(feature="Feature" + suffix, title=suffix, id=prefix + "." + suffix.lower()))
    graph = api(origin, "/dependency-reviews", dict(sourceId=source["id"], platform="linux/arm64", packages=packages))
    inventory = api(origin, "/discovery?reviewId=" + graph["id"])
    assert not any(f["id"] == "SharedDesigner" for f in inventory["features"])
    external = dict(id=prefix + ".external", title="Send order reminders", version=version,
                    drafts=drafts, existing=[], reviewId=graph["id"], graphSha256=inventory["graphSha256"])
    expect_error(origin, preview, dict(external, graphSha256="changed"), "graph changed")
    result = api(origin, preview, external)
    for declaration in result["definition"]["definitions"]:
        assert declaration["mapping"]["reviewId"] == graph["id"]
    saved = api(origin, endpoint, dict(external, digest=result["digest"]))
    review = api(origin, "/composition-reviews", dict(preset="elsa-core", includeReference=False,
                                                      capabilities=[saved["definition"]]))
    target = next(t for t in review["plan"]["targets"] if t["id"] == "server")
    assert {"FeatureOrders", "FeatureReminders"} <= set(target["enabled"])
    assert {p["id"] for p in packages} <= {p["id"] for p in target["packages"]}
    print("Reviewed multi-package capability and recipe planning passed. Browser fixture source:", prefix)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("origin")
    verify(**vars(parser.parse_args()))
