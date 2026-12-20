using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using ValenceWorks.Rivetline;
using ValenceWorks.Rivetline.Studio;
using ValenceWorks.Rivetline.Studio.Cloud;
using ValenceWorks.Rivetline.Studio.Hosting;

internal static class HostedFoundationCheck
{
    internal static async Task RunAsync(WebApplicationBuilder builder)
    {
        await CheckArtifactsAsync();
        Console.WriteLine("Passed hosted artifact matching, paired downloads and single-image compatibility.");
        if (Environment.GetEnvironmentVariable("RIVETLINE_CHECK_PROFILE") is not { Length: > 0 } profile) return;
        var config = builder.Configuration;
        config["Cloud:ApplicationProfile"] = Path.GetFullPath(profile);
        using var recipe = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(profile, "recipe.json")));
        var index = 0;
        foreach (var target in recipe.RootElement.GetProperty("targets").EnumerateArray())
            config["Cloud:ApprovedBaseImages:" + index++] = target.GetProperty("baseImage").GetString();
        await using var app = StudioHosting.Build(builder);
        var workspace = app.Services.GetRequiredService<CloudWorkspaceAccess>().Open(Guid.NewGuid(), null);
        var intent = new Composition(workspace.App.Preset, true, []);
        var core = await workspace.ReviewCompositionAsync(intent with { IncludeReference = false }, default);
        var review = await workspace.ReviewCompositionAsync(intent, default);
        if (review.Contexts.Count != 2 || review.Digest == core.Digest)
            throw new InvalidOperationException("The capability must change the approved plan for the pair.");
        var saved = workspace.Create(new("Pair", "linux/amd64", false, Composition: intent with { Approval = review.Digest }));
        var build = new StudioBuild(Guid.NewGuid(), workspace.HostedBuildEdition(saved.Id), DateTimeOffset.UtcNow, BuildStatus.Queued);
        var root = Directory.CreateTempSubdirectory("rivetline-foundation-");
        try
        {
            var input = Path.Combine(root.FullName, "input.zip");
            await RejectAsync<ArgumentException>(() => workspace.StageHostedInputAsync(build, null, input, default));
            await RejectAsync<ArgumentException>(() => workspace.StageHostedInputAsync(build, core.Digest, input, default));
            await RejectAsync<ArgumentException>(() => workspace.ReviewCompositionAsync(intent with { HostPair = "local" }, default));
            var approved = await workspace.StageHostedInputAsync(build, review.Digest, input, default);
            build = build with { HostedInput = approved };
            Console.WriteLine($"Staged both hosts with approval {review.Digest}.");
            if (Environment.GetEnvironmentVariable("RIVETLINE_CHECK_PROFILE_BUILD") != "1") return;
            var output = await CloudBuildTask.BuildArchiveAsync(input, root.FullName, default);
            using var zip = ZipFile.OpenRead(output);
            var receipt = await HostedArtifacts.ValidateAsync(zip, build, default);
            var replay = Path.Combine(root.FullName, "replay.zip");
            zip.GetEntry("replay.zip")!.ExtractToFile(replay);
            await HostedArtifacts.VerifyReplayAsync(replay, receipt, default);
            await RejectAsync<InvalidDataException>(() => HostedArtifacts.VerifyReplayAsync(replay,
                receipt with { LockSha256 = "stale" }, default));
            foreach (var t in receipt.Targets)
            {
                await using var stream = zip.GetEntry(t.Archive)!.Open();
                if (Hash(await SHA256.HashDataAsync(stream)) != t.ArchiveSha256)
                    throw new InvalidOperationException("Incorrect archive hash.");
                Console.WriteLine($"{t.Archive} {t.Platform} {t.Packages.Count} packages {t.ArchiveSha256}");
            }
            Console.WriteLine($"Hosted distribution verified with lock {receipt.LockSha256}.");
        }
        finally { root.Delete(true); }
    }

    private static string Hash(byte[] digest) => "sha256:" + Convert.ToHexStringLower(digest);

    private static async Task CheckArtifactsAsync()
    {
        var targets = new[] { "backend", "studio" }.Select(name =>
            new TargetBuildReceipt(name, "linux/amd64", name + "-base", "", "", "", name + ".oci.tar", "", [])).ToArray();
        var staged = new HostedInput("recipe", targets.ToDictionary(t => t.Name, t => new HostedTarget(t.BaseImage, t.Platform, "context")));
        var build = new StudioBuild(Guid.NewGuid(), new Edition(Guid.NewGuid(), "Example", "linux/amd64", false),
            DateTimeOffset.UtcNow, BuildStatus.Running) { HostedInput = staged };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, recipeSha256 = "recipe",
            targets = targets.Select(t => new { t.Name, t.Platform, t.BaseImage, contextSha256 = "context", t.Packages }) });
        var receipt = new DistributionBuildReceipt(1, "1", staged.RecipeSha256, Hash(SHA256.HashData(bytes)),
            new("source", "revision"), targets, new("sdk", "buildx", "builder", []));
        using var data = new MemoryStream();
        using var zip = new ZipArchive(data, ZipArchiveMode.Update);
        void Add(string name, byte[] contents)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(contents);
        }
        Add("build-receipt.json", JsonSerializer.SerializeToUtf8Bytes(receipt));
        Add("distribution.lock.json", bytes);
        Add("replay.zip", []);
        Add(targets[0].Archive, []);
        await RejectAsync<InvalidDataException>(() => HostedArtifacts.ValidateAsync(zip, build, default));
        Add(targets[1].Archive, []);
        var result = await HostedArtifacts.ValidateAsync(zip, build, default);
        var files = HostedArtifacts.Files(result);
        if (files["oci-backend"] != "backend.oci.tar" || files["oci-studio"] != "studio.oci.tar" || files.ContainsKey("oci") ||
            HostedArtifacts.Files(receipt with { Targets = [targets[0]] })["oci"] != "backend.oci.tar")
            throw new InvalidOperationException("Incorrect image download keys.");
        await RejectAsync<InvalidDataException>(() => HostedArtifacts.ValidateAsync(zip,
            build with { HostedInput = staged with { RecipeSha256 = "stale" } }, default));
        Add(targets[1].Archive, []);
        await RejectAsync<InvalidDataException>(() => HostedArtifacts.ValidateAsync(zip, build, default));
    }

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
