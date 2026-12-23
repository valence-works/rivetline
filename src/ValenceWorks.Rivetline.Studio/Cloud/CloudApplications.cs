namespace ValenceWorks.Rivetline.Studio;

internal sealed record CloudApplicationItem(Guid Key, ApplicationSummary Summary, bool Editable, bool Archived);

internal sealed partial class Workspace
{
    private readonly bool cloudLibrary = config.GetValue<bool>("Cloud:Enabled") && config.GetValue<bool>("Cloud:ApplicationLibrary");
    private bool CanAuthor => hostedWorkspace ? cloudLibrary && canManageTemplates : features?.ApplicationBundles == true;
    private readonly string applicationRoot = ApplicationRoot(config);
    private string LibraryDirectory => Path.Combine(root, "applications");

    // Existing workspace files keep their locations. A selection belongs to one request, never to the process or session.
    internal static string SelectApplication(IConfiguration config, string? selection)
    {
        var catalog = config["RIVETLINE_WORKSPACE"]!;
        var foundation = config["Cloud:ApplicationProfile"] is { Length: > 0 };
        if (string.IsNullOrEmpty(selection))
            return foundation && (Directory.Exists(Path.Combine(catalog, "editions")) ||
                File.Exists(Path.Combine(catalog, "recipe-templates.json"))) ? "foundation" : "generic";
        if (selection == "generic" || selection == "foundation" && foundation) return selection;
        if (!Guid.TryParseExact(selection, "D", out var key)) throw new ArgumentException("Choose a workspace application.");
        var path = Path.Combine(catalog, "applications", key.ToString("N"));
        if (!File.Exists(Path.Combine(path, "application", "installed.json")) || File.Exists(Path.Combine(path, "archived")))
            throw new ArgumentException("This application is unavailable. Open Applications to select or restore a version.");
        return key.ToString("D");
    }

    private static string ApplicationRoot(IConfiguration config)
    {
        var catalog = Path.GetFullPath(config["RIVETLINE_WORKSPACE"] ?? "/workspace");
        if (!config.GetValue<bool>("Cloud:Enabled") || !config.GetValue<bool>("Cloud:ApplicationLibrary")) return catalog;
        var key = config["Cloud:ApplicationKey"];
        if (key == "draft") return Path.Combine(catalog, "applications", "draft");
        if (key == "generic" && config["Cloud:ApplicationProfile"] is { Length: > 0 })
            return Path.Combine(catalog, "applications", "generic");
        return Guid.TryParseExact(key, "D", out var id) ? Path.Combine(catalog, "applications", id.ToString("N")) : catalog;
    }

    private void CheckCloudHost(DesignedHost host, string platform)
    {
        if (!hostedWorkspace) return;
        CheckHostedBase(host.Image);
        if (platform != "linux/amd64") throw new ArgumentException("Choose Linux AMD64 for a hosted application.");
    }

    internal string? SelectedApplication => cloudLibrary ? config["Cloud:ApplicationKey"] : null;
    internal bool IsCloudApplication => cloudLibrary && active.Bundle is not null;

