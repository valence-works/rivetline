using CShells.Features;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.RuntimeValidation", DependsOn = [typeof(WorkerFeature)])]
public sealed class RuntimeValidationFeature : IWorkerFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<RuntimeValidator>();
        services.AddHostedService(provider => provider.GetRequiredService<RuntimeValidator>());
    }

    public void MapEndpoints(RouteGroupBuilder api)
    {
        api.MapPost("/builds/{id:guid}/validate-runtime", (Guid id, RuntimeValidator validator) =>
            Results.Accepted($"/api/builds/{id}", validator.Enqueue(id)));
    }
}
