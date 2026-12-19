# Build a committed recipe in CI

This directory is a standalone consumer repository. Copy its contents, including `.config` and `.github`, to the root of a repository that owns its deployment recipe. The example builds two small Alpine images, one per Linux architecture. Replace the recipe and context with the customer's actual application inputs when setting up their repository.

## What goes in Git

- `distribution.recipe.json` declares each target's platform, digest-pinned base, and context. Put the target's Dockerfile and assembly inputs in its context directory.
- `distribution.lock.json` records the recipe hash, context hashes, base pins, and exact package hashes when a target uses packages.
- `.config/dotnet-tools.json` pins the Rivetline .NET tool. `global.json` pins the .NET SDK.

The recipe's `source` identifies the upstream application revision. This example uses the greeting context from the Rivetline SDK qualification fixture. The pipeline separately records the actual recipe-repository checkout in `repository-commit.txt`. A push can change that commit without invalidating the lock. A change to the recipe or assembly context requires a reviewed lock update.

## Run the build locally

Install the SDK from `global.json` and make Docker with Buildx available. Set `RIVETLINE_TOOL_FEED` to an absolute directory containing the pinned `.nupkg`, or to a NuGet v3 endpoint that serves that version. The build job restores the tool using only that feed. For a private feed, supply read access through the CI platform's NuGet credential provider or NuGet's `NuGetPackageSourceCredentials_rivetline` environment variable. Keep its value out of Git and out of artifact directories.

```bash
RIVETLINE_TOOL_FEED=/absolute/path/to/tool-feed bash ci/build.sh /tmp/rivetline-build
```

Use an empty output directory per run. It receives one OCI archive per target, the Rivetline build receipt, the unchanged lock, and the checkout SHA. The receipt is written after the entire distribution passes verification. A downstream job should only publish a successful build's artifact directory.

To update the lock after changing the recipe, run `bash ci/build.sh --resolve NEW_OUTPUT_DIRECTORY` with the same tool feed. Inspect the new lock, then commit it with the recipe or context changes. Push-triggered CI always uses `--locked`.

## GitHub Actions

The [workflow](.github/workflows/distribution.yml) builds on pushes and supports manual runs. Set the repository Actions variable `RIVETLINE_TOOL_FEED` to the approved read endpoint. If the endpoint needs password or token authentication, set `RIVETLINE_TOOL_FEED_CREDENTIALS` as a secret using NuGet's `Username=…;Password=…` format. The workflow saves the build artifacts on success.

To enable image publication from `main`, set `RIVETLINE_REGISTRY_PREFIX` to a registry host and repository prefix such as `registry.example.com/customer/distribution`. Add the registry username and password or token as Actions secrets named `RIVETLINE_REGISTRY_USERNAME` and `RIVETLINE_REGISTRY_PASSWORD`. Give the publishing identity write access to that prefix. [GitHub Actions workflow syntax](https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax)

## Azure Pipelines

### Bootstrap the tool feed

For an Azure-only pilot, create a private, project-scoped feed under **Artifacts → Create Feed**. The pinned tool is uploaded directly, so upstream sources are optional. Use **Connect to feed → dotnet** to copy the NuGet v3 index URL. Give the person uploading the package **Feed Publisher (Contributor)** access and the pipeline identity **Feed Reader** access. [Azure Artifacts feeds](https://learn.microsoft.com/en-us/azure/devops/artifacts/concepts/feeds?view=azure-devops) · [Feed permissions](https://learn.microsoft.com/en-us/azure/devops/artifacts/feeds/feed-permissions?view=azure-devops)

Upload the exact `ValenceWorks.Rivetline.Cli` package pinned in `.config/dotnet-tools.json` from the approved release or build artifact. The CLI package contains the SDK assembly it runs. The separate SDK NuGet package is for consumers who reference the SDK in their own code.

```bash
# Install only if the Azure Artifacts Credential Provider is missing.
dotnet tool install --global Microsoft.Artifacts.CredentialProvider.NuGet.Tool --source https://api.nuget.org/v3/index.json

dotnet nuget push /path/to/ValenceWorks.Rivetline.Cli.0.1.0-preview.1.nupkg \
  --source "$RIVETLINE_TOOL_FEED" --api-key AzureArtifacts --interactive
```

Set `RIVETLINE_TOOL_FEED` to the index URL from **Connect to feed**. The literal `AzureArtifacts` is the required API-key placeholder. The Credential Provider authenticates the upload as the signed-in user. [Credential Provider setup](https://learn.microsoft.com/en-us/azure/devops/artifacts/nuget/dotnet-setup?view=azure-devops) · [Publish with the .NET CLI](https://learn.microsoft.com/en-us/azure/devops/artifacts/nuget/dotnet-exe?view=azure-devops)

### Run the build

Leave `registryServiceConnection` at `disabled` for the first run. Verify the pipeline can restore the tool, run the locked recipe, and publish its evidence before configuring a registry connection.

1. In the customer Azure DevOps project, create a pipeline for the customer repo and select **Existing Azure Pipelines YAML file**, then `/azure-pipelines.yml`.
2. Set `RIVETLINE_TOOL_FEED` as a pipeline variable. If the feed is in Azure Artifacts, set the `nugetAuthenticate` parameter's default to `true` for push runs and grant the pipeline's build identity read access to the feed. For another authenticated NuGet provider, map a pipeline secret to `NuGetPackageSourceCredentials_rivetline` in the build step. Use a runner with network access to the feed and base-image registry. [Azure Pipelines for .NET](https://learn.microsoft.com/en-us/azure/devops/pipelines/ecosystems/dotnet-core?view=azure-devops)
3. Run the build and inspect the `rivetline-distribution` artifact. It should contain every target archive and its receipt. [Azure Pipeline artifacts](https://learn.microsoft.com/en-us/azure/devops/pipelines/artifacts/pipeline-artifacts?view=azure-devops)
4. To publish from `main`, configure a Docker Registry service connection authorized for this pipeline, set its name as the `registryServiceConnection` parameter's default in the YAML, and set `RIVETLINE_REGISTRY_PREFIX` as a pipeline variable. The publish step uses that connection's Docker login. [Azure Docker task](https://learn.microsoft.com/en-us/azure/devops/pipelines/tasks/reference/docker-v2?view=azure-pipelines)

Both templates call the same scripts. The publish script checks all archive hashes against the receipt before pushing, imports the existing OCI archives, and verifies the registry manifest digest for each target. Each hosted run gets a commit-and-run-specific tag. Promote the reported digest after qualification so later environments get the exact image that passed. [regctl OCI import](https://regclient.org/cli/regctl/image/import/)
