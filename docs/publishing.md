# Publish Rivetline packages

The [Publish packages workflow](../.github/workflows/publish-packages.yml) builds, tests, and packs `ValenceWorks.Rivetline` and `ValenceWorks.Rivetline.Cli` at the same version. It installs the packed CLI from the job’s artifact directory before either publish job runs.

| GitHub event | Version | Destination |
| --- | --- | --- |
| Push to `main` | `0.1.0-preview.ci.42`, using the project’s version core and the workflow run number | Configured Feedz repository |
| Publish a stable GitHub release tagged `v0.1.0` or `0.1.0` | `0.1.0`, built from the tagged revision | [NuGet.org](https://www.nuget.org/) |
| Pull request changing the workflow | Preview-format version | GitHub Actions artifact |

A tag push alone does not publish packages. GitHub prereleases skip publication. A stable release requires a three-part numeric version in its tag.

## Set up the registries

- **Feedz.** Create the Rivetline preview repository in Feedz or choose an existing Valence Works feed intended for its previews. Set the repository Actions variable `FEEDZ_SOURCE_URL` to that feed’s NuGet v3 index URL. Confirm that the `FEEDZ_PREVIEW_API_KEY` Actions secret grants push access to the selected feed before merging the workflow. [Feedz documentation](https://feedz.io/docs/getting-started)
- **NuGet.org.** Register a Trusted Publishing policy for owner `valence-works`, repository `rivetline`, workflow `publish-packages.yml`, and environment `nuget.org`. Use the intended package owner and limit the policy to the two Rivetline package IDs. The first release needs a policy scope that can push new packages. The `NUGET_ORG_USERNAME` Actions secret supplies the NuGet.org profile name used for login. [NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)

## Retry a failed push

Check the workflow log and package versions on the intended registry. If one package uploaded before the other failed, re-run the failed job. It uses the original package artifact and skips versions already accepted by the registry. Use a new version for any package content change.
