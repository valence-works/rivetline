# CI and troubleshooting

## Build and qualify

1. Pin the Rivetline tool version, .NET SDK and Buildx builder. For a source build, pack the tool at an exact source commit into a job-local feed. Use a scoped tool manifest or an isolated tool path for the qualification job.
2. Commit or retain the reviewed recipe and lock. Replay with an explicit path and `--locked`. Select the build platform deliberately.
3. Require a successful process exit and `build-receipt.json`. Check the OCI archive hashes in the receipt before upload or import.
4. Import the original artifacts, or a separately derived Docker-compatible transport copy, into a clean image store. Verify the imported image identities, then run product-owned acceptance tests on the intended platforms.
5. Retain the lock, receipt, exact image digests, and acceptance evidence. Promote the same qualified artifacts between environments.

The [hosted workflow](../.github/workflows/ci.yml) shows locked restore, contract tests, tool packing, and a native matrix for the packed SDK witness. A classic Docker image store may need a transport tar with Docker import metadata. The [witness script](../tests/test_real_build.sh) keeps the original OCI archive intact when it builds that transport copy.

## Diagnose a stopped build

| Symptom | Check |
| --- | --- |
| Strict build fails before starting | Supply an explicit existing lock and select a fresh output directory. |
| The lock no longer matches | Compare the recipe and context with the reviewed inputs. For a deliberate change, generate a separate lock and review its diff. |
| A package is missing or its hash changed | Restore the exact archive from the configured feed or reviewed artifact store. A nearby version cannot satisfy a locked build. |
| Base lookup or assembly fails | Check the pinned registry reference, requested platform, local OCI layout when used, and whether the selected Buildx driver supports OCI export. |
| Integrity verification fails | Inspect the reported target and retain diagnostics. Keep incomplete output out of storage or release jobs. |
| A retry finds a non-empty output | Use a fresh directory. Keep the previous lock for an explicit replay if that lock is still the correct input. |

The CLI returns a nonzero exit code for failure and 130 for cancellation. SDK callers can read `Failure` on the structured exception. Raw subprocess streams are excluded from diagnostics.

## Qualification status

The [preview CI run](https://github.com/valence-works/rivetline/actions/runs/49617262633) verified all nine contract test methods and the packed non-Elsa SDK witness on native Linux AMD64 and ARM64. Those jobs built, replayed, imported into empty Docker stores, and ran the example.

The [Elsa proof](https://github.com/valence-works/rivetline/pull/1#issuecomment-7729509719) separately exercised stock Core and a synthetic Timer extension on native ARM64. Core’s installed Server and Studio passed sign-in, publish, execute, inspect, and SQLite restart/resume. Timer was absent from stock and ran in the synthetic variant. A separate [native AMD64 run](https://github.com/elsa-workflows/elsa-recipes/actions/runs/50468704604) replayed the merged Foundation Core + Scheduling lock with preview tooling and exercised Backend and Studio together without network egress. This evidence covers that pair and tool version. The [production producer cutover remains on hold](https://github.com/elsa-workflows/elsa-foundation/issues/6619#issuecomment-7746214475).
