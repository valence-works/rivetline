using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

// Authoring intent belongs to Studio. The distribution SDK only receives a normal paired recipe.
internal sealed record Composition(string Preset, bool Scheduling, Dictionary<string, bool>? Features = null,
    bool? Package = null, bool? PreparedStarts = null, string? Approval = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LocalPreset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalCapability[]? Capabilities = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalHostMapping? HostMapping = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HostPair = null);
internal sealed record CompositionReview(string Digest, JsonNode Plan, Dictionary<string, string> Contexts,
    string[] AvailableFeatures, string[] AddedFeatures, string[] AddedDependencies, string[] RemovedFeatures,
    PackageArchive? AddOn, string? Mappings);

internal sealed partial class Workspace
{
    private const string ServerFeed = "archives/server/app/profile-packages";
    private const string PreparedStartsOwner = "WorkflowsRuntimeKernelOptionalHttpHosting";
    private readonly string pilot = Path.GetFullPath(config["RIVETLINE_KEELCHART"] ?? "/keelchart");
    private bool PilotReady => File.Exists(Path.Combine(pilot, "cli", "keelchart.dll")) &&
        File.Exists(Path.Combine(pilot, "revision"));

    private static readonly JsonSerializerOptions ProfileJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string Fingerprint(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string[] Names(JsonNode array) => array.AsArray().Select(x => x!.GetValue<string>()).ToArray();

    private static void ValidateComposition(Composition intent)
    {
        if (intent.HostPair is { } pair)
        {
            CheckPairId(pair);
            if (intent.HostMapping is not null || intent.Capabilities is { Length: > 0 })
                throw new ArgumentException("This host pair uses the ACS mappings reviewed with it.");
        }
        if (intent.HostMapping is { } mapping) CheckMapping(mapping);
        foreach (var item in intent.Capabilities ?? []) CheckCapability(item);
        if (intent.Capabilities is { } selected && selected.Select(c => c.Id).Distinct().Count() != selected.Length)
            throw new ArgumentException("Select only one version of each local capability.");
        if (intent.Preset != "elsa-core" || intent.Features?.Count > 128 ||
            intent.Features?.Keys.Any(k => string.IsNullOrWhiteSpace(k) || k.Length > 200) == true)
            throw new ArgumentException("Choose Elsa Core and valid Server feature names.");
    }

    private async Task<JsonNode> InvokePlannerAsync(string folder, string intent, CancellationToken token)
    {
        // Only the operator-mounted CLI is executable. Browser input is passed as JSON data.
        using var process = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Path.Combine(pilot, "cli", "keelchart.dll"), "plan", intent },
            WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        }) ?? throw new ArgumentException("Cannot start Keelchart.");
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode == 2)
            throw new ArgumentException(JsonNode.Parse(error)!["message"]!.GetValue<string>());
        if (process.ExitCode != 0)
            throw new ArgumentException("Keelchart could not plan this recipe. Check the worker installation.");
        return JsonNode.Parse(output)!;
    }

    internal async Task<CompositionReview> ReviewCompositionAsync(Composition intent, CancellationToken token,
        string? buildInput = null, string? candidate = null)
    {
        ValidateComposition(intent);
        CheckReference(intent);
        if (!PilotReady)
            throw new ArgumentException("Install the Core pilot on the worker before reviewing this recipe.");
        var pair = candidate ?? CompositionDirectory(intent.HostPair);
        var scratch = Directory.CreateTempSubdirectory("rivetline-core-");
        try
        {
            var input = buildInput ?? Path.Combine(scratch.FullName, "preview");
            var docs = Directory.CreateDirectory(Path.Combine(input, "composition")).FullName;
            var (plan, stock, available, addon) = await PlanCoreAsync(intent, docs, token, pair);
            var server = plan["targets"]![0]!;
            var studio = plan["targets"]![1]!;
            var recipeBytes = await File.ReadAllBytesAsync(Path.Combine(pair, "recipe.json"), token);
            var recipe = DistributionFiles.ReadSnapshot<DistributionRecipe>(recipeBytes).Model;
            if (recipe.Targets.Count != 2 || recipe.Source.Revision != (string?)plan["intent"]!["preset"]!["revision"])
                throw new ArgumentException("The Core recipe and preset revisions differ.");
            var contexts = new Dictionary<string, string>();
            foreach (var (target, spec) in new[] { server, studio }.Zip(recipe.Targets))
                contexts[spec.Name] = await ProjectTargetAsync(target, spec, input, scratch.FullName, buildInput != null, intent, pair, token);
            await File.WriteAllBytesAsync(Path.Combine(input, "recipe.json"), recipeBytes, token);
            Write(Path.Combine(docs, "plan.json"), plan);
            var approval = new { intent = intent with { Approval = null }, plan, contexts,
                recipe = Fingerprint(recipeBytes), planner = File.ReadAllText(Path.Combine(pilot, "revision")) };
            var review = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(approval, Json));
            Write(Path.Combine(docs, "review.json"), new { review, approval.intent, contexts, approval.recipe, approval.planner });
            var enabled = Names(server["enabled"]!);
            var original = Names(stock["enabled"]!);
            var before = stock["closure"]!.AsArray().Select(f => (string)f!["id"]!).ToArray();
            return new(review, plan, contexts, available, enabled.Except(original).ToArray(),
                server["closure"]!.AsArray().Select(f => (string)f!["id"]!).Except(before).Except(enabled).ToArray(),
                original.Except(enabled).ToArray(), addon,
                intent.HostMapping is null ? null : File.ReadAllText(Path.Combine(docs, "mappings.json")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            throw new ArgumentException("Core inputs are unavailable or invalid. Check the worker’s Keelchart mount.", e);
        }
        finally { DistributionFiles.TryCleanup(() => scratch.Delete(true)); }
    }

    private async Task CopyDeclarationsAsync(string pair, string docs, CancellationToken token)
    {
        foreach (var file in PairDeclarations)
            await DistributionFiles.CopyAsync(Path.Combine(pair, file + ".json"), Path.Combine(docs, file + ".json"), token);
    }

    // Keep the original declarations separate from both resolved plans and any draft overrides.
    internal async Task<object> InspectCoreAsync(string? hostPair, CancellationToken token)
    {
        if (!PilotReady)
            throw new ArgumentException("Install the Core pilot on the worker to inspect this preset.");
        var pair = CompositionDirectory(hostPair);
        var folder = Directory.CreateTempSubdirectory("rivetline-inspect-");
        try
        {
            await CopyDeclarationsAsync(pair, folder.FullName, token);
            var core = await InvokePlannerAsync(folder.FullName, "core.json", token);
            var scheduling = await InvokePlannerAsync(folder.FullName, "scheduling.json", token);
            Task<string> Source(string name) => File.ReadAllTextAsync(Path.Combine(folder.FullName, name + ".json"), token);
            var host = JsonNode.Parse(await Source("inventory"))!["hosts"]!.AsArray()
                .Single(h => (string?)h!["id"] == (string?)core["targets"]![0]!["host"])!;
            return new { core, scheduling, features = host["features"], packages = host["available"], preset = await Source("preset"),
                catalog = await Source("catalog"), mappings = await Source("mappings") };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new ArgumentException("Unable to read the Core declarations. Check the worker’s Keelchart mount.", e);
        }
        finally { DistributionFiles.TryCleanup(() => folder.Delete(true)); }
    }

    private async Task<(JsonNode Plan, JsonNode Stock, string[] Available, PackageArchive? AddOn)> PlanCoreAsync(
        Composition intent, string docs, CancellationToken token, string? pair = null)
    {
        pair ??= CompositionDirectory(intent.HostPair);
        await CopyDeclarationsAsync(pair, docs, token);
        JsonNode Document(string file) => JsonNode.Parse(File.ReadAllBytes(Path.Combine(docs, file + ".json")))!;
        var baseline = await InvokePlannerAsync(docs, "core.json", token);
        var stock = baseline["targets"]![0]!;
        var inventory = Document("inventory");
        var host = inventory["hosts"]!.AsArray().Single(h => (string?)h!["id"] == (string?)stock["host"])!;
        // The legacy Advanced package switch follows the reference declaration.
        // Local mappings select their own add-ons independently.
        var addOns = Document("mappings")["rules"]!.AsArray().SelectMany(r => r!["packages"]!.AsArray())
            .Select(p => p!.Deserialize<PackageArchive>(Json)!).Distinct().ToArray();
        var addon = addOns.Length == 1 ? addOns[0] : null;
        var request = Document(intent.Scheduling ? "scheduling" : "core");
        var reviews = Entries(intent).Select(c => c.Mapping).OfType<CoreBinding>()
            .Where(m => m.ReviewId.HasValue).Select(BoundReview).DistinctBy(r => r.Id).OrderBy(r => r.Id).ToArray();
        if (reviews.Length > 0)
        {
            foreach (var review in reviews) ExtendInventory(host, review);
            var file = Path.Combine(docs, "inventory.json");
            File.Move(file, Path.Combine(docs, "stock-inventory.json"));
            inventory["revision"] = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(inventory, Json));
            Write(file, inventory);
            request["inventory"]!["revision"] = inventory["revision"]!.DeepClone();
            request["inventory"]!["sha256"] = Fingerprint(File.ReadAllBytes(file));
        }
        var available = host["features"]!.AsArray().Select(f => (string)f!["id"]!).ToArray();
        var edits = intent.Features ?? [];
        if (edits.Keys.Except(available).Any())
            throw new ArgumentException("One of the selected features is unavailable on this Server.");

        if (intent.Capabilities is { Length: > 0 } || intent.HostMapping is not null)
            BindDeclarations(intent, host, docs, request);


        // Keelchart pilot-1 accepts exact packages on presets. Preserve the stock pin and
        // materialize a derived preset for an independently retained Advanced package.
        var retain = false;
        if (intent.Package is { } include)
        {
            if (addon is null) throw new ArgumentException("Reset the package override. The reference package changed.");
            Write(Path.Combine(docs, "intent.json"), request);
            var proposed = await InvokePlannerAsync(docs, "intent.json", token);
            var required = proposed["targets"]![0]!["packages"]!.AsArray().Any(p => (string?)p!["id"] == addon.Id);
            if (!include && required)
                throw new ArgumentException($"A selected contribution requires {addon.Id}. Reset its package override.");
            retain = include && !required;
        }
        if (retain)
        {
            var preset = Document("preset");
            preset["targets"]![0]!["packages"]!.AsArray().Add(JsonSerializer.SerializeToNode(addon, Json));
            File.Move(Path.Combine(docs, "preset.json"), Path.Combine(docs, "stock-preset.json"));
            Write(Path.Combine(docs, "preset.json"), preset);
            request["preset"]!["sha256"] = Fingerprint(File.ReadAllBytes(Path.Combine(docs, "preset.json")));
        }
        foreach (var (feature, selected) in edits.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            request[selected ? "enable" : "remove"]!.AsArray().Add(new { target = "server", feature });
        if (intent.PreparedStarts is { } prepared)
            request["settings"]!.AsArray().Add(new { target = "server", setting = new {
                feature = PreparedStartsOwner, name = "PreparedStandaloneStarts", value = prepared } });
        Write(Path.Combine(docs, "intent.json"), request);
        var plan = await InvokePlannerAsync(docs, "intent.json", token);
        var server = plan["targets"]![0]!;
        var studio = plan["targets"]![1]!;
        if ((string?)server["id"] != "server" || !JsonNode.DeepEquals(studio, baseline["targets"]![1]) ||
            plan["targets"]!.AsArray().Count != 2 || (string?)studio["id"] != "studio")
            throw new ArgumentException("The Core pilot must preserve the paired Elsa Studio target.");

        if (retain && addon is not null)
        {
            // Retaining the package explicitly also retains its mapped profile files.
            foreach (var asset in PilotDocument("mappings", pair)["rules"]!.AsArray().SelectMany(rule => rule!["assets"]!.AsArray()))
                if ((string?)asset!["packageId"] == addon.Id) server["assets"]!.AsArray().Add(asset.DeepClone());
        }
        return (plan, stock, available, addon);
    }

    private async Task<string> ProjectTargetAsync(JsonNode target, TargetRecipe spec, string input,
        string scratch, bool stage, Composition intent, string pair, CancellationToken token)
    {
        var key = (string)target["id"]!;
        var profile = key == "server" ? "app" : "profile";
        var feed = key == "server" ? ServerFeed : "archives/studio/profile/packages";
        if (spec.Name != key || spec.Platform != (string?)target["platform"] ||
            spec.BaseImage != (string?)target["baseImage"] || spec.Context != key || (spec.BaseLayout is not null && spec.BaseLayout != "bases/" + key) ||
            spec.PackageFeed != feed || spec.PackageInventory != $"{key}/{profile}/nuplane.lock.json")
            throw new ArgumentException("The paired recipe does not match the reviewed platform and inputs.");
        var context = Path.Combine(input, key);
        var hash = await DistributionFiles.SnapshotAsync(Path.Combine(pair, key), context, token);
        if (hash != "sha256:" + (string?)target["baselineContextSha256"])
            throw new ArgumentException($"The {key} context changed. Restore the pinned Core inputs.");
        var packages = target["packages"]!.Deserialize<PackageArchive[]>(Json)!;
        foreach (var package in packages)
        {
            token.ThrowIfCancellationRequested();
            var name = new PackageSelection(package.Id, package.Version).FileName;
            if (Path.GetFileName(name) != name) throw new ArgumentException("Invalid package identity.");
            var path = key == "server" ? ArchivePath(package, Entries(intent), pair) : Path.Combine(pair, feed, name);
            if (stage)
            {
                var dest = Path.Combine(Directory.CreateDirectory(Path.Combine(input, feed)).FullName, name);
                await DistributionFiles.CopyAsync(path, dest, token);
                path = dest;
            }
            if (HashPackage(path) != "sha512:" + package.Sha512)
                throw new ArgumentException($"The pinned archive for {package.Id} has changed.");
        }
        var digest = spec.BaseImage.Split("@sha256:").Last();
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("Invalid Core base image pin.");
        if (spec.BaseLayout is { } relativeLayout)
        {
            var layout = Path.Combine(pair, relativeLayout);
            if (stage)
            {
                var copy = Path.Combine(input, relativeLayout);
                await DistributionFiles.SnapshotAsync(layout, copy, token);
                layout = copy;
            }
            if (await DistributionFiles.HashAsync(Path.Combine(layout, "blobs/sha256", digest), token) != "sha256:" + digest)
                throw new ArgumentException($"The {key} base index changed.");
        }
        if (key == "server")
        {
            ProjectCore(context, stage ? Path.Combine(input, feed) : null, target, packages, intent, pair);
            hash = await DistributionFiles.SnapshotAsync(context, Path.Combine(scratch, "checked"), token);
        }
        return hash;
    }

    private void ProjectCore(string context, string? feed, JsonNode target, PackageArchive[] packages, Composition intent, string pair)
    {
        const string epoch = "1970-01-01T00:00:00Z";
        void Profile(string path, object value) => File.WriteAllText(Path.Combine(context, path),
            JsonSerializer.Serialize(value, ProfileJson) + "\n");
        var shell = JsonNode.Parse(File.ReadAllBytes(Path.Combine(context, "shells.json")))!;
        var features = shell["CShells"]!["Shells"]!["default"]!["Features"]!;
        foreach (var key in Names(target["disabled"]!)) features[key] = false;
        foreach (var key in Names(target["enabled"]!))
            if (features[key] == null || features[key]!.GetValueKind() == JsonValueKind.False)
                features[key] = new JsonObject();
        foreach (var edit in target["settings"]!.AsArray())
            features[(string)edit!["feature"]!]![(string)edit["name"]!] = (bool)edit["value"]!;
        Profile("shells.json", shell);
        foreach (var asset in target["assets"]!.AsArray())
        {
            var package = packages.Single(p => p.Id == (string?)asset!["packageId"]);
            using var zip = ZipFile.OpenRead(feed is null ? ArchivePath(package, Entries(intent), pair) : Path.Combine(feed, new PackageSelection(package.Id, package.Version).FileName));
            var destination = (string)asset!["destination"]!;
            if (destination != "app/profile-activities/" + Path.GetFileName(destination))
                throw new ArgumentException("Unsupported Core activity path.");
            var path = Path.Combine(context, destination);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var entry = zip.GetEntry((string)asset["entry"]!) ?? throw new ArgumentException("Missing activity assembly.");
            entry.ExtractToFile(path);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            if (Fingerprint(File.ReadAllBytes(path)) != (string?)asset["sha256"])
                throw new ArgumentException("The activity does not match its pin.");
        }
        var ordered = packages.OrderBy(p => p.Id.ToLowerInvariant() + "/", StringComparer.Ordinal);
        Profile("app/nuplane.lock.json", new { schemaVersion = "2.0", generatedAt = epoch, packages = ordered.Select(p =>
            new { p.Id, p.Version, feed = "profile-packages", hash = "sha512:" + p.Sha512, timestamp = epoch }) });
        Profile("app/profile-desired.json", new { schemaVersion = "1.0", generatedAtUtc = epoch, packages = ordered.Select(p =>
            new { p.Id, p.Version, sourceHint = "profile-packages" }) });
    }
}
