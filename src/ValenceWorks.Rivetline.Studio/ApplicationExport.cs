using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace ValenceWorks.Rivetline.Studio;

internal sealed partial class Workspace
{
    private sealed record PreparedApplication(Guid Id, string Path, string Name);
    private PreparedApplication? preparedApplication;
    private string ExportDirectory => Path.Combine(applicationRoot, ".application-exports");

    internal IResult DownloadApplication(Guid id)
    {
        lock (edits)
        {
            if (preparedApplication is not { } export || export.Id != id) return Results.NotFound();
            var stream = File.Open(export.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return Results.File(stream, "application/zip", export.Name, enableRangeProcessing: true);
        }
    }

    // Only expose the exact bytes that passed the receiving worker's validation. A new review retires the previous download.
    internal async Task<object> PrepareBundleAsync(HttpRequest request, CancellationToken token)
        => await PrepareExportAsync(async (inputs, ct) =>
        {
            var fromFolder = request.HasFormContentType;
            var draft = fromFolder ? await ReadFolderAsync(request, inputs, ct)
                : await ReadDraftAsync(request.Body, ct);
            var source = fromFolder ? OpenBundleSource(inputs) : this;
            return (source, source.PlanBundle(draft, fromFolder));
        }, token);

    private async Task<object> PrepareExportAsync(
        Func<string, CancellationToken, Task<(Workspace Source, BundlePlan Plan)>> prepare, CancellationToken token)
    {
        await applicationGate.WaitAsync(token);
        var id = Guid.NewGuid();
        var folder = Path.Combine(ExportDirectory, id.ToString("N"));
        var archive = Path.Combine(folder, "application.zip");
        var scratch = Path.Combine(folder, "work");
        try
        {
            if (string.IsNullOrEmpty(PlannerRevision)) throw new ArgumentException("Connect the trusted planner before creating a bundle.");
            Directory.CreateDirectory(scratch);
            var (source, plan) = await prepare(Path.Combine(scratch, "inputs"), token);
            await source.PackApplicationAsync(plan, archive, token);
            var check = Path.Combine(scratch, "verify");
            var manifest = await ExtractApplicationAsync(archive, check, token);
            if (cloudLibrary) ValidateCloudBundle(check, manifest);
            var digest = await DistributionFiles.HashAsync(archive, token);
            var verified = await OpenBundleSource(check).ValidateApplicationAsync(manifest, digest, token);
            var bytes = new FileInfo(archive).Length;
            var name = $"{manifest.Id}-{manifest.Version}.rivetline.zip";
            token.ThrowIfCancellationRequested();
            PreparedApplication? previous;
            lock (edits)
            {
                previous = preparedApplication;
                preparedApplication = new(id, archive, name);
            }
            if (previous is not null) DistributionFiles.TryCleanup(() => Directory.Delete(Path.GetDirectoryName(previous.Path)!, true));
            return new { id, name, bytes, files = manifest.Files.Length, verified.Summary };
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or NullReferenceException or KeyNotFoundException or FormatException or NotSupportedException)
        {
            throw new ArgumentException("Could not verify this bundle. Check the source declarations, pinned packages, host files and disk space.", error);
        }
        finally
        {
            DistributionFiles.TryCleanup(() => Directory.Delete(preparedApplication?.Id == id ? scratch : folder, true));
            applicationGate.Release();
        }
    }

    private static async Task<BundleDraft> ReadDraftAsync(Stream body, CancellationToken token)
    {
        // Only the file sections need the larger transfer limit.
        const int limit = 4 * 1024 * 1024;
        var buffer = new byte[limit + 1];
        var length = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token);
        if (length > limit) throw new ArgumentException("The bundle selection exceeds 4 MiB.");
        return JsonSerializer.Deserialize<BundleDraft>(buffer.AsSpan(0, length), BundleJson) ?? throw new InvalidDataException();
    }

    // Stream selected folders straight to an isolated directory. The caller cannot select a server path.
    private static async Task<BundleDraft> ReadFolderAsync(HttpRequest request, string root, CancellationToken token)
    {
        var boundary = HeaderUtilities.RemoveQuotes(MediaTypeHeaderValue.Parse(request.ContentType!).Boundary).Value;
        if (boundary is not { Length: > 0 and <= 128 }) throw new InvalidDataException();
        var reader = new MultipartReader(boundary, request.Body) { BodyLengthLimit = MaxBackupBytes };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        BundleDraft? draft = null;
        while (await reader.ReadNextSectionAsync(token) is { } section)
        {
            var name = Uri.UnescapeDataString(HeaderUtilities.RemoveQuotes(section.GetContentDispositionHeader()?.Name ?? default).Value ?? "");
            if (draft is null && name == "draft")
            {
                draft = await ReadDraftAsync(section.Body, token);
                continue;
            }
            var parts = ApplicationProfile.Relative(name).Split('/');
            if (parts.Length is < 2 or > 32 || parts[0] is not ("profile" or "pairs") ||
                parts.Any(s => s.StartsWith('.') || s.Any(char.IsControl) || s.Equals("cli", StringComparison.OrdinalIgnoreCase)) ||
                names.Count >= 9999 || !names.Add(name))
                throw new ArgumentException("Select unique application files from the profile and host pair folders.");
            var dest = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            await using var target = new FileStream(dest, FileMode.CreateNew, FileAccess.Write);
            await section.Body.CopyToAsync(target, token);
            if (parts.Length == (parts[0] == "pairs" ? 3 : 2) && target.Length > MaxManifestBytes)
                throw new ArgumentException("The selected source contains an oversized declaration.");
        }
        return draft ?? throw new InvalidDataException();
    }

