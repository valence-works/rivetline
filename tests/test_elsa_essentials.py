"""Run the images that test_studio_integrations.py --output saved, on PostgreSQL with the settings from docs/studio.md."""
import argparse
import json
from pathlib import Path
import secrets
import subprocess
import tarfile
import time
import urllib.error
import urllib.request
import uuid

POSTGRES = "postgres@sha256:f9cf3e1f0066f0eb0c48707d864f0ac5941e9ff454a072077d97a4d278d07d73"
RUN = "rivetline-elsa-" + uuid.uuid4().hex[:8]
DATABASE, SERVER = RUN + "-postgres", RUN + "-server"
FEATURES = "CShells__Shells__default__Features__"
BINDING = "CShells__Shells__default__Configuration__Elsa__Persistence__Bindings__DecisionsEntityFrameworkCore"
EVALUATION = dict(alias="Elsa.Decisions.Core.DecisionEvaluation", collectionKind="Single")
APPROVAL = """<definitions xmlns="https://www.omg.org/spec/DMN/20191111/MODEL/" id="defs" name="approval" namespace="urn:approval">
<inputData id="data" name="value"><variable id="variable" name="value" typeRef="number"/></inputData>
<decision id="decision" name="Decision">
<informationRequirement id="requirement"><requiredInput href="#data"/></informationRequirement>
<decisionTable id="table" hitPolicy="UNIQUE">
<input id="input" label="value"><inputExpression id="expression" typeRef="number"><text>value</text></inputExpression></input>
<output id="output" name="result" typeRef="string"/>
<rule id="small"><inputEntry id="in0"><text>&lt;= 1000</text></inputEntry><outputEntry id="out0"><text>"Automatic"</text></outputEntry></rule>
<rule id="large"><inputEntry id="in1"><text>&gt; 1000</text></inputEntry><outputEntry id="out1"><text>"Manager"</text></outputEntry></rule>
</decisionTable></decision></definitions>"""


def docker(*args):
    result = subprocess.run(["docker", *args], capture_output=True, text=True)
    if result.returncode:
        raise RuntimeError(f"docker {args[0]}: {result.stderr.strip()}")
    return result.stdout.strip()


def remove(*containers):
    subprocess.run(["docker", "rm", "-f", "-v", *containers], capture_output=True)


def wait(message, check, seconds):
    deadline = time.monotonic() + seconds
    while not (result := check()):
        if time.monotonic() > deadline:
            raise AssertionError(message)
        time.sleep(0.5)
    return result


def sql(database, query):
    return docker("exec", DATABASE, "psql", "-XAtU", "postgres", "-d", database, "-c", query)


def load(folder):
    """Load the archive under a local tag after checking that the requirements file names its image."""
    requirements = json.loads((folder / "application-requirements.json").read_bytes())
    target, = requirements["targets"]
    archive = folder / "server.oci.tar"
    with tarfile.open(archive) as content:
        manifest, = json.load(content.extractfile("index.json"))["manifests"]
    assert manifest["digest"] == target["imageDigest"], "The requirements file names another image."
    tag = f"{RUN}:{folder.name}"
    subprocess.run(["skopeo", "copy", "--quiet", f"oci-archive:{archive}", "docker-daemon:" + tag], check=True)
    return tag, target["platform"], {item["consumer"]: item["connection"] for item in requirements["requirements"]}


