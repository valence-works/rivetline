using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ValenceWorks.Rivetline;
using ValenceWorks.Rivetline.Studio;
using ValenceWorks.Rivetline.Studio.Hosting;

/// <summary>An added package must use the versions that are already in the application image.</summary>
internal static class PinnedDependencyCheck
{
    private const string Platform = "linux/amd64";

    internal static async Task RunAsync(Func<string, string, Microsoft.AspNetCore.Builder.WebApplication> openWorker, string root)
    {
        // The image contains Shared 2.0.0, which needs Leaf. The team feed only offers other versions of Shared.
        var profile = Directory.CreateDirectory(Path.Combine(root, "pinned-profile")).FullName;
        var feed = Directory.CreateDirectory(Path.Combine(profile, "archives/server/packages")).FullName;
        PackageArchive Pin(string id, string version, params string[] dependencies)
        {
            var file = Path.Combine(feed, new PackageSelection(id, version).FileName);
            File.WriteAllBytes(file, Package(id, version, dependencies));
            return new(id, version, Workspace.HashPackage(file)["sha512:".Length..]);
        }
        var pins = new[] { Pin("Pinned.Shared", "2.0.0", "Pinned.Leaf", "1.0.0"), Pin("Pinned.Leaf", "1.0.0") };
        void WriteProfile(string name, object value) =>
            File.WriteAllText(Path.Combine(profile, name + ".json"), JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
        WriteProfile("application", new
        {
            preset = "shop", name = "Shop", description = "", primary = "server", targets = new { server = "Shop server" },
            baseline = "starter", reference = "full", capability = "", descriptionOfCapability = "", configuration = "",
            labels = new { }, manifest = "shop.json", runtimeKind = "shop.server", assetDirectory = "plugins", localCatalog = "local.shop"
        });
        WriteProfile("recipe", new { schemaVersion = 1, targets = new[] { new { name = "server", platform = Platform,
            baseImage = "test", context = "server", packageFeed = "archives/server/packages" } } });
        WriteProfile("preset", new { targets = new[] { new { id = "server", host = "shop", packageSource = "packages", packages = pins } } });
        WriteProfile("inventory", new { hosts = new[] { new { id = "shop", available = Array.Empty<object>(), features = Array.Empty<object>() } } });

        await using var worker = openWorker(profile, "pinned-dependencies");
        var workspace = worker.Services.GetRequiredService<Workspace>();
        var team = await workspace.CreateSourceAsync(new SourceInput("Team"), default);
        foreach (var package in new[]
        {
            Package("Pinned.Shared", "1.0.0"), Package("Pinned.Shared", "3.0.0"), Package("Team.Extra", "1.0.0"),
            Package("Team.Compatible", "1.0.0", "Pinned.Shared", "1.0.0", "Team.Extra", "1.0.0"),
            Package("Team.NeedsOlder", "1.0.0", "Pinned.Shared", "[1.0.0]"),
            Package("Team.NeedsNewer", "1.0.0", "Pinned.Shared", "3.0.0")
        })
            await workspace.AddPackageAsync(team.Id, new MemoryStream(package), default);
        // A rule for the pinned ID must not replace the archive that is in the image.
        workspace.SaveSourceRules([new(team.Id, "*"), new(team.Id, "Pinned.Shared")]);

        var review = await ReviewAsync("Team.Compatible", "1.0.0");
        Check(review.Packages.Select(p => (p.Id, p.Version, p.SourceId, p.SourceName)).ToHashSet().SetEquals([
            ("Team.Compatible", "1.0.0", team.Id, "Team"), ("Team.Extra", "1.0.0", team.Id, "Team"),
            ("Pinned.Shared", "2.0.0", null, "Shop"), ("Pinned.Leaf", "1.0.0", null, "Shop")]),
            "Compatible packages must use the pinned dependencies and keep the origin of every archive");
        var added = workspace.Discovery(review.Id).Packages.Where(p => !p.Staged).Select(p => p.Package.Id);
        Check(added.ToHashSet().SetEquals(["Team.Compatible", "Team.Extra"]), "Only the new packages extend the image");

        await RejectAsync("Team.NeedsOlder", "1.0.0", "conflict");
        await RejectAsync("Team.NeedsNewer", "1.0.0", "conflict");
        await RejectAsync("Pinned.Shared", "3.0.0", "conflict");
        File.AppendAllText(Path.Combine(feed, new PackageSelection("Pinned.Shared", "2.0.0").FileName), "changed");
        await RejectAsync("Team.Compatible", "1.0.0", "Restore the pinned");
        Console.WriteLine("Passed dependency reviews against the packages in the application image.");

        Task<DependencyReview> ReviewAsync(string id, string version) => workspace.ReviewDependenciesAsync(
            new(Guid.Empty, Platform, team.Id, [new(id, version)], ForApplication: true), default);

        async Task RejectAsync(string id, string version, string reason)
        {
            try { await ReviewAsync(id, version); }
            catch (ArgumentException error) when (error.Message.Contains(reason, StringComparison.Ordinal) &&
                error.Message.Contains("Pinned.Shared", StringComparison.Ordinal)) { return; }
            throw new Exception($"{id} {version} must be refused with: {reason}");
        }
    }

    private static byte[] Package(string id, string version, params string[] dependencies)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry(id + ".nuspec").Open()))
                writer.Write($"<package><metadata><id>{id}</id><version>{version}</version><authors>Test</authors><description>Test</description><dependencies>" +
                    string.Concat(dependencies.Chunk(2).Select(d => $"<dependency id=\"{d[0]}\" version=\"{d[1]}\" />")) +
                    "</dependencies></metadata></package>");
            archive.CreateEntry("lib/net10.0/_._");
        }
        return output.ToArray();
    }

    private static void Check(bool success, string rule)
    {
        if (!success) throw new Exception(rule);
    }
}
