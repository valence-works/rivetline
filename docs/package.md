# Rivetline

Build one or more Linux OCI images from a recipe. Rivetline resolves NuGet packages, locks the package bytes and assembly inputs, and verifies each archive before committing a distribution receipt.

Use the .NET 10 SDK and Docker Buildx with an OCI exporter. Use a trusted recipe with a declarative assembly plan or a Dockerfile. For local Docker import add `--load` and install Skopeo. Each build needs an empty output directory.

## Command line

Install `ValenceWorks.Rivetline.Cli` in a repository with a .NET tool manifest. Resolve once, review the lock, then require it in CI.

```sh
dotnet tool install ValenceWorks.Rivetline.Cli --version 1.4.0
dotnet tool run rivetline -- build --recipe distribution.recipe.json --output ./first
dotnet tool run rivetline -- build --recipe distribution.recipe.json --lock ./first/distribution.lock.json --locked --output ./replay
```

For declarative recipes, run `dotnet tool run rivetline -- prepare --recipe distribution.recipe.json --output ./local` to stage files for local mounts. Check `prepare-receipt.json` before using `targets/<name>/`. Pass the generated lock to `build --locked` to assemble the same inputs into images.

## C# SDK

Reference `ValenceWorks.Rivetline` in a .NET 10 project.

```csharp
using ValenceWorks.Rivetline;

IDistributionBuilder builder = new DistributionBuilder();
var result = await builder.BuildAsync(new DistributionBuildRequest(
    RecipePath: "distribution.recipe.json",
    OutputDirectory: "./artifacts"));
Console.WriteLine(result.LockPath);
Console.WriteLine(result.ReceiptPath);
```

Only publish outputs after a successful build with `build-receipt.json`. Retain the verified archives for promotion. Locked inputs do not guarantee byte-identical images.

[Quickstart](https://github.com/valence-works/rivetline/blob/main/docs/quickstart.md) · [Recipe reference](https://github.com/valence-works/rivetline/blob/main/docs/recipe-and-lock.md) · [SDK guide](https://github.com/valence-works/rivetline/blob/main/docs/sdk.md)
