# Elsa Core starter catalog

Use this optional example to try preset authoring or restore your development catalog after a workspace reset. Keep the same [Elsa Core profile and staged planner inputs](../../docs/studio.md#elsa-core-pilot) mounted on the local worker. This catalog targets the Core pilot on Linux ARM64. A separately registered Foundation host pair has its own mappings.

## Try it

1. Open **Administration → Backups** and select [elsa-core-starter.zip](elsa-core-starter.zip) under **Workspace backup ZIP**. Leave it zipped and choose **Import backup**.
2. Open **Presets**. Inspect **Scheduled approvals** to see how Core, Scheduling and server-side tasks fit together. Choose **Create recipe** to use it.
3. To assemble a different combination, choose **Presets → Create preset**. Select **User tasks on the server** and **Reuse workflow templates**. Review the server settings and the unchanged Studio target, then choose **Save preset**. Give it a new name and version.
4. Save and review a recipe made from that preset before approving a build. Exercise the behavior you intend to deploy.

Identical versions are reused on import. A conflicting definition at the same identifier and version stops the import. The ZIP contains one workspace document. It carries no feeds, credentials, package files, recipes, approvals, builds or executable planner. Keep the mounted profile independent of the workspace you reset.

## What you get

The backup adds nine mapped contributions, nine capabilities and three presets at version `1.0.0`. It reuses the profile's two Scheduling contributions.

| Preset | Server behavior | What you still supply |
| --- | --- | --- |
| User task services | Workflow waits and the user task and forms API | A workflow, access policy and client UI |
| Workflow authoring tools | Template storage and standalone event trigger authoring | Event sources and workflow definitions |
| Scheduled approvals | User task services and the built-in Scheduling capability | Your schedule and approval workflow |

Other capabilities cover activation channels, result member bindings, executable caching, identity provider settings storage and the individual scheduling choices. Review prerequisites for your deployment before enabling them. Each preset produces the Server and Elsa Studio targets. The Studio feature selection stays at baseline. The server API alone does not install a Studio inbox.

## Trace a choice

In **Contributions**, inspect **Task inbox and forms API**. It requires **Wait for a user task**, which sets `ActorUserTaskWaits` on `WorkflowsRuntimeKernelOptionalHttpHosting`. The API mapping selects `WorkflowsRuntimeKernelUserTasksApi`. The planner adds its required archive persistence feature. NuGet resolves the package graph separately. The API and its dependencies already ship in the pinned Core package set, so this example adds behavior without adding package files.

A database name needs more context. Connecting an ETL step to PostgreSQL, replacing runtime persistence and switching all stores to PostgreSQL require different features and deployment settings. This seed preserves the Core storage choices.

## Recreate the backup

[seed.py](seed.py) lists the mappings and capability groups. It submits each item to Studio for validation and exports the resulting workspace. Use an empty disposable worker with the same mounted profile. The script refuses populated catalogs and existing output files. An interrupted run can leave a partly populated disposable workspace.

```sh
python3 examples/elsa-core/seed.py http://127.0.0.1:5187 /tmp/elsa-core-starter.zip
```

To test the checked-in ZIP in a separate empty Studio with the profile mounted, run the following with Node, Playwright and Chromium available. The test imports the catalog twice and saves one additional preset.

```sh
node tests/test_studio_authoring.cjs http://127.0.0.1:5187
```
