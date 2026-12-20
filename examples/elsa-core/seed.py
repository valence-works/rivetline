"""Generate a catalog-only backup through a disposable local Rivetline Studio worker."""
import argparse
import io
import json
from pathlib import Path
import urllib.parse
import urllib.request
import zipfile

VERSION = "1.0.0"
PREFIX = "elsa-starter."
HOST = "pilot.elsa/core-server"
RUNTIME = "WorkflowsRuntimeKernelOptionalHttpHosting"


def declaration(key, title, description, features=(), setting=None, requires=()):
    return dict(id=PREFIX + key, version=VERSION, title=title, description=description,
                requires=[PREFIX + k + "@" + VERSION for k in requires],
                mapping=dict(host=HOST, features=features, packages=[], assemblyPackages=[],
                             settings=[dict(feature=setting[0], name=setting[1], value=True)] if setting else []))


CONTRIBUTIONS = [
    declaration("task-waits", "Wait for a user task", "Allow a workflow to pause for a human response on the Core server.",
                setting=(RUNTIME, "ActorUserTaskWaits")),
    declaration("task-inbox", "Task inbox and forms API", "Expose task actions and reusable form drafts through the server API. The Studio inbox UI is separate.",
                ["WorkflowsRuntimeKernelUserTasksApi"], requires=["task-waits"]),
    declaration("triggers-api", "Manage standalone triggers", "Manage independent workflow entry points through the server API.",
                ["StandaloneTriggersApi"]),
    declaration("event-starts", "Author event triggers", "Describe broadcast events as independent workflow entry points. Event delivery still requires a source.",
                ["StandaloneEventTriggerAuthoring"], requires=["triggers-api"]),
    declaration("templates", "Store workflow templates", "Enable the workflow template store in the design database.",
                setting=("WorkflowsDesignEntityFrameworkCore", "WorkflowTemplatesEnabled")),
    declaration("member-reads", "Read a result member", "Allow a binding to read one member of an activity result. All runtimes sharing the store must support member reads.",
                setting=("WorkflowDesignValidations", "MemberReads")),
    declaration("cache", "Cache workflow executables", "Enable the runtime artifact store's workflow executable cache.",
                setting=("WorkflowsRuntimeArtifactsEntityFrameworkCorePersistence", "CacheWorkflowExecutables")),
    declaration("channels", "Declare activation channels", "Enable shell-wide activation channel configuration. Channel names are configured separately.",
                ["WorkflowsActivationChannels"]),
    declaration("identity-store", "Persist identity provider settings", "Use EF Core to store identity provider configuration. Provider registration and secrets belong to deployment.",
                ["IdentityProviderConfigurationEntityFrameworkCore"]),
]

CAPABILITIES = [
    ("user-tasks", "User tasks on the server", ["task-inbox"]),
    ("events", "Author event-based starts", ["event-starts"]),
    ("templates", "Reuse workflow templates", ["templates"]),
    ("member-reads", "Bind to a result member", ["member-reads"]),
    ("cache", "Cache published workflows", ["cache"]),
    ("channels", "Configure activation channels", ["channels"]),
    ("identity", "Store identity provider configuration", ["identity-store"]),
    ("timer", "Use Timer and Cron activities", ["example.scheduling/timer-activity"]),
    ("recurring", "Start workflows at recurring intervals", ["example.scheduling/recurring-starts"]),
]

PRESETS = [
    ("tasks", "User task services", "Add workflow waits, the inbox API and form storage to Core. The Studio image is unchanged.",
     ["user-tasks"], False),
    ("authoring", "Workflow authoring tools", "Add template storage and standalone event trigger authoring to Core.",
     ["templates", "events"], False),
    ("scheduled-tasks", "Scheduled approvals", "Combine Core, the built-in Scheduling capability and server-side user tasks. Supply your own approval workflow.",
     ["user-tasks"], True),
]


def generate(origin, output):
    url = urllib.parse.urlsplit(origin)
    if url.scheme != "http" or url.hostname != "127.0.0.1" or not url.port or url.path or url.query or url.fragment:
        raise ValueError("Supply the origin of a disposable local Studio, e.g. http://127.0.0.1:5187")

    def api(route, body=None):
        req = urllib.request.Request(origin + "/api/" + route, None if body is None else json.dumps(body).encode(),
                                     headers={"X-Rivetline-Studio": "1", "Content-Type": "application/json"})
        with urllib.request.urlopen(req, timeout=90) as response:
            return response.read() if route == "workspace-backup" else json.load(response)

    def verify_backup(payload, empty=False):
        with zipfile.ZipFile(io.BytesIO(payload)) as archive:
            if archive.namelist() != ["workspace.json"]:
                raise ValueError("Expected a workspace without package files.")
            state = json.loads(archive.read("workspace.json"))
            allowed = {"schemaVersion", "stockImage", "sample", "stockBaseArchived", "sampleSourceArchived"}
            if not empty:
                allowed.update(["presets", "contributions", "capabilities"])
            if any(value for k, value in state.items() if k not in allowed) or state.get("stockBaseArchived") or state.get("sampleSourceArchived"):
                raise ValueError("Use a fresh, empty workspace with the Elsa Core profile.")
            for key, items in [("presets", PRESETS), ("contributions", CONTRIBUTIONS), ("capabilities", CAPABILITIES)]:
                entries = state.get(key) or []
                if not empty and (len(entries) != len(items) or any(not item["id"].startswith(PREFIX) for item in entries)):
                    raise ValueError(f"Unexpected {key} in backup.")

    if output.exists():
        raise FileExistsError(output)
    verify_backup(api("workspace-backup"), empty=True)
    profile = api("settings")["application"]
    if not profile or profile["preset"] != "elsa-core" or api("discovery")["host"] != HOST:
        raise ValueError("This example requires the mounted Elsa Core application profile.")
    for item in CONTRIBUTIONS:
        api("contributions", item)
    capabilities = {}
    for key, title, members in CAPABILITIES:
        ids = [m if "/" in m else PREFIX + m + "@" + VERSION for m in members]
        cap = api("capabilities", dict(id=PREFIX + key, title=title, version=VERSION, contributions=ids))
        capabilities[key] = cap["definition"]
    for key, name, description, selections, scheduling in PRESETS:
        intent = dict(preset=profile["preset"], includeReference=scheduling, features={},
                      capabilities=[capabilities[k] for k in selections])
        api("presets", dict(id=PREFIX + key, version=VERSION, name=name, description=description, composition=intent))
    backup = api("workspace-backup")
    verify_backup(backup)
    with output.open("xb") as file:
        file.write(backup)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("origin", help="Empty local Studio origin, without a trailing slash")
    parser.add_argument("output", type=Path)
    generate(**vars(parser.parse_args()))
