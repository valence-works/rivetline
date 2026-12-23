using System.Text.Json;
using System.Text.Json.Serialization;
using CShells.Features;
using ValenceWorks.Rivetline.Studio.Cloud;

namespace ValenceWorks.Rivetline.Studio;

// Host settings describe entry points. Recipes, pins and approvals stay with their existing owners.
[ShellFeature("Studio.RecipeTemplates")]
public sealed class RecipeTemplatesFeature : IShellFeature
{
    public void ConfigureServices(IServiceCollection services) =>
        services.AddSingleton(provider => RecipeTemplatePolicy.Load(provider.GetRequiredService<IConfiguration>()));

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/recipe-templates", (Workspace workspace) => workspace.RecipeTemplates()).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
        api.MapGet("/recipe-templates/manage", (Workspace workspace) =>
            workspace.CanManageTemplates ? Results.Ok(workspace.TemplateEditor()) : Results.StatusCode(403)).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
        api.MapPost("/recipe-templates/manage", (TemplateUpdate update, Workspace workspace) =>
            workspace.CanManageTemplates ? Results.Ok(workspace.SaveTemplates(update)) : Results.StatusCode(403));
    }
}

internal sealed record HostTemplate(string? Name = null, string? Description = null, string? Preset = null,
    string? Pair = null, string? BaseImage = null, bool Recommended = false)
{
    internal string Key => Preset is not null ? "preset:" + Preset : Pair is not null ? "pair:" + Pair : "base:" + BaseImage;
}

internal sealed class RecipeTemplatePolicy
{
    public bool IncludeSamples { get; set; } = true;
    public bool AllowManualComposition { get; set; } = true;
    public bool AllowWorkspaceTemplates { get; set; } = true;
    public HostTemplate[]? Items { get; set; }

    internal static RecipeTemplatePolicy Load(IConfiguration configuration)
    {
        var policy = new RecipeTemplatePolicy();
        if (configuration["RIVETLINE_RECIPE_TEMPLATES"] is { Length: > 0 } file)
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
            policy = JsonSerializer.Deserialize<TemplateFile>(File.ReadAllBytes(file), options)?.RecipeTemplates
                ?? throw new InvalidDataException("Expected a recipeTemplates object in the template configuration.");
        }
        configuration.GetSection("RecipeTemplates").Bind(policy, o => o.ErrorOnUnknownConfiguration = true);
        ValidateItems(policy.Items ?? []);
        return policy;
    }

    internal static void ValidateItems(HostTemplate[] items)
    {
        var keys = new HashSet<string>();
        var recommended = false;
        foreach (var item in items)
        {
            if (item is null || new[] { item.Preset, item.Pair, item.BaseImage }.Count(x => x is not null) != 1 ||
                string.IsNullOrWhiteSpace(item.Preset ?? item.Pair ?? item.BaseImage) ||
                item.BaseImage is not null && !Guid.TryParseExact(item.BaseImage, "D", out _) && !item.BaseImage.Contains("@sha256:", StringComparison.Ordinal) ||
                item.Preset == "hello" || !keys.Add(item.Key) || item.Recommended && recommended)
                throw new InvalidDataException("Choose one unique preset, pair or pinned base image per template and at most one recommendation.");
            TemplateChoice.ValidateText(item.Name, item.Description);
            recommended |= item.Recommended;
        }
    }

    private sealed record TemplateFile(RecipeTemplatePolicy RecipeTemplates);
}

internal sealed record TemplateChoice(string Key, string? Name = null, string? Description = null,
    bool Hidden = false, bool Recommended = false, bool AddedByWorkspace = false)
{
    internal static void ValidateText(string? name, string? description)
    {
        if (name is not null && (string.IsNullOrWhiteSpace(name) || name.Length > 90 || name.Any(char.IsControl)) ||
            description is not null && (description.Length > 320 || description.Any(char.IsControl)))
            throw new ArgumentException("Use a template name of 1–90 characters and a description up to 320 characters on one line.");
    }
}

