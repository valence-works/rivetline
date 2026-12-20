"""Opt-in contract check for the paired Elsa Core + User Tasks application bundle.

Run with a mounted or imported application. The test only previews plans and
submits one stale digest that the worker must reject. No builds are started.
"""

import sys
from test_studio import api


def verify(origin):
    def reject(path, message, body=None):
        try:
            api(origin, path, body)
        except RuntimeError as error:
            assert "HTTP 400" in str(error) and message in str(error), error
        else:
            raise AssertionError(f"Expected {message} for {path}")

    def draft(target, feature, identifier, assembly=False):
        return dict(target=target, feature=feature, id=identifier, title=identifier, includeAssembly=assembly)

    runtime = draft("server", "UserTasksRuntime", "check-runtime", True)
    tasks_api = draft("server", "WorkflowsRuntimeKernelUserTasksApi", "check-api")
    inbox = draft("studio", "UserTasksStudio", "check-inbox")
    route = "/capabilities/from-features"
    preview = route + "/preview"
    selection = dict(id="check-paired", version="1.0.0", title="Check paired tasks", existing=[],
                     drafts=[runtime, tasks_api, inbox])
    hosts = {key: api(origin, "/discovery?target=" + key)["host"] for key in ("server", "studio")}
    assert hosts["server"] != hosts["studio"]
    reject("/discovery?target=other", "does not allow mappings")
    reject("/discovery?target=studio&reviewId=00000000-0000-0000-0000-000000000001", "pinned")
    reject(preview, "distinct", dict(selection, drafts=[runtime, runtime]))
    reject(preview, "unavailable on this host", dict(selection, drafts=[dict(inbox, target="server")]))
    reject(preview, "additional assembly", dict(selection, drafts=[dict(inbox, includeAssembly=True)]))
    result = api(origin, preview, selection)
    bindings = {d["id"]: d["mapping"] for d in result["definition"]["definitions"]}
    for item in selection["drafts"]:
        assert bindings[item["id"]]["host"] == hosts[item["target"]]
    assert bindings["check-inbox"]["packages"] == ["Elsa.Studio.UserTasks"]
    assert bindings["check-runtime"]["assemblyPackages"] == ["Elsa.UserTasks"]
    assert bindings["check-api"]["packages"] == []
    reject(route, "changed", dict(selection, digest=result["digest"], drafts=[runtime, tasks_api]))

    baseline = api(origin, "/composition-reviews", dict(preset="elsa-core", includeReference=False, features={}))
    stock = {t["id"]: t for t in baseline["plan"]["targets"]}
    legacy = dict(runtime)
    del legacy["target"]
    for drafts, unchanged in [([legacy, tasks_api], "studio"), ([inbox], "server")]:
        plan = api(origin, preview, dict(selection, drafts=drafts))["plan"]
        assert next(t for t in plan["targets"] if t["id"] == unchanged) == stock[unchanged]

    preset = next(p for p in api(origin, "/presets") if p["key"] == "elsa-core-user-tasks@1.0.0")
    selected = preset["composition"]
    assert [c["id"] for c in selected["capabilities"]] == ["user-tasks"]
    review = api(origin, "/composition-reviews", selected)
    disabled = api(origin, "/composition-reviews", dict(selected, capabilities=[]))
    assert disabled["contexts"] == baseline["contexts"]
    assert all(review["contexts"][key] != baseline["contexts"][key] for key in hosts)
    changes = review["changes"]
    assert changes["server"]["addedPackages"] == ["Elsa.UserTasks"]
    assert set(changes["server"]["addedFeatures"]) == {runtime["feature"], tasks_api["feature"]}
    assert changes["server"]["addedDependencies"] == ["WorkflowsRuntimeUserTaskArchiveEntityFrameworkCore"]
    assert changes["studio"]["addedPackages"] == ["Elsa.Studio.UserTasks"]
    assert changes["studio"]["addedFeatures"] == [inbox["feature"]]
    assert not changes["studio"]["addedDependencies"]
    assert review["plan"]["targets"] == result["plan"]["targets"]
    print("Paired host discovery, mapping, dependency closure, stale selection and toggle passed.")


if __name__ == "__main__":
    verify(sys.argv[1].rstrip("/"))
