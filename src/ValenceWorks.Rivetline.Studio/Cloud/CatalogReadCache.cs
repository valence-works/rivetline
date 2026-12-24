using Azure;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// Only handlers that never change the catalog can opt in. Membership and the
// per-workspace lock precede every read. No HTTP responses or approvals are cached.
// Bind the opt-in to a verb so a normal POST never inherits GET reuse.
// Larger scopes include everything required by the smaller ones. Only a complete
// catalog includes the original downloadable bundles and can be used for writes.
internal enum CatalogScope { Metadata, Packages, Complete }

internal sealed record CatalogRead(string Method = "GET", CatalogScope Scope = CatalogScope.Complete, bool PlanPackages = false)
{
    internal static CatalogRead Review(string method = "GET") => new(method, CatalogScope.Metadata, PlanPackages: true);
}

internal sealed record CatalogSnapshot(string Directory, ETag Version, long Bytes, CatalogScope Scope = CatalogScope.Complete)
{
    internal ReviewPlans Plans { get; } = new();
    internal VerifiedPackages? Verified { get; init; }

    internal void Delete()
    {
        Verified?.Clear();
        DistributionFiles.TryCleanup(() => System.IO.Directory.Delete(Directory, recursive: true));
    }
}

internal sealed class CatalogReadCache : IDisposable
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(3);
    private readonly Dictionary<Guid, (CatalogSnapshot Snapshot, DateTimeOffset LastUse)> entries = [];
    private readonly TimeProvider clock;
    private readonly long capacity;
    private readonly ITimer timer;
    private bool disposed;

    internal CatalogReadCache(TimeProvider clock, long capacity = 1024L * 1024 * 1024)
    {
        this.clock = clock;
        this.capacity = capacity;
        timer = clock.CreateTimer(_ => Trim(), null, Idle, TimeSpan.FromSeconds(30));
    }

    // Transfer exclusive ownership to the request. Eviction can never delete an in-use directory.
    internal CatalogSnapshot? Take(Guid workspace)
    {
        (CatalogSnapshot Snapshot, DateTimeOffset LastUse) item;
        lock (entries)
            if (!entries.Remove(workspace, out item)) return null;
        if (clock.GetUtcNow() - item.LastUse < Idle) return item.Snapshot;
        item.Snapshot.Delete();
        return null;
    }

    internal void Return(Guid workspace, CatalogSnapshot snapshot)
    {
        List<CatalogSnapshot> expired = [];
        lock (entries)
        {
            if (disposed || snapshot.Bytes > capacity) expired.Add(snapshot);
            else
            {
                if (entries.Remove(workspace, out var prior)) expired.Add(prior.Snapshot);
                entries.Add(workspace, (snapshot, clock.GetUtcNow()));
                while (entries.Count > 8 || entries.Values.Sum(item => item.Snapshot.Bytes) > capacity)
                {
                    var oldest = entries.MinBy(pair => pair.Value.LastUse);
                    entries.Remove(oldest.Key);
                    expired.Add(oldest.Value.Snapshot);
                }
            }
        }
        foreach (var item in expired) item.Delete();
    }

    private void Trim()
    {
        List<CatalogSnapshot> expired = [];
        lock (entries)
        {
            var cutoff = clock.GetUtcNow() - Idle;
            foreach (var (id, item) in entries)
                if (disposed || item.LastUse <= cutoff)
                {
                    entries.Remove(id);
                    expired.Add(item.Snapshot);
                }
        }
        foreach (var item in expired) item.Delete();
    }

    public void Dispose()
    {
        timer.Dispose();
        lock (entries) disposed = true;
        Trim();
    }
}