internal sealed record TemplatePreferences(TemplateChoice[] Items, bool AllowManualComposition);
internal sealed record TemplateUpdate(string Revision, TemplatePreferences Preferences);
internal sealed record TemplateSource(string Key, string Name, string Description, string[] Targets, bool Available = true);
internal sealed record TemplateRow(TemplateSource Source, TemplateChoice Choice, bool Custom);
internal sealed record TemplateEditorState(string Revision, TemplateRow[] Rows, TemplateSource[] Sources,
    bool AllowManualComposition, bool CanEnableManual, bool CanAdd);
internal sealed record RecipeStart(string Key, string Name, string Description, string[] Targets, bool Recommended);

internal sealed partial class Workspace
{
    internal bool CanManageTemplates => canManageTemplates;
    private readonly RecipeTemplatePolicy templatePolicy = recipeTemplates ?? new();
    private string TemplatePath => Path.Combine(applicationRoot, "recipe-templates.json");
    private TemplatePreferences? Preferences() => File.Exists(TemplatePath) ? Read<TemplatePreferences>(TemplatePath) : null;

    private object TemplateSettings()
    {
        var preferences = Preferences();
        return new
        {
            canManage = CanManageTemplates,
            canAdd = CanManageTemplates && templatePolicy.AllowWorkspaceTemplates,
            manual = templatePolicy.AllowManualComposition && preferences?.AllowManualComposition != false,
            hello = templatePolicy.IncludeSamples && preferences?.Items.Any(i => i.Key == "sample:hello" && i.Hidden) != true
        };
    }

    private IEnumerable<TemplateSource> TemplateSources()
    {
        if (PilotReady)
        {
            var targets = App.Targets.Values.ToArray();
            yield return new("preset:" + App.Preset, App.Name, App.Description, targets);
            var pairs = HostPairs().Where(p => p.Registered).ToDictionary(p => p.Id);
            foreach (var pair in pairs.Values)
                yield return new("pair:" + pair.Id, pair.Name, $"Build both pinned hosts together on {pair.Platform}.",
                    pair.Targets.Keys.Select(id => App.Targets[id]).ToArray());
            var presets = hostedWorkspace && active.Bundle is null ? [] : Definitions();
            var baseline = presets.Length == 0 ? null : PilotPin();
            foreach (var preset in presets.OrderBy(p => p.Name).ThenByDescending(p => Version.Parse(p.Version)))
            {
                var pin = preset.HostPair is null ? baseline : pairs.GetValueOrDefault(preset.HostPair)?.Fingerprint;
                var ready = pin == preset.PilotSha256;
                yield return new("preset:" + preset.Key, $"{preset.Name} · {preset.Version}",
                    preset.Description ?? "Use the saved selections from this preset.", targets, ready);
            }
        }
        foreach (var image in BaseImages())
            yield return new("base:" + image.Id, image.Name, "Choose packages for this base image.", [image.Name], !image.Archived);
        if (templatePolicy.IncludeSamples)
            yield return new("sample:hello", "Hello sample", "Try your first build with a small web service that returns a greeting.",
                ["CShells host"], !GetBase(Guid.Empty).Archived && !GetSource(Guid.Empty).Archived);
    }

    internal TemplateEditorState TemplateEditor()
    {
        lock (edits)
        {
            var sources = TemplateSources().ToDictionary(s => s.Key);
            var defaults = new Dictionary<string, TemplateChoice>();
            var items = templatePolicy.Items ?? (PilotReady ? active.Bundle?.Templates : null);
            if (items is null)
            {
                foreach (var key in sources.Keys.Where(k => !k.StartsWith("base:", StringComparison.Ordinal)))
                    defaults.Add(key, new(key));
            }
            else
            {
                var images = BaseImages();
                foreach (var item in items)
                {
                    var key = item.Key;
                    if (item.BaseImage is { } reference)
                    {
                        var image = images.FirstOrDefault(b => b.Reference == reference ||
                            b.Id.ToString().Equals(reference, StringComparison.OrdinalIgnoreCase));
                        if (image is not null) key = "base:" + image.Id;
                    }
                    if (!defaults.TryAdd(key, new(key, item.Name, item.Description, Recommended: item.Recommended)))
                        throw new ArgumentException("Multiple host templates point to the same starting point.");
                }
                if (templatePolicy.IncludeSamples) defaults.Add("sample:hello", new("sample:hello"));
            }

            var preferences = Preferences();
            var rows = new List<TemplateRow>();
            foreach (var choice in preferences?.Items ?? [])
            {
                if (choice.Key == "sample:hello" && !templatePolicy.IncludeSamples) continue;
                var custom = !defaults.Remove(choice.Key);
                // A former host default must not turn into a workspace addition after a configuration change.
                if (!custom || choice.AddedByWorkspace && templatePolicy.AllowWorkspaceTemplates) Add(choice, custom);
            }
            foreach (var choice in defaults.Values)
                Add(preferences is null ? choice : choice with { Recommended = false }, false);

            void Add(TemplateChoice choice, bool custom)
            {
                var source = sources.GetValueOrDefault(choice.Key) ?? new TemplateSource(choice.Key,
                    choice.Name ?? choice.Key, "Connect the original inputs to use this template.", [], false);
                rows.Add(new(source, choice, custom));
            }

            var available = sources.Values.Where(s => s.Available).ToArray();
            var revision = Fingerprint(JsonSerializer.SerializeToUtf8Bytes(new { rows, available, preferences, templatePolicy }));
            return new(revision, rows.ToArray(), templatePolicy.AllowWorkspaceTemplates ? available : [],
                templatePolicy.AllowManualComposition && preferences?.AllowManualComposition != false,
                templatePolicy.AllowManualComposition, templatePolicy.AllowWorkspaceTemplates);
        }
    }