    private async Task PackApplicationAsync(BundlePlan plan, string destination, CancellationToken token)
    {
        var files = new List<ApplicationFile>();
        var remaining = cloudLibrary ? MaxCloudBundleBytes : MaxBackupBytes;
        await using var stream = File.Create(destination);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var metadata = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(plan.Profile, ProfileJson));
            await AddAsync("profile/application.json", metadata, 420);
            await AddVariantAsync(pilot, "profile");
            foreach (var id in plan.Pairs)
                await AddVariantAsync(Path.Combine(HostPairMount, id), "pairs/" + id);
            var manifest = JsonSerializer.SerializeToUtf8Bytes(plan.Manifest with { Files = files.ToArray() }, BundleJson);
            if (manifest.Length > Math.Min(remaining, 4 * 1024 * 1024))
                throw new ArgumentException("Reduce the number of presets or files in the application.");
            await using var output = Entry("bundle.json").Open();
            await output.WriteAsync(manifest, token);

            ZipArchiveEntry Entry(string name)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                return entry;
            }

            async Task AddAsync(string name, Stream input, int mode, PackageArchive? package = null)
            {
                if (files.Count >= 9999 || input.Length > remaining)
                    throw new ArgumentException("Select fewer inputs. Bundles support 9,999 files and 2 GiB.");
                remaining -= input.Length;
                await using var output = Entry(name).Open();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var packageHash = package is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, token)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    packageHash?.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                }
                if (package is not null && Convert.ToBase64String(packageHash!.GetHashAndReset()) != package.Sha512)
                    throw new ArgumentException($"Restore the pinned package {package.Id} {package.Version} before exporting.");
                files.Add(new(name, Convert.ToHexStringLower(hash.GetHashAndReset()), mode));
            }

            async Task AddVariantAsync(string folder, string prefix)
            {
                async Task AddFileAsync(string relative, PackageArchive? package = null)
                {
                    var path = folder;
                    foreach (var part in ApplicationProfile.Relative(relative).Split('/'))
                    {
                        path = Path.Combine(path, part);
                        if (part.StartsWith('.') || part.Equals("cli", StringComparison.OrdinalIgnoreCase) ||
                            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                            throw new ArgumentException("Remove hidden files, symbolic links and planner binaries from build inputs.");
                    }
                    await using var input = File.OpenRead(path);
                    var mode = OperatingSystem.IsWindows() ? 420 : (int)File.GetUnixFileMode(path) & 511;
                    await AddAsync(prefix + "/" + relative, input, mode, package);
                }

                async Task AddTreeAsync(string relative)
                {
                    var directory = new DirectoryInfo(Path.Combine(folder, relative));
                    if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new ArgumentException("Choose a build context without symbolic links.");
                    foreach (var item in directory.EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
                    {
                        var child = relative + "/" + item.Name;
                        if (item is DirectoryInfo) await AddTreeAsync(child);
                        else await AddFileAsync(child);
                    }
                }

                if (new DirectoryInfo(folder).LinkTarget is not null) throw new InvalidDataException();
                if (prefix != "profile") await AddFileAsync("name");
                foreach (var key in CompositionDeclarations().Append("recipe")) await AddFileAsync(key + ".json");
                var recipe = DistributionFiles.ReadSnapshot<DistributionRecipe>(File.ReadAllBytes(Path.Combine(folder, "recipe.json"))).Model;
                var preset = PilotDocument("preset", folder)["targets"]!.AsArray();
                var inventory = PilotDocument("inventory", folder)["hosts"]!.AsArray();
                foreach (var target in recipe.Targets)
                {
                    var name = target.Name;
                    var feed = ApplicationProfile.Relative(target.PackageFeed);
                    if (!App.Targets.ContainsKey(name) || target.Context != name ||
                        !feed.StartsWith("archives/" + name + "/", StringComparison.Ordinal) ||
                        target.BaseLayout is not null && target.BaseLayout != "bases/" + name)
                        throw new ArgumentException("Check the application target paths.");
                    await AddTreeAsync(name);
                    if (target.BaseLayout is { } layout) await AddTreeAsync(layout);
                    var declaration = preset.Single(t => (string?)t!["id"] == name)!;
                    var host = inventory.Single(h => (string?)h!["id"] == (string?)declaration["host"])!;
                    var packages = declaration["packages"]!.Deserialize<PackageArchive[]>(Json)!
                        .Concat(host["available"]!.Deserialize<PackageArchive[]>(Json)!).Distinct();
                    foreach (var package in packages)
                    {
                        var file = new PackageSelection(package.Id, package.Version).FileName;
                        if (Path.GetFileName(file) != file) throw new InvalidDataException();
                        await AddFileAsync(feed + "/" + file, package);
                    }
                }
            }
        }
        if (stream.Length > MaxBackupBytes) throw new ArgumentException("The application ZIP exceeds 2 GiB.");
    }
}
