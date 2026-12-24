using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ValenceWorks.Rivetline.Studio.Cloud;

internal sealed class ReviewTimingCheck : ILogger<ReviewTimings>
{
    private readonly ConcurrentQueue<Dictionary<string, object?>> events = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => level == LogLevel.Information;
    public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? error, Func<TState, Exception?, string> formatter)
    {
        if (error is not null || !IsEnabled(level)) throw new Exception("Unexpected review log");
        var fields = ((IEnumerable<KeyValuePair<string, object?>>)(object)state!).ToDictionary();
        fields.Remove("{OriginalFormat}");
        events.Enqueue(fields);
    }

    internal static void VerifyScope()
    {
        var log = new ReviewTimingCheck();
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new CatalogRead()), null));
        Check(ReviewTimings.Begin(context, log) is null);
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(CatalogRead.Review("POST")), null));
        Check(ReviewTimings.Begin(context, log) is null);
        context.Request.Method = "POST";
        Check(ReviewTimings.Begin(context, NullLogger<ReviewTimings>.Instance) is null);
        var timing = ReviewTimings.Begin(context, log, TimeSpan.FromMilliseconds(12.3))!;
        Check(ReferenceEquals(timing, context.Features.Get<ReviewTimings>()));
        context.RequestAborted = new CancellationToken(true);
        timing.Write(log, context, false);
        Check(log.events.Single()["Outcome"] is "cancelled");
        Check(log.events.Single()["AccessMs"] is 12.3);
    }

    internal void VerifyRequests(string? publisherProfile)
    {
        foreach (var e in events)
        {
            Check(e["Kind"] is "composition" or "upgrade" && e["Outcome"] is "ok" or "rejected" or "failed");
            Check(e.Where(f => f.Key is not ("Kind" or "Outcome")).All(f => f.Value is null or >= 0.0 or >= 0));
        }
        Check(events.Any(e => e["Kind"] is "upgrade" && e["Copied"] is 1 && e["Extracted"] is 0 &&
            e["ContentHashes"] is 0 && e["ReusedContentHashes"] is 1 && e["Comparisons"] is 2 &&
            e["Pins"] is 0 && e["ReusedPins"] is 2));
        Check(events.Any(e => e["Extracted"] is 64 && e["ContentHashes"] is 64 && e["Fetches"] is 1 &&
            e["Pins"] is 0 && e["ReusedPins"] is 128));
        Check(events.Any(e => e["Comparisons"] is 64 && e["Fetches"] is 0 &&
            e["Pins"] is 0 && e["ReusedPins"] is 128));
        Check(events.Any(e => e["Outcome"] is "failed"));
        if (publisherProfile is not null)
        {
            Check(events.Any(e => e["Kind"] is "composition" && e["Plans"] is > 0 && e["ReusedPins"] is > 0 && e["Outcome"] is "ok"));
            var reuse = ReviewPlans.Supports(publisherProfile);
            Check(events.Any(e => e["Kind"] is "upgrade" && e["Fetches"] is 0 && e["Outcome"] is "ok" &&
                // External fixtures may include oversized archives or exceed the byte budget.
                (e["Comparisons"] is > 0 || e["Pins"] is > 0) && e["ReusedPins"] is > 0 && (reuse
                    ? e["Plans"] is 0 && e["ReusedPlans"] is >= 4
                    : e["Plans"] is >= 4 && e["ReusedPlans"] is 0)));
            Check(events.Any(e => e["Kind"] is "composition" && e["Fetches"] is 0 && e["Outcome"] is "rejected"));
        }
        Console.WriteLine("Passed review timing scope, numeric fields, failed requests, shared files and parallel extraction counts.");
    }

    private static void Check(bool success, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!success) throw new Exception($"Review timing check failed at line {line}");
    }
}
