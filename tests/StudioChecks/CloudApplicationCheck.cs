using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using ValenceWorks.Rivetline.Studio;
using ValenceWorks.Rivetline.Studio.Cloud;
using ValenceWorks.Rivetline.Studio.Hosting;

internal static class CloudApplicationCheck
{
    internal sealed record Publisher(string Archive, Guid Application, Guid Target, Guid Recipe, Composition Intent, string Digest, string Review);

    internal static string? ConfigureProfile(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        config["Cloud:ApplicationLibrary"] = "true";
        var profile = Environment.GetEnvironmentVariable("RIVETLINE_CHECK_PROFILE");
        if (!string.IsNullOrEmpty(profile))
        {
            config["Cloud:ApplicationProfile"] = Path.GetFullPath(profile);
            using var recipe = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(profile, "recipe.json")));
            var index = 0;
            foreach (var target in recipe.RootElement.GetProperty("targets").EnumerateArray())
                config["Cloud:ApprovedBaseImages:" + index++] = target.GetProperty("baseImage").GetString();
        }
        return profile;
    }

    internal static async Task<Publisher?> RunAsync(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var profile = ConfigureProfile(builder);
        await using var app = StudioHosting.Build(builder);
        var access = app.Services.GetRequiredService<CloudWorkspaceAccess>();
        var workspace = Guid.NewGuid();
        Workspace Open(Guid? key = null) => access.Open(workspace, null, true, key?.ToString() ?? "generic");
        Workspace Designer() => Open().Designer();
        Reject(() => access.Open(workspace, null).Designer());
        Reject(() => access.Open(workspace, null, true, "draft"));
        Check(Document(access.Open(workspace, null).Settings).GetProperty("application").ValueKind == JsonValueKind.Null);
        var host = new DesignedHost("api", "API", Workspace.BaseImage, new("orders.api", "default", "baked", "profile-desired.json"),
            "app/profile", "app/profile", ["Orders"], Guid.Empty, []);
        var definition = new SaveHost("Orders API", "linux/amd64", host, "package.json", null);
        Reject(() => Open().SaveDefinition(null, definition with { Platform = "linux/arm64" }));
        Reject(() => Open().SaveDefinition(null, definition with { Host = host with { Image = Workspace.BaseImage.Replace("ghcr.io", "example.org") } }));
        Open().SaveDefinition(null, definition);
        Check(Open().SavedHosts().Length == 1 && access.Open(Guid.NewGuid(), null).SavedHosts().Length == 0);
        Console.WriteLine("Passed Cloud host policy, owner and workspace boundaries.");
        CheckUpgradeReferences();
        if (string.IsNullOrEmpty(profile)) return null;
        Check(Document(access.Open(workspace, null, application: "foundation").Settings).GetProperty("application").ValueKind == JsonValueKind.Object);

        Publisher? fixture = null;
        if (Environment.GetEnvironmentVariable("RIVETLINE_CHECK_CATALOG") is { Length: > 0 } initial &&
            Environment.GetEnvironmentVariable("RIVETLINE_CHECK_UPGRADE") is { Length: > 0 } next)
            fixture = await CheckUpgradeAsync(access, initial, next, config["Cloud:WorkspaceRoot"]!);

        var root = Directory.CreateTempSubdirectory("cloud-library-");
        try
        {
            async Task<Guid> Publish(string id, string version, Guid? previous = null, string? name = null)
            {
                var custom = new CustomApplication(null, "package.json", "api", [host]);
                var discovery = await Designer().DiscoverHostsAsync(new("", "linux/amd64", [], [], "", custom), default);
                var selection = Document(discovery).GetProperty("selection").Deserialize<HostSelection>(JsonSerializerOptions.Web)!;
                var design = new ApplicationDesign(selection, id, name ?? id, version, "Base", "Full", "Orders", "",
                    [new("List", "api", ["Orders"], [], [])], "Base", "Full", false, new() { ["api"] = [] });
                var exported = Document(await Designer().DesignCloudApplicationAsync(design, default)).GetProperty("id").GetGuid();
                var preview = Document(await Designer().ReviewCloudExportAsync(exported, default));
                var confirmation = preview.GetProperty("confirmation").Deserialize<BundleConfirmation>(JsonSerializerOptions.Web)!;
                Check(confirmation.Previous == previous);
                if (previous is { } original)
                {
                    var comparison = Document(Designer().CompareCatalog(confirmation.Review));
                    var previousVersion = Open().Applications().Single(item => item.Key == original).Summary.Version;
                    Check(comparison.GetProperty("before").GetProperty("summary").GetProperty("version").GetString() == previousVersion);
                    Check(comparison.GetProperty("after").GetProperty("summary").GetProperty("version").GetString() == version);
                    Check(Open().CatalogInputs(original).Single().Id == "api");
                    Reject(() => Designer().CompareCatalog(Guid.NewGuid()));
                    Reject(() => access.Open(workspace, null).CatalogInputs(original));
                    Reject(() => access.Open(Guid.NewGuid(), null, true).CatalogInputs(original));
                    Reject(() => Designer().FinishApplicationAsync(confirmation with { Previous = null }, true, default).GetAwaiter().GetResult());
                }
                Reject(() => Designer().FinishApplicationAsync(confirmation with { Review = Guid.NewGuid() }, true, default).GetAwaiter().GetResult());
                var key = Document(await Designer().FinishApplicationAsync(confirmation, true, default)).GetProperty("key").GetGuid();
                Check(Open().EditApplication(key).Id == id);
                return key;
            }
            var first = await Publish("orders", "1.0.0");
            var catalog = Path.Combine(config["Cloud:WorkspaceRoot"]!, workspace.ToString("N"), "catalog");
            var exported = Path.Combine(catalog, "applications", first.ToString("N"), "application", "bundle.zip");
            var recipient = Guid.NewGuid();
            Workspace Recipient() => access.Open(recipient, null, true).Designer();
            // The archive is portable. The unpublished editor state and workspace identities stay behind.
            await using (var stream = File.OpenRead(exported))
            {
                var response = await Recipient().ReviewApplicationAsync(stream, default);
                var confirmed = Document(response).GetProperty("confirmation").Deserialize<BundleConfirmation>(JsonSerializerOptions.Web)!;
                await Recipient().FinishApplicationAsync(confirmed, true, default);
                var imported = access.Open(recipient, null).Applications().Single();
                Check(!imported.Editable && imported.Summary.Id == "orders");
                Check(access.Open(recipient, null, application: imported.Key.ToString()).App.Preset == Open(first).App.Preset);
            }

            // A correctly re-hashed ZIP still has to meet hosted build policy.
            var changed = Path.Combine(root.FullName, "changed.zip");
            File.Copy(exported, changed);
            using (var zip = ZipFile.Open(changed, ZipArchiveMode.Update))
            {
                var entry = zip.GetEntry("profile/api/Dockerfile")!;
                using (var file = entry.Open())
                {
                    file.Seek(0, SeekOrigin.End);
                    file.Write("# different convention"u8);
                }
                string hash;
                using (var file = entry.Open()) hash = Convert.ToHexStringLower(SHA256.HashData(file));
                using var manifest = zip.GetEntry("bundle.json")!.Open();
                var json = JsonNode.Parse(manifest)!;
                json["files"]!.AsArray().Single(f => (string?)f!["path"] == entry.FullName)!["sha256"] = hash;
                manifest.SetLength(0);
                manifest.Position = 0;
                JsonSerializer.Serialize(manifest, json);
            }
            await using (var stream = File.OpenRead(changed))
            {
                try
                {
                    await access.Open(Guid.NewGuid(), null, true).Designer().ReviewApplicationAsync(stream, default);
                    throw new InvalidOperationException("The cloud accepted a non-generated build file.");
                }
                catch (ArgumentException error) when (error.Message.StartsWith("Cloud accepts Designer", StringComparison.Ordinal)) { }
            }
            var second = await Publish("billing", "1.0.0");
            var third = await Publish("orders", "1.0.1", first);
            Check(Open().Applications().Length == 3 && Open(first).App.Preset != Open(second).App.Preset);
            Reject(() => access.Open(Guid.NewGuid(), null, true, first.ToString()));
            var intent = new Composition(Open(first).App.Preset, true, []);
            var review = await Open(first).ReviewCompositionAsync(intent, default);
            var saved = Open(first).Create(new("All orders", "linux/amd64", false, Composition: intent with { Approval = review.Digest }));
            Check(Open(second).Editions().Count == 0 && Open(third).Editions().Count == 0 && Open().Editions().Count == 0);
            Check(Open(first).UpgradeDestinations().Single().Key == third);
            var member = access.Open(workspace, null, false, first.ToString());
            Check(member.UpgradeDestinations().Length == 0);
            Reject(() => member.ReviewUpgradeAsync(saved.Id, third, default).GetAwaiter().GetResult());
            Reject(() => Open(first).ReviewUpgradeAsync(saved.Id, second, default).GetAwaiter().GetResult());
            var comparison = await Open(first).ReviewUpgradeAsync(saved.Id, third, default);
            Check(comparison.After.Hosts.Single().Id == "api");
            var copy = await Open(first).SaveUpgradeAsync(saved.Id, third, new(saved.Name, comparison.Review), default);
            Check(copy.Composition is { IncludeReference: true, Approval: null } && Open(third).GetEdition(copy.Id).Name == saved.Name);
            Check(Open(first).GetEdition(saved.Id).Composition!.Approval == review.Digest);
            Reject(() => Open(first).SaveUpgradeAsync(saved.Id, third, new(saved.Name, comparison.Review), default).GetAwaiter().GetResult());
            Check(Open(third).Editions().Count == 1);
            // The suggested version must not depend on alphabetical application names.
            var newest = await Publish("orders", "1.1.0", third, "Warehouse orders");
            Check(Open(first).UpgradeDestinations().Select(item => item.Key).SequenceEqual([newest, third]));
            Open().ArchiveApplication(newest, true);
            Check(Open(first).UpgradeDestinations().Single().Key == third);
            Open().ArchiveApplication(first, true);
            Reject(() => Open(first));
            Reject(() => Open().CatalogInputs(first));
            Open().ArchiveApplication(first, false);
            // Cloud restores the same catalog at a fresh absolute path on every request.
            var snapshot = Path.Combine(root.FullName, "catalog.zip");
            var relocated = Path.Combine(root.FullName, "restored");
            ZipFile.CreateFromDirectory(catalog, snapshot);
            ZipFile.ExtractToDirectory(snapshot, relocated);
            var active = access.Open(workspace, relocated, application: first.ToString());
            var build = new StudioBuild(Guid.NewGuid(), active.HostedBuildEdition(saved.Id), DateTimeOffset.UtcNow, BuildStatus.Queued);
            var input = Path.Combine(root.FullName, "input.zip");
            var approved = await active.StageHostedInputAsync(build, review.Digest, input, default);
            Console.WriteLine("Passed Cloud application creation, isolation, versions, archive/restore and approved staging.");
            if (Environment.GetEnvironmentVariable("RIVETLINE_CHECK_PROFILE_BUILD") == "1")
            {
                var output = await CloudBuildTask.BuildArchiveAsync(input, root.FullName, default);
                using var zip = ZipFile.OpenRead(output);
                var receipt = await HostedArtifacts.ValidateAsync(zip, build with { HostedInput = approved }, default);
                Console.WriteLine("Verified custom host OCI " + receipt.Targets.Single().Archive);
            }
        }
        finally { root.Delete(true); }
        return fixture;
    }

    private static void CheckUpgradeReferences()
    {
        var selected = new Composition("base", true);
        var original = (Id: "catalog/capability", Title: "Scheduling");
        var reordered = (original.Id, "Reports");
        var setting = new FeatureSetting("Timer", "Enabled", true);
        Workspace.CheckUpgradeReference(selected, original, original, null, null);
        Reject(() => Workspace.CheckUpgradeReference(selected, original, reordered, null, null));
        Reject(() => Workspace.CheckUpgradeReference(selected, original, ("other", original.Title), null, null));
        var overridden = selected with { IncludeReference = false, SettingOverride = false };
        Workspace.CheckUpgradeReference(overridden, original, original, setting, setting with { Value = false });
        Reject(() => Workspace.CheckUpgradeReference(overridden, original, reordered, setting, setting));
        Reject(() => Workspace.CheckUpgradeReference(overridden, original, original, setting, null));
        Reject(() => Workspace.CheckUpgradeReference(overridden, original, original, setting, setting with { Feature = "Cron" }));
        Reject(() => Workspace.CheckUpgradeReference(overridden, original, original, setting, setting with { Name = "Visible" }));
        Workspace.CheckUpgradeReference(selected with { IncludeReference = false }, original, reordered, null, null);
        Console.WriteLine("Passed primary capability and setting identity checks for recipe upgrades.");
    }

    // Two publisher ZIPs, using the same operator planner and approved bases as the test profile.
    private static async Task<Publisher> CheckUpgradeAsync(CloudWorkspaceAccess access, string initial, string next, string root)
    {
        var workspace = Guid.NewGuid();
        Workspace Open(Guid? key = null) => access.Open(workspace, null, true, key?.ToString() ?? "generic");
        Workspace Designer() => Open().Designer();
        async Task<BundleConfirmation> Review(string file, Guid? previous)
        {
            await using var stream = File.OpenRead(file);
            var result = Document(await Designer().ReviewApplicationAsync(stream, default, previous));
            return result.GetProperty("confirmation").Deserialize<BundleConfirmation>(JsonSerializerOptions.Web)!;
        }
        var original = await Review(initial, null);
        await Designer().FinishApplicationAsync(original, true, default);
        var before = Open(original.Review);
        var intent = new Composition(before.App.Preset, false, []);
        var approval = (await before.ReviewCompositionAsync(intent, default)).Digest;
        var saved = before.Create(new("Before upgrade", "linux/amd64", false, Composition: intent with { Approval = approval }));
        var snapshot = Document(before.GetEdition(saved.Id)).GetRawText();
        var pending = await Review(next, original.Review);
        Check(pending.Previous == original.Review && Open().Applications().Length == 1);
        var diff = Document(Designer().CompareCatalog(pending.Review));
        Check(diff.GetProperty("before").GetProperty("summary").GetProperty("sha256").GetString() == original.Sha256);
        Check(diff.GetProperty("after").GetProperty("summary").GetProperty("sha256").GetString() == pending.Sha256);
        await Designer().FinishApplicationAsync(pending, true, default);
        Check(Open().Applications().Length == 2 && Open(pending.Review).Editions().Count == 0);
        var reopened = Open(original.Review);
        Check(Document(reopened.GetEdition(saved.Id)).GetRawText() == snapshot);
        Check((await reopened.ReviewCompositionAsync(intent, default)).Digest == approval);
        Console.WriteLine("Passed side-by-side publisher upgrade, exact comparison, recipe and approval preservation.");
        var target = pending.Review;
        var destination = Open(target);
        Check(reopened.UpgradeDestinations().Single().Key == target && destination.UpgradeDestinations().Length == 0);
        var preview = await reopened.ReviewUpgradeAsync(saved.Id, target, default);
        Check(preview.After.Hosts.Length == preview.Before.Hosts.Length && destination.Editions().Count == 0);
        var archive = Path.Combine(root, "publisher.zip");
        ZipFile.CreateFromDirectory(Path.Combine(root, workspace.ToString("N"), "catalog"), archive, CompressionLevel.NoCompression, false);
        var copy = await reopened.SaveUpgradeAsync(saved.Id, target, new(saved.Name, preview.Review), default);
        Check(copy.Id != saved.Id && copy.Composition is { Approval: null });
        Check(Document(Open(original.Review).GetEdition(saved.Id)).GetRawText() == snapshot);
        Check((await Open(target).ReviewCompositionAsync(copy.Composition!, default)).Digest != approval);
        var preset = reopened.LocalPresets().FirstOrDefault(p => p.Composition.Capabilities is { Length: > 0 });
        if (preset is not null)
        {
            var customized = reopened.Create(new("Selected capabilities", "linux/amd64", false, Composition: preset.Composition));
            var comparison = await reopened.ReviewUpgradeAsync(customized.Id, target, default);
            Check(comparison.Before.Preset == $"{preset.Definition.Name} · v{preset.Definition.Version}");
            Check(comparison.After.Capabilities.Length == preset.Composition.Capabilities!.Length +
                (preset.Composition.IncludeReference ? 1 : 0));
            var upgraded = await reopened.SaveUpgradeAsync(customized.Id, target, new(customized.Name, comparison.Review), default);
            Check(upgraded.Composition!.LocalPreset == destination.LocalPresets().Single(p => p.Definition.Id == preset.Definition.Id).Key);
            Check(upgraded.Composition.Capabilities!.All(c => destination.LocalCapabilities().Any(d => d.Key == c.Key && d.PilotSha256 == c.PilotSha256)));
        }
        reopened.Save(saved.Id, new("Changed after comparison", "linux/amd64", false, Composition: intent));
        var count = destination.Editions().Count;
        try
        {
            await reopened.SaveUpgradeAsync(saved.Id, target, new("Stale", preview.Review), default);
            throw new InvalidOperationException("Stale recipe upgrade was accepted.");
        }
        catch (ArgumentException e) when (e.Message.Contains("changed")) { }
        Check(destination.Editions().Count == count);
        Open().ArchiveApplication(target, true);
        Check(reopened.UpgradeDestinations().Length == 0);
        Console.WriteLine("Passed guided upgrade with distinct recipe, preserved selections, fresh approval, stale edits and archived destinations.");
        return new(archive, original.Review, target, saved.Id, intent, approval, preview.Review);
    }

    private static JsonElement Document(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
    private static void Check(bool success)
    {
        if (!success) throw new InvalidOperationException("Unexpected workspace application state.");
    }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Expected a rejected application operation.");
    }
}
