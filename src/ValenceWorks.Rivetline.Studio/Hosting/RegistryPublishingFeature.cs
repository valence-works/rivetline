using CShells.Features;
using Microsoft.AspNetCore.DataProtection;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.RegistryPublishing", DependsOn = [typeof(WorkerFeature)])]
public sealed class RegistryPublishingFeature : IWorkerFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton(provider => new RegistrySecrets(
            WorkerFeature.SecretRoot(provider.GetRequiredService<IConfiguration>()),
            provider.GetRequiredService<IDataProtectionProvider>()));
        services.AddSingleton<ImagePublisher>();
        AddDockerHub(services);
        services.AddHostedService(provider => provider.GetRequiredService<ImagePublisher>());
    }

    internal static void AddDockerHub(IServiceCollection services)
    {
        services.AddHttpClient("docker-hub", client =>
        {
            client.BaseAddress = new Uri("https://hub.docker.com/v2/namespaces/");
            client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    }

    public void MapEndpoints(RouteGroupBuilder api)
    {
        api.MapPost("/registries/{id:guid}/browse", (Guid id, RegistryQuery query, Workspace workspace,
            IHttpClientFactory clients, CancellationToken token) => workspace.BrowseRegistryAsync(id, query, clients, token));
        api.MapGet("/registries", (Workspace workspace) => workspace.Registries());
        api.MapPost("/registries", (RegisterRegistry input, Workspace workspace) => workspace.Register(input));
        api.MapPost("/registries/{id:guid}/credentials", (Guid id, FeedCredentials input, Workspace workspace) =>
            workspace.ChangeRegistry(id, input));
        api.MapPost("/registries/{id:guid}/remove", (Guid id, Workspace workspace) => workspace.ChangeRegistry(id, null));
        api.MapPost("/editions/{id:guid}/build-and-push", async (Guid id, string? approval, PushRequest input, BuildQueue queue, CancellationToken token) =>
            Results.Accepted(value: await queue.EnqueueAsync(id, approval, token, input)));
        api.MapPost("/builds/{id:guid}/push", (Guid id, PushRequest input, Workspace workspace, ImagePublisher publisher) =>
        {
            var job = workspace.QueuePush(id, input);
            publisher.Enqueue(job);
            return Results.Accepted(value: job);
        });
    }
}
