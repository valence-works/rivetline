using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal static class HostedArtifacts
{
    // Keep existing single-image URLs. Only the server can map a download key to an artifact.
    internal static string ImageKey(int count, string target) => count == 1 ? "oci" : "oci-" + target;

    internal static Dictionary<string, string> Files(DistributionBuildReceipt receipt)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lock"] = "distribution.lock.json", ["bundle"] = "replay.zip", ["receipt"] = "build-receipt.json"
        };
        foreach (var target in receipt.Targets)
            files.Add(ImageKey(receipt.Targets.Count, target.Name), target.Archive);
        return files;
    }

    internal static async Task VerifyReplayAsync(string path, DistributionBuildReceipt receipt, CancellationToken token)
    {
        using var replay = ZipFile.OpenRead(path);
        await VerifyAsync("recipe.json", receipt.RecipeSha256);
        await VerifyAsync("distribution.lock.json", receipt.LockSha256);

        async Task VerifyAsync(string name, string hash)
        {
            if (replay.Entries.Count(e => e.FullName == name) != 1)
                throw new InvalidDataException("A CI replay input is missing or duplicated.");
            await using var stream = replay.GetEntry(name)!.Open();
            if ("sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token)) != hash)
                throw new InvalidDataException("The CI replay inputs do not match the receipt.");
        }
    }

    internal static async Task<DistributionBuildReceipt> ValidateAsync(ZipArchive zip, StudioBuild build, CancellationToken token)
    {
        var entries = zip.Entries.ToLookup(e => e.FullName, StringComparer.Ordinal);
        ZipArchiveEntry Require(string name) => entries[name].Count() == 1 ? entries[name].First() :
            throw new InvalidDataException("A hosted artifact is missing or duplicated.");

        await using var stream = Require("build-receipt.json").Open();
        var receipt = await JsonSerializer.DeserializeAsync<DistributionBuildReceipt>(stream, CloudBuildJobs.Json, token);
        var expected = build.HostedInput;
        // A job already queued at rollout may predate the staging snapshot and can only be a single manual image.
        if (receipt?.Targets is not { Count: > 0 } targets ||
            (expected is null ? build.Edition.Composition is not null || targets.Count != 1 :
                receipt.RecipeSha256 != expected.RecipeSha256 || targets.Count != expected.Targets.Count))
            throw new InvalidDataException("The receipt does not match the submitted distribution.");

        await using var lockStream = Require("distribution.lock.json").Open();
        using var buffer = new MemoryStream();
        await lockStream.CopyToAsync(buffer, token);
        var bytes = buffer.ToArray();
        var locked = JsonSerializer.Deserialize<DistributionLock>(bytes, CloudBuildJobs.Json);
        if (locked?.Targets is null || locked.RecipeSha256 != receipt.RecipeSha256 ||
            "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)) != receipt.LockSha256 ||
            locked.Targets.Count != targets.Count)
            throw new InvalidDataException("The lock does not match the receipt.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (target, pin) in targets.Zip(locked.Targets))
        {
            if (target is null || pin is null || string.IsNullOrEmpty(target.Name) || !seen.Add(target.Name) ||
                target.Name.IndexOfAny(['/', '\\']) >= 0 || target.Archive != target.Name + ".oci.tar" ||
                pin.Name != target.Name || pin.Platform != target.Platform || pin.BaseImage != target.BaseImage ||
                pin.Packages is null || target.Packages is null || !pin.Packages.SequenceEqual(target.Packages) ||
                (expected is not null && (!expected.Targets.TryGetValue(target.Name, out var staged) ||
                    staged.BaseImage != target.BaseImage || staged.Platform != target.Platform ||
                    staged.BasePlatformDigest is not null && staged.BasePlatformDigest != target.BasePlatformDigest ||
                    staged.ContextSha256 is not null && staged.ContextSha256 != pin.ContextSha256)))
                throw new InvalidDataException("A hosted target does not match the approved inputs.");
            Require(target.Archive);
        }
        Require("replay.zip");
        return receipt;
    }
}