    internal object RecipeTemplates()
    {
        var editor = TemplateEditor();
        return new
        {
            manual = editor.AllowManualComposition,
            items = editor.Rows.Where(r => r.Source.Available && !r.Choice.Hidden).Select(r =>
                new RecipeStart(r.Choice.Key, r.Choice.Name ?? r.Source.Name, r.Choice.Description ?? r.Source.Description,
                    r.Source.Targets, r.Choice.Recommended)).ToArray()
        };
    }

    private static void ValidateTemplates(TemplatePreferences preferences)
    {
        if (preferences?.Items is null || preferences.Items.Length > 500)
            throw new ArgumentException("Choose up to 500 starting points.");
        var keys = new HashSet<string>();
        var recommended = false;
        foreach (var item in preferences.Items)
        {
            if (item?.Key is not { Length: > 0 and <= 512 } || item.Key.Any(char.IsControl) || !keys.Add(item.Key) ||
                !(item.Key.StartsWith("preset:", StringComparison.Ordinal) || item.Key.StartsWith("pair:", StringComparison.Ordinal) ||
                    item.Key.StartsWith("base:", StringComparison.Ordinal) || item.Key == "sample:hello") ||
                item.Recommended && (item.Hidden || recommended))
                throw new ArgumentException("Choose unique starting points and recommend at most one visible template.");
            TemplateChoice.ValidateText(item.Name, item.Description);
            recommended |= item.Recommended;
        }
    }

    internal TemplateEditorState SaveTemplates(TemplateUpdate update)
    {
        lock (edits)
        {
            var editor = TemplateEditor();
            if (update.Revision != editor.Revision)
                throw new ArgumentException("Templates changed since you opened this page. Reload before saving.");
            ValidateTemplates(update.Preferences);
            var items = update.Preferences.Items;
            var valid = editor.Rows.Select(r => r.Choice.Key).Concat(editor.Sources.Select(s => s.Key)).ToHashSet();
            if (items.Any(i => !valid.Contains(i.Key)) || update.Preferences.AllowManualComposition && !editor.CanEnableManual ||
                editor.Rows.Any(r => !r.Custom && !items.Any(i => i.Key == r.Choice.Key)))
                throw new ArgumentException("Keep host templates in the list and choose only available starting points.");
            if (!update.Preferences.AllowManualComposition &&
                !items.Any(i => !i.Hidden && (editor.Sources.Any(s => s.Key == i.Key) ||
                    editor.Rows.Any(r => r.Choice.Key == i.Key && r.Source.Available))))
                throw new ArgumentException("Show at least one available template or allow starting from scratch.");
            var hostKeys = editor.Rows.Where(r => !r.Custom).Select(r => r.Choice.Key).ToHashSet();
            Write(TemplatePath, update.Preferences with
            {
                Items = items.Select(i => i with { AddedByWorkspace = !hostKeys.Contains(i.Key) }).ToArray()
            });
            return TemplateEditor();
        }
    }
}
