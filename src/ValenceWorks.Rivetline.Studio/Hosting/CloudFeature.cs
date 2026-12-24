using System.Diagnostics;
using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Security.KeyVault.Secrets;
using Azure.Storage.Blobs;
using CShells.Features;
using Microsoft.AspNetCore.DataProtection;
using ValenceWorks.Rivetline.Studio.Cloud;
using ValenceWorks.Rivetline.Studio.Entitlements;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.Cloud", DependsOn = [typeof(CoreFeature), typeof(EntitlementsFeature)])]
public sealed class CloudFeature(WebApplicationBuilder builder) : IStudioHost
{
    public void ConfigureServices(IServiceCollection services)
    {
        builder.AddCloudAccounts();
        CloudConnectionRoutes.Add(builder);
        var protection = services.AddDataProtection().SetApplicationName("Rivetline.Studio.Cloud");
        services.AddHttpContextAccessor();
        services.AddSingleton<CloudWorkspaceAccess>();
        services.AddSingleton<CloudWorkspaceLock>();
        if (!builder.Environment.IsDevelopment())
        {
            var appIdentity = builder.Configuration["Cloud:ManagedIdentityClientId"];
            var credential = new ManagedIdentityCredential(appIdentity is { Length: > 0 }
                ? ManagedIdentityId.FromUserAssignedClientId(appIdentity)
                : ManagedIdentityId.SystemAssigned);
            var blobs = new BlobServiceClient(new Uri(CloudAuthentication.Required(builder.Configuration, "Cloud:StorageEndpoint")), credential);
            services.AddSingleton(blobs);
            protection.PersistKeysToAzureBlobStorage(blobs.GetBlobContainerClient("workspaces").GetBlobClient("auth/session-keys.xml"))
                .ProtectKeysWithAzureKeyVault(new Uri(CloudAuthentication.Required(builder.Configuration, "Cloud:KeyVaultKey")), credential);
            services.AddSingleton(new SecretClient(new Uri(CloudAuthentication.Required(builder.Configuration,
                "Cloud:KeyVault")), credential));
            services.AddSingleton<CloudWorkspaceFiles>();
            services.AddSingleton<TokenCredential>(credential);
            services.AddSingleton(new ServiceBusClient(
                CloudAuthentication.Required(builder.Configuration, "Cloud:ServiceBus"), credential));
            services.AddSingleton<CloudBuildJobs>();
            services.AddHttpClient<AzureBatchBuildRunner>().ConfigurePrimaryHttpMessageHandler(
                () => new HttpClientHandler { AllowAutoRedirect = false });
            services.AddHostedService<CloudBuildDispatcher>();
        }
        else
        {
            var keyRoot = Path.GetFullPath(CloudAuthentication.Required(builder.Configuration, "Cloud:KeyRing"));
            protection.PersistKeysToFileSystem(new DirectoryInfo(keyRoot));
        }
        services.AddScoped(provider =>
        {
            var context = provider.GetRequiredService<IHttpContextAccessor>().HttpContext;
            if (context?.Items[CloudWorkspaceAccess.WorkspaceKey] is not Guid workspaceId)
                throw new InvalidOperationException("A verified workspace membership is required.");
            return provider.GetRequiredService<CloudWorkspaceAccess>().Open(workspaceId,
                context.Items[CloudWorkspaceAccess.CatalogKey] as string, context.Items[CloudWorkspaceAccess.OwnerKey] is true,
                context.Request.Query["application"].ToString(), context.Items[typeof(CatalogPackages)] as CatalogPackages,
                context.Features.Get<ReviewTimings>());
        });
    }

