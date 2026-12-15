# Package a modular ASP.NET Core app

Use Rivetline when you have an ASP.NET Core app whose optional features ship as NuGet packages. [Nuplane](https://github.com/valence-works/nuplane) can load package assemblies at runtime. [CShells](https://github.com/valence-works/cshells) enables the features your app configures for each shell.

Bake the packages your app needs at startup into the image to remove remote package downloads from that startup path. The app still loads the assemblies when it starts.

## Prepare the host

1. Start with a Linux base image that runs your ASP.NET Core app and has Nuplane assembly loading and CShells startup integration wired up. Pin the base by digest in your Rivetline recipe.
2. Select your feature packages and check their compatibility with the host. A package can be present in the image while only selected shells enable its features.
3. Configure Nuplane to use a local directory feed and the startup package selection your host expects. Configure CShells to enable the features for each shell. The host owns these settings and the paths it reads.

For example, use the same ASP.NET Core host image for a standard edition and a messaging edition. For the messaging edition, add the messaging package to the baked inventory and enable its CShells feature in that edition’s settings.

## Bake the packages

Use a recipe target’s `packages` list when Rivetline should resolve the NuGet dependency graph. If your application already chooses an exact baked subset and tracks host-provided dependencies, pass its Nuplane 2.0 `packageInventory` and corresponding local `packageFeed`. Rivetline verifies the listed archives in that mode. See [Recipes and locks](recipe-and-lock.md#choose-a-package-mode).

Rivetline exposes the staged `.nupkg` archives, `nuplane.lock.json`, and `profile-desired.json` in the named `rivetline-packages` Docker build context. Your Dockerfile decides which files to copy and where the host will find them. Here is a layout for a target with at least one package. Set your host’s local feed and startup paths to match.

```dockerfile
FROM rivetline-base
COPY --from=rivetline-packages /*.nupkg /opt/app/baked-feed/
COPY --from=rivetline-packages /nuplane.lock.json /profile-desired.json /opt/app/startup/
```

Keep the Rivetline distribution lock with the build inputs. Its purpose is to replay the image build. The generated Nuplane lock records the baked package set, and the desired profile describes the packages the host can use at startup.

## Follow container startup

| Step | What happens |
| --- | --- |
| Start the app | Docker starts the ASP.NET Core host. The baked archives are already on disk in the directory feed. |
| Load assemblies | The host’s Nuplane integration reads the configured startup selection and loads assemblies from the local package set. |
| Enable features | The host’s CShells integration applies its shell configuration, including which features to enable. |

Nuplane can also acquire and load packages at runtime when the host is configured for it. To qualify a baked startup path, run the image with remote package access disabled and exercise the expected features. Verify each supported native platform, then retain the exact tested artifacts by digest. See [CI and troubleshooting](ci-and-troubleshooting.md).
