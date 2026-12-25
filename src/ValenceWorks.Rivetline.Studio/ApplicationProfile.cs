using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline.Studio;

// A readiness probe belongs to the reviewed application, never to an individual recipe.
internal sealed record ReadinessProbe(string Target, int Port, string Path, string? FailureMarker,
    Dictionary<string, string> Environment);

// Only targets whose CShells and Nuplane conventions are known can accept mappings.
internal sealed record AdditionalTarget(string RuntimeKind, string Shell, string FeedName, string DesiredFile);

internal sealed record ApplicationProfile(string Preset, string Name, string Description, string Primary,
    Dictionary<string, string> Targets, string Baseline, string Reference, string Capability,
    string DescriptionOfCapability, string Configuration, JsonObject Labels, string Manifest, string RuntimeKind,
    string AssetDirectory, string LocalCatalog, ReadinessProbe? Readiness,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Dictionary<string, AdditionalTarget>? AdditionalTargets = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    AdditionalTarget? PrimaryTarget = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Dictionary<string, Dictionary<string, string[]>>? PackageDependencies = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntegrationProfile? Integration = null)
{
    internal static ApplicationProfile? Load(string root)
    {
        var path = Path.Combine(root, "application.json");
        if (!File.Exists(path)) return null;
        var app = JsonSerializer.Deserialize<ApplicationProfile>(File.ReadAllBytes(path), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Missing application profile.");
        foreach (var id in app.Targets.Keys.Append(app.Baseline).Append(app.Reference).Append(app.Preset))
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9._-]*\z"))
                throw new InvalidDataException("Invalid application identifier.");
        if (!app.Targets.ContainsKey(app.Primary) || app.Baseline == app.Reference ||
            app.Readiness is { } probe && (!app.Targets.ContainsKey(probe.Target) || probe.Port is < 1 or > 65535 ||
                !probe.Path.StartsWith('/') || probe.Path.Any(char.IsControl) ||
                probe.Environment.Any(p => p.Key.Contains('=') || p.Key.Any(char.IsControl) || p.Value.Any(char.IsControl))))
            throw new InvalidDataException("Invalid application targets or readiness probe.");
        if (app.PrimaryTarget is { } primary && (primary.RuntimeKind != app.RuntimeKind ||
            string.IsNullOrWhiteSpace(primary.Shell) || string.IsNullOrWhiteSpace(primary.FeedName) ||
            primary.DesiredFile is not ("desired.json" or "profile-desired.json")))
            throw new InvalidDataException("Invalid primary application target.");
        foreach (var (key, target) in app.AdditionalTargets ?? [])
        {
            if (key == app.Primary || !app.Targets.ContainsKey(key) || target is null ||
                string.IsNullOrWhiteSpace(target.RuntimeKind) || string.IsNullOrWhiteSpace(target.Shell) ||
                string.IsNullOrWhiteSpace(target.FeedName) ||
                target.DesiredFile is not ("desired.json" or "profile-desired.json"))
                throw new InvalidDataException("Invalid additional application target.");
        }
        Relative(app.AssetDirectory);
        return app;
    }

    internal static string Relative(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\\') || path.Contains(':') ||
            path.Split('/').Any(s => s is "" or "." or ".."))
            throw new ArgumentException("Expected a relative profile path.");
        return path;
    }
}

internal sealed partial class Workspace
{
    private volatile ActiveApplication active = LoadApplication(config);
    private ApplicationProfile? application => active.Profile;
    internal ApplicationProfile App => application ?? throw new ArgumentException("Install an application bundle or mount a profile on the worker.");
    private DistributionRecipe? foundationRecipe;
    private DistributionRecipe FoundationRecipe => foundationRecipe ??= DistributionFiles.ReadSnapshot<DistributionRecipe>(
        File.ReadAllBytes(Path.Combine(pilot, "recipe.json"))).Model;
    private TargetRecipe TargetSpec(string target) => FoundationRecipe.Targets.Single(t => t.Name == target);
    private TargetRecipe PrimaryRecipe => TargetSpec(App.Primary);
    private AdditionalTarget? TargetOptions(string target) => target == App.Primary ? null :
        App.AdditionalTargets?.GetValueOrDefault(target) ??
        throw new ArgumentException($"The application does not allow mappings for target {target}.");
    private string PrimaryFeed => ApplicationProfile.Relative(PrimaryRecipe.PackageFeed);
    private JsonNode Primary(JsonNode document) =>
        document["targets"]!.AsArray().Single(t => (string?)t!["id"] == App.Primary)!;

    private object? Presentation()
    {
        if (!PilotReady) return null;
        var primary = PrimaryRecipe;
        return new { App.Preset, App.Name, App.Description, App.Primary, App.Targets, App.RuntimeKind, App.AdditionalTargets, App.PrimaryTarget, App.Baseline, App.Reference,
            App.Capability, App.DescriptionOfCapability, App.Configuration, App.Labels, App.Integration, primary.Platform,
            images = FoundationRecipe.Targets.ToDictionary(t => t.Name, t => t.BaseImage),
            primary.TargetFramework, title = ReferenceCapability().Title, readinessTarget = App.Readiness?.Target,
            setting = ReferenceSetting()?["name"] };
    }

    private (string Id, string Title) ReferenceCapability()
    {
        var capabilityId = (string)PilotDocument(App.Reference)["capabilities"]!.AsArray().Single()!;
        var capability = PilotDocument("catalog")["capabilities"]!.AsArray().Single(c => (string?)c!["id"] == capabilityId)!;
        return (capabilityId, (string)capability["title"]!);
    }

    private JsonNode? ReferenceSetting(string? compositionRoot = null)
    {
        var settings = PilotDocument("mappings", compositionRoot)["rules"]!.AsArray()
            .Where(rule => (string?)rule!["target"] == App.Primary)
            .SelectMany(rule => rule!["settings"]!.AsArray()).ToArray();
        return settings.Length == 1 ? settings[0] : null;
    }
}