    public void Configure(WebApplication app)
    {
        // A cloud process must never start with the local worker's unrestricted behavior.
        _ = app.Services.GetRequiredService<IStudioEntitlements>();
        var reviewLog = app.Services.GetRequiredService<ILogger<ReviewTimings>>();
        app.UseRouting();
        app.UseAuthentication();
        app.UseRateLimiter();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "same-origin";
            if (request.Path.StartsWithSegments("/api") || request.Path.StartsWithSegments("/cloud"))
            {
                context.Response.Headers.CacheControl = "no-store";
                if (HttpMethods.IsPost(request.Method) && request.Headers["X-Rivetline-Studio"] != "1")
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }

            if (request.Path.StartsWithSegments("/api/w", out var path))
            {
                var accessStart = Stopwatch.GetTimestamp();
                var account = CloudAuthentication.AccountId(context.User);
                if (account is null)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                var segment = path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                var accounts = context.RequestServices.GetRequiredService<CloudAccounts>();
                var workspace = Guid.TryParseExact(segment, "D", out var id)
                    ? await accounts.FindAsync(account.Value, id, context.RequestAborted)
                    : null;
                if (workspace is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                context.Items[CloudWorkspaceAccess.WorkspaceKey] = workspace.Id;
                context.Items[CloudWorkspaceAccess.OwnerKey] = workspace.Role == CloudAccounts.Owner;
                var workspaceLock = context.RequestServices.GetRequiredService<CloudWorkspaceLock>();
                if (context.GetEndpoint()?.Metadata.GetMetadata<CloudConnectionRoutes>() is not null)
                {
                    if (workspace.Role != CloudAccounts.Owner || !CloudConnections.Enabled(app.Configuration, workspace.Id))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                    // Connection operations never open or rewrite the workspace ZIP.
                    await workspaceLock.RunAsync(workspace.Id, () => next(context), context.RequestAborted, connections: true);
                    return;
                }
                var timing = ReviewTimings.Begin(context, reviewLog, Stopwatch.GetElapsedTime(accessStart));
                var completed = false;
                try
                {
                    await workspaceLock.RunAsync(workspace.Id, async () =>
                    {
                        timing?.LockAcquired();
                        if (context.RequestServices.GetService<CloudWorkspaceFiles>() is { } files)
                            await files.RunAsync(workspace.Id, context, () => next(context));
                        else
                            await next(context);
                    }, context.RequestAborted);
                    completed = true;
                }
                finally { timing?.Write(reviewLog, context, completed); }
                return;
            }
            await next(context);
        });

        app.MapCloudAccounts();
        app.UseDefaultFiles();
        app.UseStaticFiles();

        var api = CoreFeature.MapWorkspaceApi(app, "/api/w/{workspaceId:guid}");
        CloudConnectionRoutes.Map(app, api);
        // Membership, the workspace lock and the catalog restore run once for the whole page.
        api.MapGet("/workspace-summary", async (Guid workspaceId, Guid? buildId, Workspace workspace,
            HttpContext context, CancellationToken token) =>
        {
            IReadOnlyList<StudioBuild> builds;
            if (app.Environment.IsDevelopment())
            {
                builds = buildId is { } id ? [workspace.Build(id)]
                    : workspace.Builds().Select(build => build with { Output = null }).ToArray();
            }
            else
            {
                var jobs = context.RequestServices.GetRequiredService<CloudBuildJobs>();
                if (buildId is { } id)
                {
                    var build = await jobs.GetAsync(new CloudBuildMessage(workspaceId, id), token);
                    if (build is null) return Results.NotFound();
                    builds = [build];
                }
                else builds = await jobs.ListAsync(workspaceId, null, token);
            }
            return Results.Ok(new
            {
                workspace.Settings, Recipes = workspace.Editions(), Bases = workspace.BaseImages(),
                Sources = workspace.PackageSources(), Builds = builds
            });
        }).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
        api.MapPost("/package-sources/{id:guid}/disconnect", (Guid id, Workspace workspace) =>
        {
            workspace.DisconnectFeed(id);
            return Results.Ok(new { disconnected = true });
        });
        if (app.Configuration["Cloud:ApplicationProfile"] is { Length: > 0 })
        {
            var profile = app.Services.GetRequiredService<CloudWorkspaceAccess>().Open(Guid.Empty, null, application: "foundation");
            profile.RequireHostedProfile();
        }
        if (app.Configuration.GetValue<bool>("Cloud:ApplicationLibrary"))
            CloudApplicationRoutes.Map(api);
        if (app.Configuration["Cloud:ApplicationProfile"] is { Length: > 0 } || app.Configuration.GetValue<bool>("Cloud:ApplicationLibrary"))
        {
            api.MapGet("/composition-inspection", (Workspace workspace, CancellationToken token) =>
                workspace.InspectCompositionAsync(null, token)).WithMetadata(new CatalogRead(Scope: CatalogScope.Metadata));
            // The intent travels in the request body. Planning writes only to a temporary directory.
            api.MapPost("/composition-reviews", (Composition intent, Workspace workspace, CancellationToken token) =>
                workspace.ReviewCompositionAsync(intent, token)).WithMetadata(CatalogRead.Review(HttpMethods.Post));
        }
        if (app.Environment.IsDevelopment())
        {
            CoreFeature.MapWorkspaceBuilds(api);
            api.MapPost("/editions/{id:guid}/builds", () => Results.Json(new
            {
                error = "Hosted image builds are unavailable."
            }, statusCode: StatusCodes.Status503ServiceUnavailable));
            return;
        }