class Server:
    def __init__(self, image, platform, settings):
        remove(SERVER)
        options = [part for name, value in settings.items() for part in ("-e", f"{name}={value}")]
        docker("run", "-d", "--name", SERVER, "--platform", platform, "--network", RUN, "-p", "127.0.0.1::8080", *options, image)
        self.origin = "http://" + docker("port", SERVER, "8080/tcp").splitlines()[0]
        self.cookies = {}

    def health(self):
        try:
            with urllib.request.urlopen(self.origin + "/health/ready", timeout=5) as response:
                return response.status
        except urllib.error.HTTPError as error:
            return error.code
        except OSError:
            return None

    def sign_in(self, password):
        wait("Elsa did not become ready.", lambda: self.health() == 200, 180)
        result = self.api("/_elsa/identity/login", dict(username="admin", password=password))
        assert result["status"] == "authenticated", result["status"]
        return self

    def api(self, path, body=None, missing=False):
        request = urllib.request.Request(self.origin + path, None if body is None else json.dumps(body).encode(), {
            "Content-Type": "application/json", "Cookie": "; ".join(f"{k}={v}" for k, v in self.cookies.items())})
        try:
            with urllib.request.urlopen(request, timeout=60) as response:
                for cookie in response.headers.get_all("Set-Cookie", []):
                    name, _, value = cookie.split(";")[0].partition("=")
                    self.cookies[name] = value
                return json.loads(response.read() or "null")
        except urllib.error.HTTPError as error:
            if missing and error.code == 404:
                return None
            raise AssertionError(f"{path}: HTTP {error.code} {error.read().decode()[:500]}") from error

    def activity(self, name):
        found = [item["definition"] for item in self.api("/design/activities/definitions?search=" + name)["items"]]
        versions = [item["headVersionId"] for item in found if item["activityTypeKey"] == name]
        assert versions, f"Elsa has no activity {name}."
        return versions[0]

    def run(self, name, activity, outputs=()):
        workflow = self.api("/design/workflows/definitions/submit", dict(name=name, state=dict(
            variables=[], inputs=[], outputs=list(outputs), rootActivity=activity)))
        published = self.api(f"/publishing/workflows/{workflow['version']['id']}/publish", {})
        execution = self.api(f"/runtime/workflows/executables/{published['artifactId']}/execute",
                             dict(sourceReferenceId=published["sourceReferenceId"]))["workflowExecutionId"]
        wait(name + " did not complete.", lambda: self.completed(execution), 60)
        return execution

    def completed(self, execution):
        details = self.api("/runtime/workflows/instances/" + execution, missing=True)
        if not details or details["instance"]["status"] not in ("Completed", "Finished"):
            return None
        assert not details["instance"].get("incidentCount"), "The workflow has an incident."
        return details


def literal(key, value):
    return dict(referenceKey=key, value=dict(expressionType="Literal", value=value))


def exercise(server):
    """Run a plain workflow and one that asks a published decision table."""
    marker = "marker-" + uuid.uuid4().hex
    write = server.run("Write Line", dict(nodeId="write", activityVersionId=server.activity("Elsa.WriteLine"),
                                          inputs=[literal("text", marker)], outputs=[]))
    assert marker in docker("logs", SERVER), "Write Line did not write."

    asset = server.api("/decisions", dict(operationId=str(uuid.uuid4()), name="Purchase approval", xml=APPROVAL, isSensitive=False))
    decision = server.api(f"/decisions/{asset['id']}/publish", dict(operationId=str(uuid.uuid4()), expectedRevision=asset["revision"]))
    evaluate = server.activity("Elsa.EvaluateDecision")
    contract = server.api("/design/activities/versions/" + evaluate)
    contract = contract.get("state", contract)
    contract = contract.get("contract", contract)
    keys = {item["name"].lower(): item["referenceKey"] for item in contract["inputs"]}
    result = dict(nodeId="record", activityVersionId="elsa.intrinsic.set-output@1", outputs=[],
                  intrinsic=dict(kind="setOutput", valueType=EVALUATION),
                  inputs=[literal("name", "approval"), dict(referenceKey="value", value=dict(
                      expressionType="ActivityResult", value=dict(producerNodeId="evaluate", projectionKey="$result",
                                                                  producerScopeId="root", isOptional=False)))])
    approval = server.run("Purchase approval", dict(
        nodeId="root", activityVersionId=server.activity("Elsa.Sequence"), inputs=[], outputs=[],
        structure=dict(kind="elsa.sequence.structure", schemaVersion="1.0.0", payload=dict(variables=[], activities=[
            dict(nodeId="evaluate", activityVersionId=evaluate, outputs=[], inputs=[
                literal(keys["decision"], f"{asset['id']}@{decision['id']}"),
                literal(keys["inputs"], dict(value=dict(kind="number", value="500")))]), result]))),
        [dict(referenceKey="approval", name="approval", type=EVALUATION, displayName="Approval", isNullable=False)])
    return write, approval, f"/decisions/{asset['id']}/versions/{decision['id']}", decision["contentHash"]


