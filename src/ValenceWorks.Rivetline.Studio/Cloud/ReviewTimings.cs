using System.Diagnostics;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// One collection per authorized review. Both versions contribute to the same
// totals. No names, identifiers, paths, request bodies or exception text.
internal sealed class ReviewTimings
{
    internal sealed class Phase
    {
        private long ticks;
        private int count;
        internal double Milliseconds => Math.Round(TimeSpan.FromTicks(Interlocked.Read(ref ticks)).TotalMilliseconds, 1);
        internal int Count => Volatile.Read(ref count);
        internal Measurement Start() => new(this, Stopwatch.GetTimestamp());

        internal readonly struct Measurement(Phase phase, long start) : IDisposable
        {
            public void Dispose()
            {
                Interlocked.Add(ref phase.ticks, Stopwatch.GetElapsedTime(start).Ticks);
                Interlocked.Increment(ref phase.count);
            }
        }
    }

    private readonly long started = Stopwatch.GetTimestamp();
    private double accessMs;
    private double? lockMs;
    internal void LockAcquired() => lockMs = Elapsed;
    private double Elapsed => Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1);

    private double? snapshotMs;
    internal void SnapshotReady() => snapshotMs = Math.Round(Elapsed - (lockMs ?? 0), 1);
    private int reusedPlans, reusedPins, reusedContentHashes;
    internal void ReuseContentHash() => Interlocked.Increment(ref reusedContentHashes);
    internal void ReusePlan() => reusedPlans++;
    internal void ReusePin() => Interlocked.Increment(ref reusedPins);
    internal Phase Planner { get; } = new();
    internal Phase Fetch { get; } = new();
    internal Phase Compare { get; } = new();
    internal Phase PinHash { get; } = new();
    internal Phase Manifest { get; } = new();
    internal Phase Context { get; } = new();
    internal Phase Cleanup { get; } = new();

    // Cumulative worker times inside Fetch. Up to six readers overlap.
    internal Phase Open { get; } = new();
    internal Phase Extract { get; } = new();
    internal Phase ContentHash { get; } = new();
    internal Phase Copy { get; } = new();

    internal static ReviewTimings? Begin(HttpContext context, ILogger<ReviewTimings> logger, TimeSpan access = default)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<CatalogRead>() is not { PlanPackages: true } policy ||
            !string.Equals(context.Request.Method, policy.Method, StringComparison.OrdinalIgnoreCase) ||
            !logger.IsEnabled(LogLevel.Information)) return null;

        var timings = new ReviewTimings { accessMs = Math.Round(access.TotalMilliseconds, 1) };
        context.Features.Set(timings);
        return timings;
    }

    internal void Write(ILogger<ReviewTimings> logger, HttpContext context, bool completed)
    {
        var outcome = context.RequestAborted.IsCancellationRequested ? "cancelled" :
            !completed ? "failed" : context.Response.StatusCode is >= 200 and < 300 ? "ok" : "rejected";
        logger.LogInformation("ReviewTiming kind={Kind} outcome={Outcome} elapsedMs={ElapsedMs} lockMs={LockMs} " +
            "snapshotMs={SnapshotMs} plannerMs={PlannerMs} plans={Plans} fetchMs={FetchMs} fetches={Fetches} " +
            "pinHashMs={PinHashMs} pins={Pins} manifestMs={ManifestMs} contextMs={ContextMs} cleanupMs={CleanupMs} " +
            "openWorkMs={OpenWorkMs} extractWorkMs={ExtractWorkMs} extracted={Extracted} contentHashWorkMs={ContentHashWorkMs} contentHashes={ContentHashes} " +
            "copyWorkMs={CopyWorkMs} copied={Copied} reusedPlans={ReusedPlans} reusedPins={ReusedPins} reusedContentHashes={ReusedContentHashes} accessMs={AccessMs} " +
            "compareMs={CompareMs} comparisons={Comparisons}",
            HttpMethods.IsPost(context.Request.Method) ? "composition" : "upgrade", outcome, Elapsed, lockMs,
            snapshotMs, Planner.Milliseconds, Planner.Count, Fetch.Milliseconds, Fetch.Count,
            PinHash.Milliseconds, PinHash.Count, Manifest.Milliseconds, Context.Milliseconds, Cleanup.Milliseconds,
            Open.Milliseconds, Extract.Milliseconds, Extract.Count, ContentHash.Milliseconds, ContentHash.Count, Copy.Milliseconds, Copy.Count,
            reusedPlans, reusedPins, reusedContentHashes, accessMs, Compare.Milliseconds, Compare.Count);
    }
}