    internal CloudApplicationItem[] Applications()
    {
        if (!Directory.Exists(LibraryDirectory)) return [];
        var items = new List<CloudApplicationItem>();
        foreach (var folder in Directory.EnumerateDirectories(LibraryDirectory))
        {
            if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out var key)) continue;
            var installed = Path.Combine(folder, "application", "installed.json");
            if (File.Exists(installed))
                items.Add(new(key, Read<InstalledBundle>(installed).Summary,
                    File.Exists(Path.Combine(folder, "application", "design.json")), File.Exists(Path.Combine(folder, "archived"))));
        }
        return items.OrderBy(item => item.Summary.Name).ThenByDescending(item => Version.Parse(item.Summary.Version)).ToArray();
    }

    internal object ApplicationLibrary()
    {
        var foundation = config["Cloud:ApplicationProfile"] is { Length: > 0 } ? ApplicationProfile.Load(config["Cloud:ApplicationProfile"]!) : null;
        return new
        {
            applications = Applications(),
            foundation = foundation is null ? null : new { foundation.Name, foundation.Description, foundation.Targets, foundation.Capability }
        };
    }

    internal void ArchiveApplication(Guid id, bool archived)
    {
        var item = Applications().SingleOrDefault(item => item.Key == id) ?? throw new FileNotFoundException();
        var marker = Path.Combine(LibraryDirectory, item.Key.ToString("N"), "archived");
        if (archived) File.WriteAllText(marker, "archived");
        else File.Delete(marker);
    }

    internal ApplicationDesign EditApplication(Guid id) =>
        Read<ApplicationDesign>(Path.Combine(LibraryDirectory, id.ToString("N"), "application", "design.json"));

    internal IResult DownloadVersion(Guid id)
    {
        var item = Applications().SingleOrDefault(item => item.Key == id) ?? throw new FileNotFoundException();
        var zip = Path.Combine(LibraryDirectory, id.ToString("N"), "application", "bundle.zip");
        return Results.File(File.OpenRead(zip), "application/zip", $"{item.Summary.Id}-{item.Summary.Version}.rivetline.zip");
    }

    // Cloud requests reopen a temporary copy of the workspace catalog. Persist relative IDs and confirmations only.
    internal Workspace Designer()
    {
        if (!cloudLibrary || !canManageTemplates) throw new ArgumentException("Workspace owner access is required.");
        var settings = new ConfigurationManager();
        settings.AddConfiguration(config);
        settings.AddInMemoryCollection(new Dictionary<string, string?> { ["Cloud:ApplicationKey"] = "draft" });
        var draft = new Workspace(settings, secrets, remote, canManageTemplates: canManageTemplates,
            connectionOwner: connectionOwner, registryBases: registryBases);
        var confirmation = Path.Combine(draft.ReviewDirectoryPath, "confirmation.json");
        if (File.Exists(confirmation))
            draft.pendingApplication = new(Read<BundleConfirmation>(confirmation),
                ApplicationProfile.Load(Path.Combine(draft.ReviewDirectoryPath, "profile"))!,
                Read<InstalledBundle>(Path.Combine(draft.ReviewDirectoryPath, "installed.json")));
        var record = Path.Combine(draft.ExportDirectory, "current.json");
        if (File.Exists(record))
        {
            var export = Read<PreparedApplication>(record);
            draft.preparedApplication = export with { Path = Path.Combine(draft.ExportDirectory, export.Id.ToString("N"), "application.zip") };
        }
        return draft;
    }

    internal async Task<object> DesignCloudApplicationAsync(ApplicationDesign design, CancellationToken token)
    {
        if (design.Selection?.Custom is null || design.GitRepositoryId is not null)
            throw new ArgumentException("Choose approved hosts and packages in the application designer.");
        RequireNewVersion(design.Id, design.Version);
        var result = await CreateApplicationAsync(design, token);
        var export = preparedApplication!;
        Write(Path.Combine(ExportDirectory, "current.json"), export with { Path = "" });
        Write(Path.Combine(Path.GetDirectoryName(export.Path)!, "design.json"), design);
        return result;
    }

    internal async Task<object> ReviewCloudExportAsync(Guid id, CancellationToken token, Guid? from = null)
    {
        var result = await ReviewExportAsync(id, token, from);
        File.Copy(Path.Combine(ExportDirectory, id.ToString("N"), "design.json"), Path.Combine(ReviewDirectoryPath, "design.json"));
        return result;
    }

    private void RequireNewVersion(string id, string version)
    {
        if (Applications().Any(a => a.Summary.Id == id && a.Summary.Version == version))
            throw new ArgumentException("This application version already exists. Restore it or choose a new version.");
    }

    private void InstallCloudVersion(PendingApplication review)
    {
        RequireNewVersion(review.Bundle.Summary.Id, review.Bundle.Summary.Version);
        var path = Directory.CreateDirectory(Path.Combine(LibraryDirectory, review.Confirmation.Review.ToString("N")));
        Directory.Move(ReviewDirectoryPath, Path.Combine(path.FullName, "application"));
        if (Directory.Exists(ExportDirectory)) Directory.Delete(ExportDirectory, true);
    }
}
