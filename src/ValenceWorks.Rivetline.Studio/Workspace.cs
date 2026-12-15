using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record EditionInput(string Name, string Platform, bool HelloEnabled);
internal sealed record EditionName(string Name);
internal sealed record Edition(Guid Id, string Name, string Platform, bool HelloEnabled);
internal enum BuildStatus { Queued, Running, Verified, Failed, Interrupted }
internal sealed record StudioBuild(Guid Id, Edition Edition, DateTimeOffset CreatedAt, BuildStatus Status,
    DistributionBuildPhase? Phase = null, string? Target = null, DistributionBuildReceipt? Receipt = null,
    DistributionBuildFailure? Failure = null);
internal sealed record Download(string Path, string ContentType, string Name);

internal sealed class Workspace(IConfiguration config)
{
    internal const string BaseImage = "ghcr.io/valence-works/cshells-host@sha256:8cd8e94028f5a67e62213ead22135ed3d2fedb2023b29a4292b588508ca14724";
    internal const string PackageId = "Nuplane.ImageBuilder.Examples.Hello";
    internal const string PackageVersion = "0.1.0-preview.2";
    internal static readonly string PackageFile = $"{PackageId.ToLowerInvariant()}.{PackageVersion}.nupkg";
    private static readonly string[] Platforms = ["linux/amd64", "linux/arm64"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string root = Path.GetFullPath(config["RIVETLINE_WORKSPACE"] ?? "/workspace");
    private readonly string sample = Path.GetFullPath(config["RIVETLINE_SAMPLE"] ?? "/sample");
    private readonly object edits = new();

    internal object Settings => new
    {
        baseImage = BaseImage,
        baseVersion = "0.1.0-preview.3",
        platforms = Platforms,
        defaultPlatform = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Platforms[1] : Platforms[0],
        package = new { id = PackageId, version = PackageVersion, source = "Bundled Hello sample" }
    };

    internal IReadOnlyList<Edition> Editions() =>
        ReadDirectory<Edition>(Path.Combine(root, "editions")).OrderBy(edition => edition.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    internal Edition Create(EditionInput input) => Save(Guid.NewGuid(), input, creating: true);

    internal Edition Save(Guid id, EditionInput input) => Save(id, input, creating: false);

    internal Edition Duplicate(Guid id, string name)
    {
        var original = GetEdition(id);
        return Create(new EditionInput(name, original.Platform, original.HelloEnabled));
    }

    internal Edition GetEdition(Guid id) => Read<Edition>(EditionPath(id));

    internal IReadOnlyList<StudioBuild> Builds(Guid edition)
    {
        GetEdition(edition);
        return AllBuilds().Where(build => build.Edition.Id == edition).OrderByDescending(build => build.CreatedAt).ToArray();
    }

    internal StudioBuild Build(Guid id) => Read<StudioBuild>(BuildPath(id));

    internal void Save(StudioBuild build) => Write(BuildPath(build.Id), build);

    internal void Recover()
    {
        foreach (var build in AllBuilds().Where(build => build.Status is BuildStatus.Queued or BuildStatus.Running))
        {
            var receipt = Path.Combine(Output(build.Id), "build-receipt.json");
            Save(File.Exists(receipt)
                ? build with { Status = BuildStatus.Verified, Receipt = Read<DistributionBuildReceipt>(receipt) }
                : build with { Status = BuildStatus.Interrupted });
        }
    }

    internal string Prepare(StudioBuild build)
    {
        var input = Input(build.Id);
        var context = Directory.CreateDirectory(Path.Combine(input, "context")).FullName;
        var feed = Directory.CreateDirectory(Path.Combine(input, "feed")).FullName;
        File.Copy(Path.Combine(sample, "Dockerfile"), Path.Combine(context, "Dockerfile"));
        var package = Path.Combine(feed, PackageFile);
        File.Copy(Path.Combine(sample, PackageFile), package);
        using var archive = File.OpenRead(package);
        Write(Path.Combine(input, "inventory.json"), new
        {
            schemaVersion = "2.0",
            packages = new[] { new { id = PackageId, version = PackageVersion, hash = "sha512:" + Convert.ToBase64String(SHA512.HashData(archive)) } }
        });
        Write(Path.Combine(context, "shells.json"), new
        {
            CShells = new
            {
                Shells = new Dictionary<string, object>
                {
                    ["default"] = new { Configuration = new { WebRouting = new { Path = "demo" } }, Features = new { Hello = build.Edition.HelloEnabled } }
                }
            }
        }, preserveNames: true);
        var recipe = Path.Combine(input, "recipe.json");
        Write(recipe, new
        {
            schemaVersion = 1,
            source = new { repository = "https://github.com/valence-works/nuplane-image-builder", revision = "db86fadd92aea38d9d0711acade0e4205cb73fc2" },
            targets = new[]
            {
                new
                {
                    name = "hello", platform = build.Edition.Platform, baseImage = BaseImage, context = "context",
                    packageInventory = "inventory.json", packageFeed = "feed", allowPrerelease = true
                }
            }
        });
        return recipe;
    }

    internal string Output(Guid id) => Path.Combine(BuildDirectory(id), "output");

    internal Download? Download(Guid id, string kind)
    {
        var build = Build(id);
        if (build.Status != BuildStatus.Verified || build.Receipt is null)
            return null;
        var output = Output(id);
        return kind switch
        {
            "receipt" => new(Path.Combine(output, "build-receipt.json"), "application/json", "build-receipt.json"),
            "lock" => new(Path.Combine(output, "distribution.lock.json"), "application/json", "distribution.lock.json"),
            "oci" => new(Path.Combine(output, "hello.oci.tar"), "application/x-tar", "hello.oci.tar"),
            "bundle" => new(Export(id), "application/zip", "rivetline-hello-replay.zip"),
            _ => null
        };
    }

    private Edition Save(Guid id, EditionInput input, bool creating)
    {
        var name = input.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 60 || name.Any(char.IsControl) || !Platforms.Contains(input.Platform))
            throw new ArgumentException("Enter an edition name up to 60 characters and choose a supported Linux platform.");
        lock (edits)
        {
            if (!creating)
                GetEdition(id);
            if (Editions().Any(edition => edition.Id != id && edition.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("An edition with that name already exists.");
            var saved = new Edition(id, name, input.Platform, input.HelloEnabled);
            Write(EditionPath(id), saved);
            return saved;
        }
    }

    private string Export(Guid id)
    {
        var destination = Path.Combine(BuildDirectory(id), "replay.zip");
        if (File.Exists(destination))
            return destination;
        var temporary = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                var input = Input(id);
                foreach (var file in Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories))
                    zip.CreateEntryFromFile(file, Path.GetRelativePath(input, file));
                zip.CreateEntryFromFile(Path.Combine(Output(id), "distribution.lock.json"), "distribution.lock.json");
            }
            try
            {
                File.Move(temporary, destination);
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another download published the same immutable bundle.
            }
            return destination;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private IEnumerable<StudioBuild> AllBuilds() => ReadDirectory<StudioBuild>(Path.Combine(root, "builds"));
    private string EditionPath(Guid id) => Path.Combine(root, "editions", $"{id:N}.json");
    private string BuildPath(Guid id) => Path.Combine(root, "builds", $"{id:N}.json");
    private string BuildDirectory(Guid id) => Path.Combine(root, "builds", $"{id:N}");
    private string Input(Guid id) => Path.Combine(BuildDirectory(id), "input");

    private static IEnumerable<T> ReadDirectory<T>(string directory) =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.json").Select(Read<T>) : [];

    private static T Read<T>(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException();
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? throw new JsonException("Invalid workspace record.");
    }

    private static void Write<T>(string path, T value, bool preserveNames = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, preserveNames
                ? new JsonSerializerOptions { WriteIndented = true } : Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
