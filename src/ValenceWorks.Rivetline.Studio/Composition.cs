using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

// Authoring intent belongs to Studio. The distribution SDK only receives a normal recipe.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Composition(string Preset, bool IncludeReference, Dictionary<string, bool>? Features = null,
    bool? Package = null, bool? SettingOverride = null, string? Approval = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LocalPreset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalCapability[]? Capabilities = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalHostMapping? HostMapping = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HostPair = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Integrations? Integrations = null);
internal sealed record CompositionReview(string Digest, JsonNode Plan, Dictionary<string, string> Contexts,
    string[] AvailableFeatures, string[] AddedFeatures, string[] AddedDependencies, string[] RemovedFeatures,
    PackageArchive? AddOn, string? Mappings, Dictionary<string, TargetChanges> Changes, JsonNode? Requirements = null);
internal sealed record TargetChanges(string[] AddedFeatures, string[] AddedDependencies, string[] RemovedFeatures, string[] AddedPackages);

internal sealed partial class Workspace
{
    private readonly string planner = PlannerRoot(config);
    private string pilot => active.ProfileRoot;
    private bool PilotReady => application is not null && File.Exists(Path.Combine(planner, "cli", "keelchart.dll")) &&
        File.Exists(Path.Combine(planner, "revision")) &&
        (active.Bundle is null || active.Bundle.PlannerRevision == PlannerRevision);

    private static readonly JsonSerializerOptions ProfileJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string Fingerprint(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string[] Names(JsonNode array) => array.AsArray().Select(x => x!.GetValue<string>()).ToArray();

    private void ValidateComposition(Composition intent)
    {
        if (intent.Integrations is { } connections)
        {
            if (App.Integration is null) throw new ArgumentException("This profile does not support logical connections.");
            connections.Validate();
        }
        if (hostedWorkspace)
        {
            if (!PilotReady || intent.HostPair is not null || intent.Package is not null ||
                (active.Bundle is null && (intent.LocalPreset is not null || intent.HostMapping is not null ||
                    intent.Capabilities is not null || intent.Features is { Count: > 0 } || intent.SettingOverride is not null)))
                throw new ArgumentException("Choose the hosted foundation and its available capabilities.");
            CheckHostedProfile(FoundationRecipe);
        }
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
        if (intent.Preset != App.Preset || intent.Features?.Count > 128 ||
            intent.Features?.Keys.Any(k => string.IsNullOrWhiteSpace(k) || k.Length > 200) == true)
            throw new ArgumentException("Choose the installed preset and valid target feature names.");
    }

    private async Task<JsonNode> RunPlannerAsync(string folder, CancellationToken token, params string[] arguments)
    {
        var cache = IsCloudApplication && arguments is ["plan", _] ? reviewPackages?.Plans : null;
        var key = cache is null ? null : Cloud.ReviewPlans.Key(planner, folder, arguments[1], token);
        if (key is not null && cache!.Read(key) is { } hit)
        {
            timings?.ReusePlan();
            return hit;
        }
        using var measure = timings?.Planner.Start();
        // Only the operator-mounted CLI is executable. Browser input is passed as JSON data.
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Path.Combine(planner, "cli", "keelchart.dll") },
            WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new ArgumentException("Cannot start Keelchart.");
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
        {
            var failure = JsonNode.Parse(error)!;
            var message = (string)failure["message"]!;
            if ((string?)failure["code"] == "missing-feature-package")
                message = $"A required feature package is absent from the host plan. {message} Review the provider package on that host or remove the requesting feature.";
            throw new ArgumentException(message);
        }
        if (process.ExitCode != 0)
            throw new ArgumentException("Keelchart could not plan this recipe. Check the worker installation.");
        var result = JsonNode.Parse(output)!;
        if (key is not null) cache!.Remember(key, output);
        return result;
    }