        var builds = api.MapGroup("");
        if (app.Configuration.GetValue<bool>("Cloud:PredictiveWorkers"))
        {
            builds.MapPost("/editions/{id:guid}/worker", (Guid workspaceId, Guid id, Workspace workspace,
                CloudBuildJobs jobs, AzureBatchBuildRunner runner, CancellationToken token) =>
                jobs.PrepareWorkerAsync(workspaceId, workspace, id, runner, token)).WithMetadata(new TransientCatalog());
            builds.MapGet("/editions/{id:guid}/worker", (Guid workspaceId, Guid id, CloudBuildJobs jobs,
                AzureBatchBuildRunner runner, CancellationToken token) => jobs.ReviewStatusAsync(workspaceId, id, runner, token));
        }
        builds.MapGet("/editions/{id:guid}/builds", async (Guid workspaceId, Guid id, CloudBuildJobs jobs, CancellationToken token) =>
            Results.Ok(await jobs.ListAsync(workspaceId, id, token))).WithMetadata(new CatalogRead());
        builds.MapGet("/builds", async (Guid workspaceId, CloudBuildJobs jobs, CancellationToken token) =>
            Results.Ok(await jobs.ListAsync(workspaceId, null, token))).WithMetadata(new CatalogRead());
        builds.MapGet("/builds/{id:guid}", async (Guid workspaceId, Guid id, CloudBuildJobs jobs, CancellationToken token) =>
            await jobs.GetAsync(new CloudBuildMessage(workspaceId, id), token) is { } build ? Results.Ok(build) : Results.NotFound()).WithMetadata(new CatalogRead());
        builds.MapPost("/builds/{id:guid}/archive", async (Guid workspaceId, Guid id, ArchiveInput input, CloudBuildJobs jobs, CancellationToken token) =>
            await jobs.ArchiveAsync(new CloudBuildMessage(workspaceId, id), input.Archived, token) is { } build
                ? Results.Ok(build) : Results.NotFound()).WithMetadata(new TransientCatalog());
        builds.MapPost("/builds/trash", (Guid workspaceId, TrashBatchInput input, CloudBuildJobs jobs, CancellationToken token) =>
            jobs.MoveToTrashAsync(workspaceId, input, token)).WithMetadata(new TransientCatalog());
        api.MapPost("/trash/restore", (Guid workspaceId, RestoreTrashInput input, Workspace workspace, CloudBuildJobs jobs, CancellationToken token) =>
            workspace.RestoreTrashAsync(input, token, (ids, requestToken) => jobs.SetArchivedAsync(workspaceId, ids, false, requestToken)));
        builds.MapPost("/editions/{id:guid}/builds", async (Guid workspaceId, Guid id, string? approval, Workspace workspace, CloudBuildJobs jobs, CancellationToken token) =>
            Results.Accepted(value: await jobs.StageAsync(workspaceId, workspace, id, token, approval))).WithMetadata(new TransientCatalog());
        builds.MapGet("/builds/{id:guid}/downloads/{kind}", (Guid workspaceId, Guid id, string kind, CloudBuildJobs jobs, CancellationToken token) =>
            jobs.DownloadAsync(new CloudBuildMessage(workspaceId, id), kind, token));
    }
}
