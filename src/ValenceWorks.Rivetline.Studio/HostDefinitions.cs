namespace ValenceWorks.Rivetline.Studio;

// A reusable, workspace-local starting point. Never store resolved files, review IDs,
// credentials or arbitrary build instructions. The designer takes a copy and resolves it afresh.
internal sealed record SavedHost(Guid Id, Guid Revision, string Name, string Platform, DesignedHost Host,
    string Manifest, DesignedProbe? Probe, bool Archived = false);
internal sealed record SaveHost(string Name, string Platform, DesignedHost Host, string Manifest,
    DesignedProbe? Probe = null, Guid? Revision = null);

internal sealed partial class Workspace
{
    private string SavedHostFolder => Path.Combine(root, "host-definitions");
    private string SavedHostFile(Guid id) => Path.Combine(SavedHostFolder, $"{id:N}.json");

    internal SavedHost[] SavedHosts()
    {
        lock (edits) return ReadDirectory<SavedHost>(SavedHostFolder)
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private void CheckSavedHost(SavedHost saved, IEnumerable<Guid> sources)
    {
        var host = saved.Host;
        if (saved.Revision == Guid.Empty || host is null || host.ReviewId is not null ||
            Label(host.Label, "host") != host.Label || Label(saved.Name, "definition") != saved.Name)
            throw new ArgumentException("Check the definition and host names. Package reviews belong to the application.");
        CheckHosts([host], host.Id, saved.Platform, saved.Manifest, saved.Probe);
        CheckCloudHost(host, saved.Platform);
        if (host.Packages.Length == 0 ? host.SourceId != Guid.Empty : host.SourceId == Guid.Empty || !sources.Contains(host.SourceId))
            throw new ArgumentException("Choose a package source with at least one package, or use only built-in features.");
    }

    internal SavedHost SaveDefinition(Guid? id, SaveHost input)
    {
        lock (edits)
        {
            var current = id is { } key ? Read<SavedHost>(SavedHostFile(key)) : null;
            if (current?.Archived == true || current?.Revision != input.Revision)
                throw new ArgumentException("This host definition changed. Reopen it before saving.");
            var name = Label(input.Name, "host definition");
            if (SavedHosts().Any(h => h.Id != id && h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("That definition name is already in use. Check Trash or choose another name.");
            var saved = new SavedHost(id ?? Guid.NewGuid(), Guid.NewGuid(), name, input.Platform, input.Host, input.Manifest, input.Probe);
            CheckSavedHost(saved, PackageSources().Where(s => !s.Archived).Select(s => s.Id));
            Write(SavedHostFile(saved.Id), saved);
            return saved;
        }
    }

    internal SavedHost ArchiveDefinition(Guid id, bool archived)
    {
        lock (edits)
        {
            var entry = Read<SavedHost>(SavedHostFile(id));
            if (entry.Archived == archived) return entry;
            var saved = entry with { Archived = archived, Revision = Guid.NewGuid() };
            Write(SavedHostFile(id), saved);
            return saved;
        }
    }
}