    internal async Task<CompositionReview> ReviewCompositionAsync(Composition intent, CancellationToken token,
        string? buildInput = null, string? candidate = null)
    {
        ValidateComposition(intent);
        CheckReference(intent);
        if (!PilotReady)
            throw new ArgumentException("Install the application profile on the worker before reviewing this recipe.");
        var compositionRoot = candidate ?? CompositionDirectory(intent.HostPair);
        var scratch = Directory.CreateTempSubdirectory("rivetline-plan-");
        try
        {
            var input = buildInput ?? Path.Combine(scratch.FullName, "preview");
            var docs = Directory.CreateDirectory(Path.Combine(input, "composition")).FullName;
            var (plan, baseline, available, addon) = await PlanCompositionAsync(intent, docs, token, compositionRoot);

            var recipeBytes = await File.ReadAllBytesAsync(Path.Combine(compositionRoot, "recipe.json"), token);
            var recipe = DistributionFiles.ReadSnapshot<DistributionRecipe>(recipeBytes).Model;
            DistributionBuilder.ValidateRecipe(recipe);
            // Profiles predating application identity pinned their preset to the declared Git commit.
            var revision = recipe.Application?.Version ?? recipe.Source?.Revision;
            if (recipe.Targets.Count != plan["targets"]!.AsArray().Count || recipe.Targets.Count != App.Targets.Count ||
                revision is null || revision != (string?)plan["intent"]!["preset"]!["revision"])
                throw new ArgumentException("The application recipe and preset revisions differ.");
            var contexts = new Dictionary<string, string>();
            var targets = plan["targets"]!.AsArray().ToDictionary(t => (string)t!["id"]!);
            if (recipe.ApplicationProfile is not null && targets.Values.Any(t => (string?)t!["packageSource"] == "baked"))
                throw new ArgumentException("Baked targets cannot use an external assembly profile.");
            var original = baseline["targets"]!.AsArray().ToDictionary(t => (string)t!["id"]!);
            var changes = new Dictionary<string, TargetChanges>();
            foreach (var spec in recipe.Targets)
            {
                if (!targets.Remove(spec.Name, out var target))
                    throw new ArgumentException("The recipe and the reviewed targets differ.");
                var before = original[spec.Name]!;
                changes[spec.Name] = Changes(target!, before);
                // Keep the original secondary context bytes when a mapping adds nothing.
                var project = spec.Name == App.Primary || !JsonNode.DeepEquals(target, before);
                contexts[spec.Name] = await ProjectTargetAsync(target!, spec, input, scratch.FullName,
                    buildInput != null, project, intent, compositionRoot, token);
            }
            // A legacy or repackaged profile may have a different identity. Bind the installed
            // bundle to the reviewed build without rewriting the original profile or past locks.
            if (active.Bundle?.Summary is { } bundle)
            {
                var identity = new ApplicationIdentity(bundle.Id, bundle.Version);
                if (recipe.Application != identity)
                    recipeBytes = JsonSerializer.SerializeToUtf8Bytes(recipe with { Application = identity }, ProfileJson);
            }
            await File.WriteAllBytesAsync(Path.Combine(input, "recipe.json"), recipeBytes, token);
            Write(Path.Combine(docs, "plan.json"), plan);
            var approval = new { intent = intent with { Approval = null }, plan, contexts,
                recipe = Fingerprint(recipeBytes), planner = File.ReadAllText(Path.Combine(planner, "revision")) };
            var review = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(approval, Json));
            JsonNode? requirements = null;
            if (App.Integration is not null)
            {
                requirements = Read<JsonNode>(Path.Combine(docs, "requirements-review.json"));
                review = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(new { review, requirements }, Json));
            }
            Write(Path.Combine(docs, "review.json"), new { review, approval.intent, contexts, approval.recipe, approval.planner });
            var primary = changes[App.Primary];
            return new(review, plan, contexts, available, primary.AddedFeatures, primary.AddedDependencies,
                primary.RemovedFeatures, addon,
                intent.HostMapping is null ? null : File.ReadAllText(Path.Combine(docs, "mappings.json")), changes, requirements);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            throw new ArgumentException("Application inputs are unavailable or invalid. Check the worker’s Keelchart mount.", e);
        }
        finally
        {
            using var cleanup = timings?.Cleanup.Start();
            DistributionFiles.TryCleanup(() => scratch.Delete(true));
        }
    }

    private static TargetChanges Changes(JsonNode target, JsonNode before)
    {
        static IEnumerable<string> Ids(JsonNode items) => items.AsArray().Select(f => (string)f!["id"]!);
        var enabled = Names(target["enabled"]!);
        var original = Names(before["enabled"]!);
        return new(enabled.Except(original).ToArray(),
            Ids(target["closure"]!).Except(Ids(before["closure"]!)).Except(enabled).ToArray(),
            original.Except(enabled).ToArray(), Ids(target["packages"]!).Except(Ids(before["packages"]!)).ToArray());
    }

    private async Task CopyDeclarationsAsync(string docs, CancellationToken token, string? compositionRoot = null)
    {
        foreach (var file in CompositionDeclarations())
            await DistributionFiles.CopyAsync(Path.Combine(compositionRoot ?? pilot, file + ".json"), Path.Combine(docs, file + ".json"), token);
    }

    // Keep the original declarations separate from both resolved plans and any draft overrides.
    internal async Task<object> InspectCompositionAsync(string? hostPair, CancellationToken token)
    {
        if (!PilotReady)
            throw new ArgumentException("Install the application profile on the worker to inspect this preset.");
        var folder = Directory.CreateTempSubdirectory("rivetline-inspect-");
        try
        {
            await CopyDeclarationsAsync(folder.FullName, token, CompositionDirectory(hostPair));
            var baseline = await InvokePlannerAsync(folder.FullName, App.Baseline + ".json", token);
            var reference = await InvokePlannerAsync(folder.FullName, App.Reference + ".json", token);
            Task<string> Source(string name) => File.ReadAllTextAsync(Path.Combine(folder.FullName, name + ".json"), token);
            var hosts = JsonNode.Parse(await Source("inventory"))!["hosts"]!.AsArray();
            var host = hosts.Single(h => (string?)h!["id"] == (string?)Primary(baseline)["host"])!;
            return new { baseline, reference, hosts, features = host["features"], packages = host["available"], preset = await Source("preset"),
                catalog = await Source("catalog"), mappings = await Source("mappings") };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new ArgumentException("Unable to read the base declarations. Check the worker’s Keelchart mount.", e);
        }
        finally { DistributionFiles.TryCleanup(() => folder.Delete(true)); }
    }

    private async Task<(JsonNode Plan, JsonNode Baseline, string[] Available, PackageArchive? AddOn)> PlanCompositionAsync(
        Composition intent, string docs, CancellationToken token, string? compositionRoot = null)
    {
        compositionRoot ??= CompositionDirectory(intent.HostPair);
        await CopyDeclarationsAsync(docs, token, compositionRoot);
        JsonNode Document(string file) => JsonNode.Parse(File.ReadAllBytes(Path.Combine(docs, file + ".json")))!;
        var baseline = await InvokePlannerAsync(docs, App.Baseline + ".json", token);
        var stock = Primary(baseline);
        var inventory = Document("inventory");
        var host = inventory["hosts"]!.AsArray().Single(h => (string?)h!["id"] == (string?)stock["host"])!;
        // The legacy Advanced package switch follows the reference declaration.
        // Local mappings select their own add-ons independently.
        var addOns = Document("mappings")["rules"]!.AsArray().Where(r => (string?)r!["target"] == App.Primary)
            .SelectMany(r => r!["packages"]!.AsArray())
            .Select(p => p!.Deserialize<PackageArchive>(Json)!).Distinct().ToArray();
        var addon = addOns.Length == 1 ? addOns[0] : null;
        var request = Document(intent.IncludeReference ? App.Reference : App.Baseline);
        var mapped = Entries(intent).Select(c => c.Mapping).OfType<HostBinding>().ToArray();
        if (mapped.Any(m => m.Host != (string?)stock["host"] && (m.ReviewId.HasValue || m.GraphSha256 is not null)))
            throw new ArgumentException("Only the primary host can use a separate package review.");
        var reviews = mapped.Where(m => m.ReviewId.HasValue).Select(BoundReview).DistinctBy(r => r.Id).OrderBy(r => r.Id).ToArray();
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
            throw new ArgumentException("One of the selected features is unavailable on this target.");

        if (intent.Capabilities is { Length: > 0 } || intent.HostMapping is not null)
            await BindDeclarationsAsync(intent, inventory, baseline, docs, request, token);

        // Keelchart pilot-1 accepts exact packages on presets. Preserve the stock pin and
        // materialize a derived preset for an independently retained Advanced package.
        var retain = false;
        if (intent.Package is { } include)
        {
            if (addon is null) throw new ArgumentException("Reset the package override. The reference package changed.");
            Write(Path.Combine(docs, "intent.json"), request);
            var proposed = await InvokePlannerAsync(docs, "intent.json", token);
            var required = Primary(proposed)["packages"]!.AsArray().Any(p => (string?)p!["id"] == addon.Id);
            if (!include && required)
                throw new ArgumentException($"A selected contribution requires {addon.Id}. Reset its package override.");
            retain = include && !required;
        }
        if (retain)
        {
            var preset = Document("preset");
            Primary(preset)["packages"]!.AsArray().Add(JsonSerializer.SerializeToNode(addon, Json));
            File.Move(Path.Combine(docs, "preset.json"), Path.Combine(docs, "stock-preset.json"));
            Write(Path.Combine(docs, "preset.json"), preset);
            request["preset"]!["sha256"] = Fingerprint(File.ReadAllBytes(Path.Combine(docs, "preset.json")));
        }
        foreach (var (feature, selected) in edits.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            request[selected ? "enable" : "remove"]!.AsArray().Add(new { target = App.Primary, feature });
        if (intent.SettingOverride is { } value)
        {
            var setting = ReferenceSetting(compositionRoot)?.DeepClone() ?? throw new ArgumentException("No single reference setting to override.");
            setting["value"] = value;
            request["settings"]!.AsArray().Add(new { target = App.Primary, setting });
        }
        Write(Path.Combine(docs, "intent.json"), request);
        var plan = await InvokePlannerAsync(docs, "intent.json", token, intent.Integrations);
        var primary = Primary(plan);
        var original = baseline["targets"]!.AsArray();
        var targets = plan["targets"]!.AsArray();
        if (targets.Count != original.Count)
            throw new ArgumentException("The planned targets differ from the preset.");
        // The planner determines the exact package list. Keep archive identity,
        // manifest, context and hash validation on the same path as full restores.
        if (reviewPackages is not null && IsCloudApplication)
            await reviewPackages.EnsureAsync(pilot, targets.SelectMany(target =>
            {
                var feed = ApplicationProfile.Relative(TargetSpec((string)target!["id"]!).PackageFeed);
                return target["packages"]!.Deserialize<PackageArchive[]>(Json)!.Select(package => (feed, package));
            }), token);
        foreach (var (target, before) in targets.Zip(original))
        {
            var id = (string)target!["id"]!;
            if (id != (string?)before!["id"] || (string?)target["host"] != (string?)before["host"])
                throw new ArgumentException("The planned hosts differ from the preset.");
            ValidateManifestRules(target, intent, compositionRoot, token);
            if (id == App.Primary || JsonNode.DeepEquals(target, before)) continue;
            // Keep unselected targets byte-for-byte unchanged, even on profiles with multiple writable hosts.
            if (TargetOptions(id) is null || !Document("mappings")["rules"]!.AsArray().Any(rule =>
                (string?)rule!["target"] == id && (string?)rule["host"] == (string?)target["host"] &&
                Names(plan["contributions"]!).Contains((string?)rule["contribution"])))
                throw new ArgumentException($"No selected contribution maps to {id}.");
        }

        if (retain && addon is not null)
        {
            // Retaining the package explicitly also retains its mapped profile files.
            foreach (var asset in PilotDocument("mappings", compositionRoot)["rules"]!.AsArray().SelectMany(rule => rule!["assets"]!.AsArray()))
                if ((string?)asset!["packageId"] == addon.Id) primary["assets"]!.AsArray().Add(asset.DeepClone());
        }
        return (plan, baseline, available, addon);
    }

    // Every consumer, including capability preview and save, must check the final host selection.
    private void ValidateManifestRules(JsonNode target, Composition intent, string pair, CancellationToken token)
    {
        var key = (string)target["id"]!;
        if (key != App.Primary && App.AdditionalTargets?.ContainsKey(key) != true) return;
        // An alternate pair can use a different package directory from the mounted default.
        var feed = $"archives/{key}/{ApplicationProfile.Relative((string?)target["packageSource"])}";
        var packages = target["packages"]!.Deserialize<PackageArchive[]>(Json)!;
        var closure = target["closure"]!.AsArray();
        var providers = closure.Select(f => (string?)f!["packageId"]).OfType<string>().ToHashSet();
        var manifests = new Dictionary<string, DiscoveredFeature>();
        foreach (var package in packages.Where(p => providers.Contains(p.Id)))
        {
            token.ThrowIfCancellationRequested();
            var name = new PackageSelection(package.Id, package.Version).FileName;
            if (Path.GetFileName(name) != name) throw new ArgumentException("Invalid package identity.");
            var path = key == App.Primary ? ArchivePath(package, Entries(intent), pair, feed) : Path.Combine(pair, feed, name);
            if (ReviewHash(path) != "sha512:" + package.Sha512)
                throw new ArgumentException($"The pinned archive for {package.Id} has changed.");
            foreach (var feature in InspectArchive(package, path, options: TargetOptions(key)).Features)
                if (!manifests.TryAdd(feature.ManifestId, feature))
                    throw new ArgumentException($"Duplicate manifest ID {feature.ManifestId} on {key}. Select one package provider.");
        }
        FeatureDependencies.FromInventory(App.Targets[key], closure, manifests)
            .Validate(Names(target["enabled"]!), packages);
    }

    private async Task<string> ProjectTargetAsync(JsonNode target, TargetRecipe spec, string input,
        string scratch, bool stage, bool project, Composition intent, string pair, CancellationToken token)
    {
        var key = (string)target["id"]!;
        var source = ApplicationProfile.Relative((string?)target["packageSource"]);
        var baked = source == "baked" && spec.PackageFeed is null && spec.PackageInventory is null;
        var feed = baked ? "" : ApplicationProfile.Relative(spec.PackageFeed);
        var packagesMatch = baked
            ? spec.Packages is not { Count: > 0 } && spec.PackageSources is null && spec.NuGetConfig is null &&
                spec.Assembly is null && !spec.UseHostPackages &&
                target["packages"]!.AsArray().Count == 0 && target["assets"]!.AsArray().Count == 0
            : feed == $"archives/{key}/{source}" && spec.PackageInventory == $"{key}/{Path.GetDirectoryName(source)}/nuplane.lock.json";
        if (!packagesMatch || !App.Targets.ContainsKey(key) || spec.Name != key || spec.Platform != (string?)target["platform"] ||
            spec.BaseImage != (string?)target["baseImage"] || spec.Context != key || (spec.BaseLayout is not null && spec.BaseLayout != "bases/" + key))
            throw new ArgumentException("The recipe does not match the reviewed platform and inputs.");
        var context = Path.Combine(input, key);
        string hash;
        using (timings?.Context.Start())
            hash = await DistributionFiles.SnapshotAsync(Path.Combine(pair, key), context, token);
        if (hash != "sha256:" + (string?)target["baselineContextSha256"])
            throw new ArgumentException($"The {key} context changed. Restore the pinned application inputs.");
        var packages = target["packages"]!.Deserialize<PackageArchive[]>(Json)!;
        if (stage) Directory.CreateDirectory(Path.Combine(input, feed));
        foreach (var package in packages)
        {
            token.ThrowIfCancellationRequested();
            var name = new PackageSelection(package.Id, package.Version).FileName;
            if (Path.GetFileName(name) != name) throw new ArgumentException("Invalid package identity.");
            var path = key == App.Primary ? ArchivePath(package, Entries(intent), pair, feed) : Path.Combine(pair, feed, name);
            if (stage)
            {
                var dest = Path.Combine(input, feed, name);
                await DistributionFiles.CopyAsync(path, dest, token);
                path = dest;
            }
            if (ReviewHash(path) != "sha512:" + package.Sha512)
                throw new ArgumentException($"The pinned archive for {package.Id} has changed.");
        }
        var pin = spec.BaseImage.Split("@sha256:");
        if (pin is not [_, { Length: 64 } digest] || !digest.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("Invalid application base image pin.");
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
        if (project)
        {
            using var measure = timings?.Context.Start();
            ProjectProfile(context, pair, feed, stage, target, packages, intent, key == App.Primary ? App.PrimaryTarget : TargetOptions(key));
            hash = await DistributionFiles.SnapshotAsync(context, Path.Combine(scratch, "checked-" + key), token);
        }
        return hash;
    }

    internal static void ProjectFeatureMap(JsonObject features, JsonNode target)
    {
        // CShells trims names. Write through the original key so an edit cannot create another entry.
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, _) in features)
            if (!keys.TryAdd(key.Trim(), key))
                throw new ArgumentException("The host feature map contains duplicate feature names.");
        string Authored(string name) => keys.GetValueOrDefault(name, name);

        foreach (var name in Names(target["disabled"]!)) features[Authored(name)] = false;
        foreach (var name in Names(target["enabled"]!))
        {
            var key = Authored(name);
            if (features[key] is null || features[key] is JsonValue flag && bool.TryParse(flag.ToString(), out var enabled) && !enabled)
                features[key] = new JsonObject();
        }
        foreach (var edit in target["settings"]!.AsArray())
        {
            var key = Authored((string)edit!["feature"]!);
            if (features[key] is JsonValue) features[key] = new JsonObject();
            features[key]![(string)edit["name"]!] = (bool)edit["value"]!;
        }
    }

    private void ProjectProfile(string context, string compositionRoot, string feed, bool staged, JsonNode target,
        PackageArchive[] packages, Composition intent, AdditionalTarget? options)
    {
        const string epoch = "1970-01-01T00:00:00Z";
        void Profile(string path, object value) => File.WriteAllText(Path.Combine(context, path),
            JsonSerializer.Serialize(value, ProfileJson) + "\n");
        var shell = JsonNode.Parse(File.ReadAllBytes(Path.Combine(context, "shells.json")))!;
        var features = shell["CShells"]?["Shells"]?[options?.Shell ?? "default"]?["Features"] as JsonObject
            ?? throw new ArgumentException($"Missing the configured feature list for {target["id"]}.");
        ProjectFeatureMap(features, target);
        Profile("shells.json", shell);
        if (feed.Length == 0) return; // Packages and inventory are already pinned by the base image.
        foreach (var asset in target["assets"]!.AsArray())
        {
            if (options is not null) throw new ArgumentException("This host cannot copy separate assembly assets. Include the package instead.");
            var package = packages.Single(p => p.Id == (string?)asset!["packageId"]);
            using var zip = ZipFile.OpenRead(staged
                ? Path.Combine(Path.GetDirectoryName(context)!, feed, new PackageSelection(package.Id, package.Version).FileName)
                : ArchivePath(package, Entries(intent), compositionRoot, feed));
            var destination = (string)asset!["destination"]!;
            if (destination != App.AssetDirectory + "/" + Path.GetFileName(destination))
                throw new ArgumentException("Unsupported application asset path.");
            var path = Path.Combine(context, destination);
            var entry = zip.GetEntry((string)asset["entry"]!) ?? throw new ArgumentException("Missing package assembly.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            if (Fingerprint(File.ReadAllBytes(path)) != (string?)asset["sha256"])
                throw new ArgumentException("The assembly does not match its pin.");
        }
        var ordered = packages.OrderBy(p => p.Id.ToLowerInvariant() + "/", StringComparer.Ordinal);
        var source = (string)target["packageSource"]!;
        var directory = Path.GetDirectoryName(source)!;
        var feedName = options?.FeedName ?? Path.GetFileName(source);
        Directory.CreateDirectory(Path.Combine(context, directory));
        Profile(Path.Combine(directory, "nuplane.lock.json"), new { schemaVersion = "2.0", generatedAt = epoch, packages = ordered.Select(p =>
            new { p.Id, p.Version, feed = feedName, hash = "sha512:" + p.Sha512, timestamp = epoch }) });
        Profile(Path.Combine(directory, options?.DesiredFile ?? "profile-desired.json"), new { schemaVersion = "1.0", generatedAtUtc = epoch, packages = ordered.Select(p =>
            new { p.Id, p.Version, sourceHint = feedName }) });
    }
}
