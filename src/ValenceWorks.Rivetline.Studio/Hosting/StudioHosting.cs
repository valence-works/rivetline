using System.Text.Json.Serialization;
using CShells.Features;

namespace ValenceWorks.Rivetline.Studio.Hosting;

// One process has one ASP.NET Core host. CShells resolves its compiled features before
// Build so middleware, hosted services and request handlers use the same service provider.
internal interface IStudioHost : IShellFeature
{
    void Configure(WebApplication app);
}

internal interface IWorkerFeature : IShellFeature
{
    void MapEndpoints(RouteGroupBuilder api);
}

// Report the composed features to the workspace, including dependencies enabled by CShells.
internal sealed class WorkerFeatures(IEnumerable<IWorkerFeature> features)
{
    internal bool ApplicationBundles { get; } = features.Any(f => f is ApplicationBundlesFeature);
    internal bool GitSync { get; } = features.Any(f => f is GitSyncFeature);
    internal bool RegistryPublishing { get; } = features.Any(f => f is RegistryPublishingFeature);
    internal bool RuntimeValidation { get; } = features.Any(f => f is RuntimeValidationFeature);
}

internal static class StudioHosting
{
    internal static WebApplication Build(WebApplicationBuilder builder)
    {
        builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 64 * 1024 * 1024);
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        var host = SelectHost(builder);
        var features = FeatureDiscovery.DiscoverFeatures([typeof(StudioHosting).Assembly]).ToDictionary(f => f.Id);
        var selected = host is WorkerFeature worker ? worker.SelectedFeatures() : [];
        var roots = selected.Prepend(host.GetType()).Select(type => features.Values.Single(f => f.StartupType == type).Id);
        var ordered = new FeatureDependencyResolver().GetOrderedFeatures(roots.ToArray(), features);
        foreach (var id in ordered)
        {
            var type = features[id].StartupType ?? throw new InvalidOperationException($"Missing startup type for {id}.");
            var feature = type == host.GetType() ? host : (IShellFeature)Activator.CreateInstance(type)!;
            feature.ConfigureServices(builder.Services);
            if (feature is IWorkerFeature extension)
                builder.Services.AddSingleton(extension);
        }

        var app = builder.Build();
        if (host is not CatalogFeature)
            app.MapGet("/health", () => Results.Ok());
        host.Configure(app);
        return app;
    }

    private static IStudioHost SelectHost(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var cloud = config.GetValue<bool>("Cloud:Enabled");
        var worker = config.GetValue<bool>("RIVETLINE_STUDIO_WORKER");
        var catalog = config.GetValue<bool>("RIVETLINE_CATALOG_HOST");
        return (cloud, worker, catalog) switch
        {
            (false, false, false) => new LocalFeature(builder),
            (false, true, false) => new WorkerFeature(builder),
            (true, false, false) => new CloudFeature(builder),
            (false, false, true) => new CatalogFeature(builder),
            _ => throw new InvalidOperationException("Run the hosted web application, build worker and catalog as separate services.")
        };
    }
}