def verify(server, records):
    write, approval, decision, content = records
    assert server.completed(write), "The Write Line run is gone."
    output = server.completed(approval)["outputs"]["approval"]["value"]
    assert output["result"]["value"] == "Automatic" and output["contentHash"] == content, output
    assert server.api(decision)["contentHash"] == content, "The published decision is gone."


def layout(folder, connection):
    image, platform, consumers = load(folder)
    names = sorted(set(consumers.values()))
    databases = {name: f"{folder.name}_{name}" for name in names}
    identity, password = folder.name + "_elsa", "Aa1!" + secrets.token_hex(16)
    for database in [identity, *databases.values()]:
        sql("postgres", "create database " + database)
    workflows, decisions = consumers["example/workflows"], consumers["example/decisions"]
    settings = {
        "ASPNETCORE_ENVIRONMENT": "Development",
        "Elsa__Persistence__EntityFramework__Migrate__Policy": "AutoMigrate",
        "ConnectionStrings__Elsa": connection + identity,
        "Elsa__Persistence__DefaultResource": workflows,
        FEATURES + "FoundationIdentityAspNetCoreIdentityEntityFrameworkCore__SeedAdminPassword": password,
    }
    for name, database in databases.items():
        settings[f"Elsa__Persistence__Resources__{name}__Provider"] = "PostgreSql"
        settings[f"Elsa__Persistence__Resources__{name}__ConnectionName"] = "Resource_" + name
        settings["ConnectionStrings__Resource_" + name] = connection + database

    server = Server(image, platform, {**settings, BINDING: "unknown"})
    wait("Elsa accepted an unknown resource.", lambda: "resource-not-found" in docker("logs", SERVER), 120)
    assert server.health() != 200, "Elsa is ready with an unknown resource."
    for database in databases.values():
        assert sql(database, "select count(*) from pg_tables where schemaname = 'public'") == "0", "Elsa created tables."

    if decisions != workflows:
        settings[BINDING] = decisions
    server = Server(image, platform, settings).sign_in(password)
    records = exercise(server)
    verify(server, records)
    for table, connection_name in [("elsa_workflow_definition_versions", workflows), ("elsa_decisions", decisions)]:
        for name, database in databases.items():
            present = sql(database, f"select to_regclass('public.{table}') is not null") == "t"
            assert present == (name == connection_name), f"{table} is in the wrong database."
    # The other stores use ConnectionStrings__Elsa. Without a provider they would silently fall back to SQLite.
    for table in ["elsa_secrets", "elsa_studio_preferences", "identity_users", "identity_provider_configurations"]:
        assert sql(identity, f"select to_regclass('public.{table}') is not null") == "t", f"{table} is not in PostgreSQL."
    assert sql(identity, "select count(*) > 0 from identity_users") == "t", "The administrator is not in PostgreSQL."
    # A new container has no local data, so everything it returns comes from PostgreSQL.
    verify(Server(image, platform, settings).sign_in(password), records)
    print(f"The {folder.name} layout passed on {platform} with {len(databases)} database(s).", flush=True)


def main(images):
    password = secrets.token_hex(16)
    docker("network", "create", RUN)
    try:
        docker("run", "-d", "--name", DATABASE, "--network", RUN, "--tmpfs", "/var/lib/postgresql/data",
               "-e", "POSTGRES_PASSWORD=" + password, POSTGRES)
        # Over TCP, because the image listens only on a socket while it starts.
        wait("PostgreSQL did not start.", lambda: subprocess.run(
            ["docker", "exec", DATABASE, "pg_isready", "-h", "127.0.0.1"], capture_output=True).returncode == 0, 60)
        for name in ["shared", "split"]:
            layout(images / name, f"Host={DATABASE};Username=postgres;Password={password};Database=")
    except BaseException:
        logs = subprocess.run(["docker", "logs", "--tail", "60", SERVER], capture_output=True, text=True)
        print(logs.stdout + logs.stderr, flush=True)
        raise
    finally:
        remove(SERVER, DATABASE)
        docker("network", "rm", RUN)
        subprocess.run(["docker", "image", "rm", RUN + ":shared", RUN + ":split"], capture_output=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("images", type=Path, help="The folder that --output wrote")
    main(parser.parse_args().images)
